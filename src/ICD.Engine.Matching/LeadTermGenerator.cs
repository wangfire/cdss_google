using System.Collections.Frozen;
using System.Collections.Immutable;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// 多主导词并行生成器（数据库词典驱动 + 通用结构化成分入口，无单病种硬编码）。
/// </summary>
public sealed class LeadTermGenerator : ILeadTermGenerator
{
    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<LeadTermAliasRuntime>>> DefaultAliases =
        new(DefaultMedicalDictionarySeed.GetDefaultLeadTermAliases);

    public IReadOnlyList<LeadTermCandidate> Generate(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        int maxCandidates)
    {
        var candidates = new List<LeadTermCandidate>(12);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positiveEntities = parseResult.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive && e.Dimension != "FallbackModifier")
            .ToList();

        void TryAdd(string term, string sourceType, string reason, decimal confidence)
        {
            if (string.IsNullOrWhiteSpace(term)) return;
            foreach (var mapped in IndexMatchSynonymHelper.ExpandForIndexSearch(term, snapshot))
            {
                // 「传染性」属于子节点修饰词而非独立疾病主导词，禁止由「感染性」同义扩词反拉出如「单核细胞增多症，传染性」等 L0 复合根
                if (mapped == "传染性" && !string.Equals(term, mapped, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!snapshot.RootNodesByTerm.TryGetValue(mapped, out var roots) || roots.IsDefaultOrEmpty)
                    continue;

                foreach (var root in roots)
                {
                    var dedupKey = $"{root.SourceId}";
                    if (seen.Add(dedupKey))
                    {
                        candidates.Add(new LeadTermCandidate(mapped, sourceType, reason, root.SourceId, confidence));
                    }
                }

                // 全库仅存在极少数「X的 / X」并存 L0 引导根（如 异常的/异常），原文含「X的」时同步补充该入口
                var deMapped = mapped + "的";
                if (parseResult.NormalizedText.Contains(deMapped, StringComparison.Ordinal) &&
                    snapshot.RootNodesByTerm.TryGetValue(deMapped, out var deRoots) &&
                    !deRoots.IsDefaultOrEmpty)
                {
                    foreach (var root in deRoots)
                    {
                        var dedupKey = $"{root.SourceId}";
                        if (seen.Add(dedupKey))
                        {
                            candidates.Add(new LeadTermCandidate(deMapped, sourceType, $"{reason}(带'的'引导词)", root.SourceId, confidence * 0.99m));
                        }
                    }
                }
            }
        }

        // 1. 按结构化成分角色分层生成主导词入口（PrimaryDisease > Complication/Manifestation）
        if (parseResult.StructuredProfile is { Components.Count: > 0 } profile)
        {
            foreach (var comp in profile.Components)
            {
                if (comp.Role == DiagnosisComponentRole.PrimaryDisease)
                {
                    TryAdd(comp.SurfaceText, "PrimaryDisease", $"主疾病成分[{comp.SurfaceText}]", 1.00m);
                    if (!string.Equals(comp.NormalizedName, comp.SurfaceText, StringComparison.Ordinal))
                        TryAdd(comp.NormalizedName, "PrimaryNormalized", $"规范主疾病[{comp.NormalizedName}]", 0.97m);
                }
                else if (comp.Role is DiagnosisComponentRole.Complication or DiagnosisComponentRole.Manifestation)
                {
                    TryAdd(comp.SurfaceText, comp.Role.ToString(), $"伴随/并发症成分[{comp.SurfaceText}]", 0.94m);
                    if (!string.Equals(comp.NormalizedName, comp.SurfaceText, StringComparison.Ordinal))
                        TryAdd(comp.NormalizedName, comp.Role.ToString(), $"规范并发成分[{comp.NormalizedName}]", 0.92m);
                }
            }
        }

        // 1b. 核心疾病词及其规范入口（仅处理 PresentPositive 实体）
        foreach (var dis in positiveEntities.Where(e => e.Dimension == "CoreDisease"))
        {
            var leadConf = dis.NormalizedValue is "后遗症" or "晚期效应" ? 1.05m : 1.00m;
            var leadSrc = dis.NormalizedValue is "后遗症" or "晚期效应" ? "SequelaeLead" : "CoreDisease";
            TryAdd(dis.SurfaceText, leadSrc, $"核心疾病[{dis.SurfaceText}]", leadConf);
            if (!string.Equals(dis.NormalizedValue, dis.SurfaceText, StringComparison.Ordinal))
                TryAdd(dis.NormalizedValue, "NormalizedDisease", $"规范疾病[{dis.NormalizedValue}]", 0.96m);

            // 病原体亚型 + 疾病名 → 独立主导词入口（如「弗氏」+「痢疾」→「弗氏痢疾」[10216] A03.1）
            foreach (var sub in positiveEntities.Where(e => e.Dimension == "PathogenSubtype" && e.Source != "semantic-inference"))
            {
                foreach (var diseaseTerm in new[] { dis.SurfaceText, dis.NormalizedValue })
                {
                    if (string.IsNullOrWhiteSpace(sub.NormalizedValue) || string.IsNullOrWhiteSpace(diseaseTerm))
                        continue;
                    TryAdd(sub.NormalizedValue + diseaseTerm, "PathogenSubtypeLead",
                        $"病原体亚型独立主导词入口[{sub.NormalizedValue}{diseaseTerm}]", 0.93m);
                }
            }
            // 属级病原体 + "病" → 独立主导词入口（仅当该主导词本身为空编码或纯转引节点时启用）
            foreach (var patho in positiveEntities.Where(e => e.Dimension == "Pathogen" && e.Source != "semantic-inference"))
            {
                if (string.IsNullOrWhiteSpace(patho.NormalizedValue))
                    continue;

                var genusLead = patho.NormalizedValue + "病";
                if (snapshot.RootNodesByTerm.TryGetValue(genusLead, out var genusRoots) && !genusRoots.IsDefaultOrEmpty)
                {
                    var allPureRedirectOrEmpty = genusRoots.All(root =>
                        string.IsNullOrWhiteSpace(root.RawCode) ||
                        root.RedirectType != RedirectType.None);
                    if (!allPureRedirectOrEmpty)
                        continue;

                    TryAdd(genusLead, "PathogenGenusLead",
                        $"属级病原体独立主导词入口[{genusLead}]", 0.90m);
                }
            }
            if (dis.CanonicalConceptId == "DIS_TUBULOINTERSTITIAL" ||
                dis.CanonicalConceptId.StartsWith("IDX_DISORDER_", StringComparison.Ordinal))
            {
                TryAdd("疾患", "DisorderLead", $"疾患主导词入口[{dis.SurfaceText}]", 0.96m);
                TryAdd("病", "DiseaseLead", $"疾病主导词入口[{dis.SurfaceText}]", 0.92m);
            }
            // 平行双根「X病 ↔ 病 -> X」（如 肺病/脑病/肠病/关节病 等）：
            // 当诊断含额外正向临床要素且「病」根下存在同名直接 L1 子节点时，同步打开「病」树以获取深层细化链。
            if (positiveEntities.Count >= 2 &&
                snapshot.RootNodesByTerm.TryGetValue("病", out var disRoots) &&
                !disRoots.IsDefaultOrEmpty)
            {
                foreach (var d in new[] { dis.SurfaceText, dis.NormalizedValue })
                {
                    if (string.IsNullOrWhiteSpace(d) || d.Length is < 2 or > 4 || !d.EndsWith("病", StringComparison.Ordinal) || d == "疾病")
                        continue;
                    var stem = d[..^1];
                    var hasDiseaseL1Stem = disRoots.Any(dr =>
                        snapshot.GetChildren(dr.SourceId).Any(ch =>
                            ch.Level == 1 &&
                            (ch.CleanNameZh.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                             IndexTermSplitter.SplitCommaSegments(ch.CleanNameZh)
                                 .Any(seg => seg.Equals(stem, StringComparison.OrdinalIgnoreCase)))));
                    if (hasDiseaseL1Stem)
                    {
                        TryAdd("病", "DiseaseCompoundRoot", $"复合病名平行根入口[{d}->病->{stem}]", 0.90m);
                        break;
                    }
                }
            }
        }

        // 1c. 数据库词典驱动的主导词映射扩展（LeadTermAlias，替代单病种硬编码 if）
        var aliasMap = snapshot.LeadTermAliasesByConcept.Count > 0
            ? snapshot.LeadTermAliasesByConcept
            : DefaultAliases.Value;
        foreach (var ent in positiveEntities)
        {
            if (string.IsNullOrWhiteSpace(ent.CanonicalConceptId) ||
                !aliasMap.TryGetValue(ent.CanonicalConceptId, out var aliases) ||
                aliases.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (var alias in aliases)
            {
                if (!CheckLeadAliasConstraint(alias.ContextConstraint, positiveEntities))
                    continue;
                TryAdd(alias.TargetIndexText, "DictionaryLeadAlias",
                    $"词典主导词映射[{ent.NormalizedValue}->{alias.TargetIndexText}]", alias.ConfidenceWeight);
            }
        }

        // 2. 病因/暴露方式主导词入口（如 过量、药物）
        foreach (var et in positiveEntities.Where(e => e.Dimension == "Etiology"))
        {
            TryAdd(et.NormalizedValue, "Etiology", $"病因/暴露[{et.SurfaceText}]", 0.95m);
            TryAdd(et.SurfaceText, "Etiology", $"病因/暴露[{et.SurfaceText}]", 0.92m);
        }

        // 3. 感染与病原体广义入口
        var hasExplicitPathogen = positiveEntities.Any(e =>
            e.Dimension == "Pathogen" && e.Source != "semantic-inference");
        var hasPathogenSpecies = positiveEntities.Any(e =>
            e.Dimension == "PathogenSubtype" && e.Source != "semantic-inference" &&
            e.CanonicalConceptId.StartsWith("SUB_", StringComparison.Ordinal) &&
            !e.CanonicalConceptId.StartsWith("BIOVAR_", StringComparison.Ordinal) &&
            !e.CanonicalConceptId.StartsWith("SEROGROUP_", StringComparison.Ordinal));
        if (hasExplicitPathogen || hasPathogenSpecies ||
            positiveEntities.Any(e => e.NormalizedValue.Contains("感染", StringComparison.Ordinal)) ||
            positiveEntities.Any(e => e.CanonicalConceptId == "DIS_FOOD_POISONING"))
        {
            TryAdd("感染", "BroadInfection", "存在病原体或感染病变，补充广义感染入口", 0.88m);
            if (positiveEntities.Any(e =>
                    e.Dimension == "AnatomicalSite" &&
                    e.NormalizedValue == "肠道" &&
                    e.Source != "semantic-inference") ||
                positiveEntities.Any(e =>
                    e.Dimension == "CoreDisease" &&
                    e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "结肠炎" or "小肠结肠炎" or "腹泻"))
            {
                TryAdd("小肠炎", "IntestinalInfection", "肠道感染补充小肠炎主导词入口", 0.91m);
            }

            var hasDedicatedInfectionCore = positiveEntities.Any(e =>
                e.Dimension == "CoreDisease" &&
                (e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "腹泻" or "细菌性痢疾" or "痢疾" or "食物中毒" or "感染" or "伤寒" or "副伤寒" or "霍乱" or "败血症" or "脓毒症" or "脓毒血症" or "脓毒败血症" ||
                 e.CanonicalConceptId == "DIS_TUBULOINTERSTITIAL" ||
                 e.CanonicalConceptId.StartsWith("IDX_DISORDER_", StringComparison.Ordinal)));
            if (!hasDedicatedInfectionCore)
            {
                foreach (var p in positiveEntities.Where(e => e.Dimension == "Pathogen" && e.Source != "semantic-inference"))
                {
                    TryAdd(p.NormalizedValue + "病", "PathogenDisease", $"病原体病因主导词[{p.SurfaceText}]", 0.92m);
                    TryAdd(p.NormalizedValue, "PathogenRoot", $"病原体主导词[{p.SurfaceText}]", 0.89m);
                }
            }
            else
            {
                var nonInfectionCores = positiveEntities
                    .Where(e => e.Dimension == "CoreDisease" && e.NormalizedValue != "感染")
                    .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (nonInfectionCores.Count > 0)
                {
                    foreach (var p in positiveEntities.Where(e => e.Dimension == "Pathogen" && e.Source != "semantic-inference"))
                    {
                        if (snapshot.RootNodesByTerm.TryGetValue(p.NormalizedValue, out var pRoots) &&
                            pRoots.Any(r => !r.IsLeaf &&
                                snapshot.GetChildren(r.SourceId).Any(ch =>
                                    !ch.Codes.IsDefaultOrEmpty &&
                                    nonInfectionCores.Contains(ch.CleanNameZh))))
                        {
                            TryAdd(p.NormalizedValue, "PathogenDirectCoreTree", $"病原体专属疾病子树入口[{p.NormalizedValue}]", 0.94m);
                        }
                    }
                }

                if (positiveEntities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "感染"))
                {
                    // 即使核心词为「感染」，若显式病原体在索引库拥有自带「感染」分支的非叶专属大树（如 分枝杆菌(感染) A31），也须放行
                    foreach (var p in positiveEntities.Where(e => e.Dimension == "Pathogen" && e.Source != "semantic-inference"))
                    {
                        if (snapshot.RootNodesByTerm.TryGetValue(p.NormalizedValue, out var pRoots) &&
                            pRoots.Any(r => !r.IsLeaf &&
                                (r.OriginalNameZh.Contains("感染", StringComparison.Ordinal) ||
                                 r.NonEssentialModifiers.Any(m => m.Contains("感染", StringComparison.Ordinal)))))
                        {
                            TryAdd(p.NormalizedValue, "PathogenInfectionTree", $"病原体专属感染树入口[{p.NormalizedValue}]", 0.93m);
                        }
                        else if (!snapshot.RootNodesByTerm.ContainsKey(p.NormalizedValue) &&
                                 snapshot.RootNodesByTerm.TryGetValue(p.NormalizedValue + "病", out var disRoots) &&
                                 disRoots.Any(r => !r.IsLeaf && snapshot.GetChildren(r.SourceId).Length >= 3))
                        {
                            TryAdd(p.NormalizedValue + "病", "PathogenInfectionTree", $"病原体专属疾病树入口[{p.NormalizedValue}病]", 0.93m);
                        }
                    }
                }
            }
        }

        // 4. 术后/操作后并发症入口
        if (parseResult.Relations.Any(r => r.RelationType is "FOLLOWING_PROCEDURE" or "LOCATED_AT_WOUND" or "CAUSED_BY_PROCEDURE"))
        {
            TryAdd("并发症", "PostproceduralComplication", "存在术后/操作后或伤口关联，补充并发症入口", 0.86m);
        }

        // 5. 耐药独立入口
        if (positiveEntities.Any(e => e.Dimension == "DrugResistance"))
        {
            TryAdd("耐药", "DrugResistance", "存在耐药属性，补充耐药入口", 0.85m);
        }

        // 5b. 核型表达式入口（如 45,X / 46,XX / 46,XY / 47,XXX / 47,XYY -> 引导根「核型」[14432]）
        if (positiveEntities.Any(e => e.Source == "karyotype-pattern"))
        {
            TryAdd("核型", "KaryotypeLead", "存在标准染色体核型表达，补充核型入口", 0.95m);
        }

        // 6. 新生儿/婴儿腹泻或肠炎补充入口（非先天性）
        if (positiveEntities.Any(e => e.Dimension == "NeonatalContext") &&
            positiveEntities.Any(e => e.NormalizedValue.Contains("肠炎", StringComparison.Ordinal) || e.NormalizedValue.Contains("腹泻", StringComparison.Ordinal)))
        {
            TryAdd("腹泻", "NeonatalDiarrhea", "新生儿肠道感染补充婴儿腹泻入口", 0.82m);
        }

        // 7. 陈旧性病变补充后遗症桥接入口（由语义仲裁层按“原病树自带陈旧节点绝对优先”双层分流）
        if (positiveEntities.Any(e => e.CanonicalConceptId == "MOD_OLD_SEQUELAE") &&
            !positiveEntities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue is "后遗症" or "晚期效应"))
        {
            TryAdd("后遗症", "OldLesionSequelaeBridge", "陈旧性病变补充后遗症桥接入口", 0.90m);
        }

