namespace ICD.Engine.Application.Models;

public sealed partial record OverlappingIndexTerms
{
    // 将完整关系短语编译为逐层原文证据。只处理真实索引链，不从编码或临床版构造诊断。
    private static void AddRelationForms(IndexNodeRuntime[] chain, Dictionary<string, OverlappingIndexTerms> map,
        HashSet<string> conflicts, ILookup<(string, string), string> siteAliases)
    {
        var leaf = chain[^1];
        var words = chain.Select(n => n.CleanNameZh).ToArray();
        var last = words[^1];
        var site = words[1];
        var heading = words[0];
        var roots = IndexTermSplitter.SplitCommaSegments(heading);
        if (!words.Skip(1).Where((word, i) => roots.Concat(words.Skip(1).Take(i))
            .Any(w => word.Length > w.Length && word.Contains(w, StringComparison.Ordinal))).Any()) return;
        var inverted = !IndexTermSplitter.IsSynonymCommaNode(heading) || roots.Length == 2 && roots[1].EndsWith('性') &&
            !roots[1].StartsWith(roots[0], StringComparison.Ordinal);
        if (inverted && roots.Length != 2) return;

        // 每一层都须有原文位置。父词与完整子词共用的字只计一次。
        void Add(string text, string[] surfaces, string? exclusion = null)
        {
            if (surfaces.Length != chain.Length || surfaces.Any(string.IsNullOrEmpty)) return;
            var pos = new int[surfaces.Length];
            for (int i = 0; i < pos.Length; i++)
            {
                var part = surfaces[i];
                // 前置原因内部出现主病或部位时，优先取结局中的独立位置。
                var beforeOutcome = text.StartsWith(surfaces[^1], StringComparison.Ordinal) &&
                    text.LastIndexOf(part, StringComparison.Ordinal) >= surfaces[^1].Length;
                pos[i] = i == surfaces.Length - 1 || beforeOutcome ? text.LastIndexOf(part, StringComparison.Ordinal)
                    : text.IndexOf(part, StringComparison.Ordinal);
                if (pos[i] < 0) return;
            }
            var entry = new OverlappingIndexTerms(leaf.SourceId, surfaces[0], Positions: pos,
                Surfaces: surfaces, RequiredExclusion: exclusion);
            if (!map.TryAdd(text, entry) && map[text].TargetId != leaf.SourceId) conflicts.Add(text);
        }

        foreach (var root in inverted ? new[] { roots[1] + roots[0] } : roots)
        {
            if (!root.All(char.IsLetterOrDigit)) continue;
            // 完整子项已经包含部位，独立的性质、器械或定位描述仍需逐项出现。
            if (last.StartsWith(site, StringComparison.Ordinal) && last.Length > site.Length)
            {
                if (words.Length == 3 && inverted) Add(last + root, [root, site, last]);
                if (words.Length == 4 && words[2].EndsWith('性'))
                    Add(words[2] + last + root, [root, site, words[2], last]);
                if (words.Length == 5 && words[3].EndsWith('性') && words[2].All(char.IsLetterOrDigit))
                    Add(last + words[2] + words[3] + root, [root, site, words[2], words[3], last]);
            }
            if (words.Length == 3 && site.EndsWith('性') && last.EndsWith("性" + root, StringComparison.Ordinal) &&
                last.Length > root.Length + 1 && site.Length > 1)
            {
                var prefixTerm = last[..^root.Length];
                Add(prefixTerm + site + root, [root, site, prefixTerm]);
            }
            if (words.Length == 4 && site.EndsWith('性') && last.StartsWith("在" + words[2]) && last.Length > words[2].Length + 1)
                Add(last[1..] + site + root, [root, site, words[2], last[1..]]);

            // 两个部位各自明写主病和关系，不能把伴随项中的主病代替第一项。
            if (words.Length == 5 && words[3] == "伴有" + root && last.EndsWith(site))
                Add(words[2] + site + root + "伴" + last + root, [root, site, words[2], "伴", last + root]);
            if (words.Length == 5 && words[3] == "伴有" && last.EndsWith(words[2]))
                Add(site + words[2] + root + "伴" + last + root, [root, site, words[2], "伴", last + root]);
            // “意指”限定解释父项。括号内排除条件未给出时只允许条件候选。
            if (words.Length == 3 && last.StartsWith("意指" + site, StringComparison.Ordinal) &&
                leaf.OriginalNameZh.Split("(不伴有") is [_, var suffix] && suffix.IndexOf(')') > 0)
            {
                var exclusion = suffix[..suffix.IndexOf(')')];
                var meaning = last[2..] + "所致";
                Add(meaning + root, [root, site, meaning], exclusion);
                var explicitMeaning = last[2..] + "所致" + root + "，不伴有" + exclusion;
                Add(explicitMeaning, [root, site, explicitMeaning]);
            }

            // 已证实的修饰对象必须是同一父项，不能将“疑似”或未写明的检测结果代入。
            if (words.Length == 4 && site == "伴有" && last.EndsWith("已证实", StringComparison.Ordinal) &&
                last.Contains(words[2], StringComparison.Ordinal) && !last.Contains("未证实", StringComparison.Ordinal))
            {
                var prefix = last.StartsWith("其他", StringComparison.Ordinal) ? "其他" : "";
                var confirmed = prefix + "已证实" + last[prefix.Length..^3];
                foreach (var link in new[] { "伴", "伴有" })
                {
                    Add(confirmed + link + root, [root, link, words[2], confirmed]);
                    Add(root + link + confirmed, [root, link, words[2], confirmed]);
                }
            }

            // 受影响对象必须明写在句尾，不允许从妊娠或分娩语境推断胎儿受累。
            if (words.Length == 4 && words[2].StartsWith("影响到", StringComparison.Ordinal) &&
                words[2][3..].Split('或') is [var first, var second] && last.StartsWith("伴有" + site, StringComparison.Ordinal))
                foreach (var subject in new[] { first, second })
                foreach (var verb in new[] { "影响", "影响到" })
                foreach (var link in new[] { "伴", "伴有" })
                    Add(site + root + link + last[2..] + verb + subject, [root, site, verb + subject, link + last[2..]]);

            // 并列标题中的单项必须在上级括号中独立收录。仅取完整“或”前项，不拆出共享词尾。
            if (last.StartsWith("伴有" + site, StringComparison.Ordinal) && last.Split('或') is [var left, var right] &&
                right.Length >= 2 && left.Length > site.Length + 3)
            {
                foreach (var location in siteAliases[(site, last[2..])].Append(site))
                foreach (var link in new[] { "伴", "伴有" })
                {
                    var companion = link + left[2..];
                    if (words.Length == 3)
                        Add(location + root + companion, [root, location, companion]);
                    if (words.Length == 4 && words[2].Split('和') is [var x, var y])
                        foreach (var kind in new[] { x, y })
                            if (kind.Length >= 2 && chain[0].OriginalNameZh.Contains("(" + kind + ")", StringComparison.Ordinal))
                                Add(location + kind + companion, [kind, location, kind, companion]);
                }
            }

            // 前置原因和结局分别保留完整主体，关系词只允许同方向的改写。
            if (words.Length == 4 && words[2] == "由于" && (last.Contains(site) || last.Contains(root)))
                Add(last + "所致" + site + root, [root, site, "所致", last]);
            if (words.Length == 5 && words[3] == "由于" && last.EndsWith(site) && site.Length >= 2)
                Add(last + "所致" + words[2] + site + "性" + root, [root, site + "性", words[2], "所致", last]);
            if (words.Length == 3 && last.StartsWith("继发于" + site, StringComparison.Ordinal))
                Add(last[3..] + "后继发" + site + root, [root, site, last[3..] + "后继发"]);
            if (words.Length == 4 && last.EndsWith(words[2], StringComparison.Ordinal) && last.Length > words[2].Length &&
                site.Length >= 2 && site.All(char.IsLetterOrDigit) && !site.EndsWith('性'))
                Add(last + site + "性" + root, [root, site + "性", words[2], last]);

            // 连续伴随项按原次序展开，不能省略任一合并症。
            if (words.Length >= 4 && words[^2].StartsWith("伴有", StringComparison.Ordinal) &&
                words[^2].Length > 2 && last.StartsWith("伴有", StringComparison.Ordinal) &&
                (last.Contains(root) || last.Contains(site)) && words[1..^2].All(w => w.All(char.IsLetterOrDigit) && w != "伴有"))
            {
                var primary = string.Concat(words[1..^2].Reverse()) + root;
                Add(primary + "伴" + words[^2][2..] + "和" + last[2..],
                    [root, .. words[1..^2], "伴" + words[^2][2..], "和" + last[2..]]);
            }
            if (words.Length == 5 && words[2] == "伴有" && last.StartsWith("伴有", StringComparison.Ordinal) && last.Length > 2)
                foreach (var join in new[] { "及", "和" })
                    Add(site + root + "伴" + words[3] + join + last[2..], [root, site, "伴", words[3], join + last[2..]]);
            if (words.Length == 6 && words[3] == "伴有" && words[2].EndsWith('性') &&
                last.StartsWith("伴有", StringComparison.Ordinal) && last.Length > 2)
            {
                Add(words[2] + site + root + "伴" + words[4] + "及" + last[2..],
                    [root, site, words[2], "伴", words[4], "及" + last[2..]]);
                // 并列的两个完整部位共用同一病名后缀，首项不得是残缺词干。
                if (words[4].EndsWith("疾病") && last.EndsWith("疾病") && words[4].Length > 4 && last.Length > 6 &&
                    words[4][^3] == last[^3] && site.EndsWith(words[4][^3]))
                    Add(words[2] + site + root + "伴" + words[4][..^2] + "及" + last[2..],
                        [root, site, words[2], "伴", words[4][..^2], "及" + last[2..]]);
            }

            // 第二个并列关系不能抹去第一项或将其重复作为第二项。
            if (words.Length == 6 && words[2] == "伴有" && last.Contains(root) && words[4] == "伴有")
                Add(site + root + "伴" + words[3] + "及" + last, [root, site, "伴", words[3], "及", last]);
            if (words.Length == 6 && words[2] == "伴有" && words[3].Contains(root) &&
                words[4].StartsWith("伴有") && last.StartsWith("伴有"))
                Add(site + root + "伴" + words[3] + "、" + words[4][2..] + "及" + last[2..],
                    [root, site, "伴", words[3], "、" + words[4][2..], "及" + last[2..]]);
            if (words.Length == 3 && last.StartsWith("伴有") && last.Length > 2 &&
                (inverted ? last.Contains(roots[0]) : last.Contains(root)))
                Add(site + root + "伴" + last[2..], [root, site, "伴" + last[2..]]);
            if (words.Length == 4 && (words[2].EndsWith("侧") || words[2].EndsWith('性')) &&
                last.StartsWith("伴有") && (last.Contains(root) || last.Contains(site)))
                Add(words[2] + site + root + "伴" + last[2..], [root, site, words[2], "伴" + last[2..]]);
            // “累及”本身表达受累关系，仍要求后续伴随项逐个明写。
            if (words.Length is 5 or 6 && words[2] == "伴有" && words[3].StartsWith("累及") &&
                words[3].Length > 2 && words[4..].All(w => w.StartsWith("伴有") && w.Length > 2))
            {
                var extra = words.Length == 6 ? "及" + last[2..] : "";
                var parts = new List<string> { root, site, "累及", words[3][2..], "伴" + words[4][2..] };
                if (extra.Length > 0) parts.Add(extra);
                Add(site + root + words[3] + parts[4] + extra, parts.ToArray());
            }
            // 多重性质修饰分别附着于主病和伴随病，时相须由该层原表括号明确支持。
            if (words.Length is 6 or 7 && words[3] == "伴有" && words[2].EndsWith('性') &&
                words[5].EndsWith('性') && words[5].Contains(site) &&
                (words.Length == 6 || last.StartsWith("伴有") && last.Length > 2))
            {
                foreach (var phase in new[] { "慢性", "急性" })
                {
                    if (!chain[2].OriginalNameZh.Contains("(" + phase + ")")) continue;
                    var prefix = phase + words[2] + site + root + "伴" + words[5] + words[4];
                    string[] parts = [root, site, phase + words[2], "伴", words[4], words[5]];
                    if (words.Length == 6) Add(prefix, parts);
                    else
                    {
                        Add(prefix + "及" + last[2..], [.. parts, "及" + last[2..]]);
                        if (last.EndsWith("加重")) Add(prefix + last[2..], [.. parts, last[2..]]);
                    }
                }
            }
            // 表数量的主导词修饰两侧各自的部位，不能由其中一侧推得另一侧数量。
            if (root is "双" or "单" && (words.Length == 3 && last.StartsWith("伴有" + root) ||
                words.Length == 4 && words[2] == "伴有" && last.StartsWith(root)))
            {
                if (words.Length == 3) Add(root + site + "伴" + last[2..], [root, site, "伴" + last[2..]]);
                else Add(root + site + "伴" + last, [root, site, "伴", last]);
            }

            // 多部位并列要求两个完整部位，或明确的双侧、上下共尾结构。
            if (words.Length == 6 && words[4] is "和" or "伴有" && words[3] is "上" or "下")
            {
                var side = words[3];
                var part = words[2];
                var main = side + part;
                var link = last.Contains('、') ? "、" : "和";
                Add(main + link + last + site + root, [root, site, part, side, link, last]);
                if (words[4] == "伴有")
                    Add(main + "伴" + last + site + root, [root, site, part, side, "伴", last]);
                if (last == "另一" + main)
                    Add("双" + main + site + root, [root, site, part, side, "双", "双" + main]);
                if (side == "上" && last == "下" + part)
                    Add("上下" + part + site + root, [root, site, part, side, "上下", last]);
            }
            if (words.Length == 6 && words[4] is "上" or "下" && last.EndsWith(words[3]) &&
                (words[4] == "上" ? "下" : "上") + words[3] == last)
                Add(words[4] + words[3] + "及" + last + words[2] + site + root,
                    [root, site, words[2], words[3], words[4], "及" + last]);
            if (words.Length == 5 && site == "多发性" && words[3] == "和" && last.Contains('和'))
                Add(words[2] + "、" + last + site + root, [root, site, words[2], "、", last]);
            if (words.Length is 4 or 5 && last.StartsWith("其他") && last.EndsWith(site) &&
                (words.Length == 4 || words[3] == "伴有"))
            {
                if (words.Length == 4)
                    Add(words[2] + site + "合并" + last + root, [root, site, words[2], "合并" + last]);
                else
                    Add(words[2] + site + root + "伴" + last + root, [root, site, words[2], "伴", last + root]);
            }
            // 随诊必须同时明写治疗、治疗对象和治疗后的检查目的。
            if (words.Length == 5 && site == "后" && last.EndsWith(words[2]) && last.Length > words[2].Length)
                Add(words[3] + last + "后随诊" + root, [root, "后随诊", words[2], words[3], last]);

            // 倒装的性质限定前置。保留关系词和完整部位，不能只取逗号的一侧。
            if (words.Length == 3 && last.Split('，') is [var head, var modifier] &&
                modifier.EndsWith('性') && head.Contains(site))
            {
                if (head.StartsWith("伴有"))
                {
                    var tail = "伴" + modifier + head[2..];
                    Add(site + root + tail, [root, site, tail]);
                }
                else Add(modifier + head + root, [root, site, modifier + head]);
            }
            // 末项倒装的“水平”定位必须明写，保留多处和具体组织。
            if (last.Split('，') is [var tissue, ..] pieces && pieces.Length >= 2 && pieces[^1].EndsWith("水平", StringComparison.Ordinal) &&
                tissue.EndsWith(site, StringComparison.Ordinal) && tissue.Length > site.Length)
            {
                if (words.Length == 3) {
                    var detail = string.Concat(pieces.Reverse());
                    Add(detail + root, [root, site, detail]);
                }
                if (words.Length == 4 && pieces.Length == 2)
                {
                    var detail = pieces[1] + words[2] + tissue;
                    Add(detail + root, [root, site, words[2], detail]);
                }
            }
        }
    }
}