        // 7b. 解剖复合名词以「炎」结尾且末尾词元被保护/误拆（如 视神经乳头炎 / 视乳头炎）时，补充「视神经炎」主导词入口（对应 [35793] H46）
        if ((parseResult.NormalizedText.Contains("视神经乳头炎", StringComparison.Ordinal) ||
             parseResult.NormalizedText.Contains("视乳头炎", StringComparison.Ordinal)) &&
            !parseResult.NormalizedText.Contains("非视神经", StringComparison.Ordinal))
        {
            TryAdd("视神经炎", "OpticPapillaAlias", "视神经乳头炎等价于视神经炎主导词入口", 0.95m);
        }

        // 7c. 遵循第三卷官方转引 [24388]「灼伤 - 见 烧伤，按部位」：诊断含「灼伤」（且非「腐蚀」）时补充「烧伤」主导词入口。
        if (parseResult.NormalizedText.Contains("灼伤", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("腐蚀", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("非灼伤", StringComparison.Ordinal))
        {
            TryAdd("烧伤", "ScaldBurnRedirect", "依第三卷[24388]灼伤转引补充烧伤主导词入口", 0.96m);
        }

        // 7d. 遵循第三卷官方转引 [49680]「肿物 -> 特指的器官 NEC - 见 病，按部位」：
        // 当核心疾病为「肿物」且存在具体解剖部位在 [49660] 肿物下无直接子节点、但在 [2972] 病下存在同名 L1 器官节点时，
        // 以受控 SourceType="MassBySiteRedirect" 打开 [2972] 病（仅限匹配 L1 器官节点，禁转引与深爬）。
        if (positiveEntities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "肿物") &&
            !parseResult.NormalizedText.Contains("囊性", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("恶性", StringComparison.Ordinal) &&
            snapshot.NodesBySourceId.ContainsKey(49660) &&
            snapshot.NodesBySourceId.ContainsKey(2972))
        {
            var massChildren = snapshot.GetChildren(49660);
            var disChildren = snapshot.GetChildren(2972);
            var hasUncoveredOrgan = positiveEntities
                .Where(e => e.Dimension == "AnatomicalSite")
                .Any(site =>
                {
                    var sNorm = site.NormalizedValue;
                    var sSurf = site.SurfaceText;
                    var sShort = sSurf.EndsWith('部') && sSurf.Length >= 2 ? sSurf[..^1] : sSurf;
                    var inMass = massChildren.Any(ch =>
                        string.Equals(ch.CleanNameZh, sNorm, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ch.CleanNameZh, sSurf, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(ch.CleanNameZh, sShort, StringComparison.OrdinalIgnoreCase) ||
                        (!ch.NonEssentialModifiers.IsDefaultOrEmpty &&
                         ch.NonEssentialModifiers.Any(m =>
                             string.Equals(m, sNorm, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(m, sSurf, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(m, sShort, StringComparison.OrdinalIgnoreCase))) ||
                        (!ch.BracketSynonyms.IsDefaultOrEmpty &&
                         ch.BracketSynonyms.Any(b =>
                             string.Equals(b, sNorm, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(b, sSurf, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(b, sShort, StringComparison.OrdinalIgnoreCase))));
                    if (inMass) return false;
                    return disChildren.Any(ch =>
                        !ch.Codes.IsDefaultOrEmpty &&
                        (string.Equals(ch.CleanNameZh, sNorm, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(ch.CleanNameZh, sSurf, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(ch.CleanNameZh, sShort, StringComparison.OrdinalIgnoreCase)));
                });
            if (hasUncoveredOrgan && seen.Add("2972"))
            {
                candidates.Add(new LeadTermCandidate("病", "MassBySiteRedirect", "依第三卷[49680]肿物->特指器官见病，按部位", 2972, 0.90m));
            }
        }

        // 7e. 通用临床术语等价「变形 → 畸形」（对应 [16318] 畸形 -> 屈曲/脚趾/前臂/肘/腕/手/膝/肢 后天性畸形 M20/M21）。
        if (parseResult.NormalizedText.Contains("变形", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("畸形", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("变形菌", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("非变形", StringComparison.Ordinal))
        {
            TryAdd("畸形", "DeformityAlias", "临床「变形」等价补充「畸形」主导词入口", 0.92m);
        }

        // 7f. 复合词官方译名子串替换直击 L0 根（如「唾液腺管扩张」->「涎腺管扩张」[42202] K11.8、「唾液腺病」->「涎腺病」[42201] K11.9）。
        if (snapshot.IndexSynonymsByTerm.Count > 0 && parseResult.NormalizedText.Length >= 3)
        {
            var rawText = parseResult.NormalizedText;
            foreach (var kv in snapshot.IndexSynonymsByTerm)
            {
                if (kv.Key.Length < 2 || kv.Value.IsDefaultOrEmpty || !rawText.Contains(kv.Key, StringComparison.Ordinal))
                    continue;
                foreach (var alt in kv.Value)
                {
                    if (alt.Length < 2 || string.Equals(alt, kv.Key, StringComparison.Ordinal))
                        continue;
                    var replaced = rawText.Replace(kv.Key, alt, StringComparison.Ordinal);
                    if (replaced.Length >= 3 && snapshot.RootNodesByTerm.ContainsKey(replaced))
                        TryAdd(replaced, "TranslatedCompoundRoot", $"官方译名复合根[{kv.Key}->{alt}]: {replaced}", 0.96m);
                }
            }
        }

        // 7g. 完整诊断文本精确命中 L0 引导根（含 U+2013 短破折号转引根如 [7043]「迪格奥尔格综合征 – 见 德乔治综合征」），
        // 避免分词器将复合专名切碎后丢失官方直连入口。
        if (parseResult.NormalizedText.Length >= 2 &&
            snapshot.RootNodesByTerm.TryGetValue(parseResult.NormalizedText, out var fullExactRoots) &&
            !fullExactRoots.IsDefaultOrEmpty)
        {
            foreach (var root in fullExactRoots)
            {
                if (seen.Add($"{root.SourceId}"))
                    candidates.Add(new LeadTermCandidate(parseResult.NormalizedText, "ExactFullTextRoot", $"完整文本直击L0根[{parseResult.NormalizedText}]", root.SourceId, 0.99m));
            }
        }

        // 7h. 遵循第三卷官方转引 [9429]「分离 -> 骨骺(生长)，创伤性 - 作为骨折，按部位编码」：
        // 诊断含「骨骺」且含「分离」（排除非创伤性/非骨骺）时，以受控 SourceType="EpiphysisFractureRedirect" 打开 [13263] 骨折。
        if (parseResult.NormalizedText.Contains("骨骺", StringComparison.Ordinal) &&
            parseResult.NormalizedText.Contains("分离", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("非创伤", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("非骨骺", StringComparison.Ordinal) &&
            snapshot.NodesBySourceId.ContainsKey(13263) &&
            seen.Add("13263"))
        {
            candidates.Add(new LeadTermCandidate("骨折", "EpiphysisFractureRedirect", "依第三卷[9429]骨骺分离作为骨折按部位编码", 13263, 0.95m));
        }

        // 注意：同一规范词可能对应多个 Level=0 节点，按置信度优先保留（最多放宽至 maxCandidates * 3 个根节点以防遗漏同义双入口如 49725 与 49767 中毒）
        var hardCap = Math.Max(maxCandidates * 3, 12);
        return candidates
            .OrderByDescending(c => c.Confidence)
            .Take(hardCap)
            .ToList();
    }

    private static bool CheckLeadAliasConstraint(string? constraint, IReadOnlyList<ParsedEntity> positiveEntities)
    {
        if (string.IsNullOrWhiteSpace(constraint)) return true;
        if (constraint.StartsWith("RequireConcept:", StringComparison.Ordinal))
        {
            var targetConcept = constraint["RequireConcept:".Length..];
            return positiveEntities.Any(e => e.CanonicalConceptId == targetConcept);
        }
        return true;
    }
}
