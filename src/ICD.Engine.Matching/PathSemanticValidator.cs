using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// 路径语义一致性校验器（V2.1 第 7.4 节：离线 + 运行时双重防错挂、防越界误匹配）。
/// </summary>
public sealed class PathSemanticValidator : IPathSemanticValidator
{
    public IReadOnlyList<PathSemanticValidation> ValidateAll(
        IReadOnlyList<IndexMatchPath> paths,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot)
    {
        var results = new List<PathSemanticValidation>(paths.Count);
        var diagTaxons = parseResult.Entities
            .Where(e => !string.IsNullOrEmpty(e.TaxonClass))
            .Select(e => e.TaxonClass!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var isOverdose = parseResult.Entities.Any(e => e.NormalizedValue == "过量");
        var isFoodPoisoning = parseResult.DiseaseCategoryHint == "FoodPoisoning";
        var hasSepsis = parseResult.Entities.Any(e => e.CanonicalConceptId == "DIS_SEPSIS");
        var hasAnaphylaxis = parseResult.Entities.Any(e => e.CanonicalConceptId == "DIS_ANAPHYLAXIS");
        var hasEyeSpecializedScar = paths.Any(p => p.PrimarySubcategoryCode == "H59.8" && p.Nodes.Any(n => n.CleanNameZh.Contains("视网膜")));
        var hasNeonatal = parseResult.Entities.Any(e => e.Dimension == "NeonatalContext");
        var hasExplicitPerinatalOrCongenital = parseResult.NormalizedText.Contains("先天性", StringComparison.Ordinal) ||
                                               parseResult.NormalizedText.Contains("围生期", StringComparison.Ordinal) ||
                                               parseResult.NormalizedText.Contains("宫内", StringComparison.Ordinal) ||
                                               parseResult.NormalizedText.Contains("母婴", StringComparison.Ordinal);
        var hasSpecificOrganInfectionBranch = paths.Any(p =>
            p.PrimarySubcategoryCode is not ("P39.8" or "P39.9" or "P78.3") &&
            p.ConsumedTokens.Count >= 2);
        var hasEntericDiseaseContext = parseResult.Entities.Any(e =>
                e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "结肠炎" or "腹泻" or "痢疾" or "细菌性痢疾" or "肠道" or "食物中毒" or "霍乱")
            || parseResult.NormalizedText.Contains("肠", StringComparison.Ordinal)
            || parseResult.NormalizedText.Contains("腹泻", StringComparison.Ordinal)
            || parseResult.NormalizedText.Contains("痢疾", StringComparison.Ordinal);

        var specificPathogens = PathogenSpecificityHelper.GetSpecificPathogens(parseResult);
        var hasSpecificPathogen = specificPathogens.Count > 0;
        var hasExplicitEntericPathogen = hasEntericDiseaseContext && hasSpecificPathogen;

        // 诊断已明确肠道部位（解剖部位或疾病名本身即肠道感染）
        var hasIntestinalSiteContext = parseResult.Entities.Any(e =>
            (e.Dimension == "AnatomicalSite" && e.NormalizedValue == "肠道") ||
            (e.Dimension == "CoreDisease" &&
             e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "结肠炎" or "小肠结肠炎" or "腹泻"));

        // 诊断的核心疾病本身是器官特异性疾病（对应某个器官系统的 ICD 类目），
        // 而非「感染」「肠炎」这类泛化概念。
        // 判据：CoreDisease 名称不以「感染」结尾（排除「×××感染」这类以感染为概念的诊断），
        // 且不等于「肠炎」等泛化肠道概念。
        // 这样「甲氧西林敏感金黄色葡萄球菌感染」「链球菌感染综合征」不受影响，
        // 而「龟头炎」「肺炎」「结肠炎」等器官疾病可生效。
        var hasOrganSpecificDisease = parseResult.Entities.Any(e =>
            e.Dimension == "CoreDisease" &&
            e.CanonicalConceptId != "DIS_INFECTION" &&
            !e.NormalizedValue.EndsWith("感染", StringComparison.Ordinal) &&
            e.NormalizedValue is not ("肠炎" or "小肠炎" or "胃肠炎" or "结肠炎" or "小肠结肠炎" or "腹泻"));

        // 判断同一父链前缀是否有更深层具体节点已被命中（防止同时把粗略中间节点如 18843 A16.2 / 1064 H31.0 / 14304 T78.4 / 8744 T88.7 当成主候选）
        var allNodePrefixes = paths.Select(p => string.Join(">", p.Nodes.Select(n => n.SourceId))).ToList();

        foreach (var path in paths)
        {
            var msgs = new List<string>(path.ConditionWarnings);
            var status = path.InitialSemanticStatus;
            string? overriddenBy = null;

            // 1. 离线质检表标记拦截（Suspect / Blocked）
            foreach (var step in path.Nodes)
            {
                if (!snapshot.NodesBySourceId.TryGetValue(step.SourceId, out var rt)) continue;
                if (rt.DataQualityStatus == "Blocked")
                {
                    status = PathSemanticStatus.Invalid;
                    msgs.Add($"节点[{step.SourceId}:{step.CleanNameZh}]在质检库中已标记为 Blocked。");
                }
                else if (rt.DataQualityStatus == "Suspect" && status < PathSemanticStatus.Suspect)
                {
                    status = PathSemanticStatus.Suspect;
                    msgs.Add($"节点[{step.SourceId}:{step.CleanNameZh}]存在离线数据质量存疑标记(Suspect)。");
                }
            }

            // 2. 运行时微生物/病原体跨属冲突检查（如 42744 肠病毒 Virus vs 大肠杆菌 Bacteria）
            var hasDownstreamExplicitDiagPathogen = false;
            if (diagTaxons.Count > 0 && path.Nodes.Count >= 2)
            {
                var diagPathTokens = parseResult.Entities
                    .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                                e.Dimension is "Pathogen" or "PathogenSubtype" &&
                                e.Source != "semantic-inference")
                    .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                    .Where(t => t.Length >= 2)
                    .SelectMany(t => new[] { t, t.TrimEnd('性', '的', '菌') })
                    .Where(t => t.Length >= 2)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (diagPathTokens.Count > 0)
                {
                    hasDownstreamExplicitDiagPathogen = path.Nodes.Skip(1).Any(childStep =>
                        diagPathTokens.Any(pt => childStep.CleanNameZh.Contains(pt, StringComparison.OrdinalIgnoreCase)));
                }
            }

            foreach (var step in path.Nodes)
            {
                if (step.Level == 0 && hasDownstreamExplicitDiagPathogen)
                    continue;

                var nodeTaxons = snapshot.GetSemanticTags(step.SourceId)
                    .Where(t => t.TagCategory == "TaxonClass")
                    .Select(t => t.TagValue)
                    .ToList();

                if (nodeTaxons.Count > 0 && diagTaxons.Count > 0)
                {
                    foreach (var nt in nodeTaxons)
                    {
                        if (!diagTaxons.Contains(nt))
                        {
                            status = PathSemanticStatus.Suspect;
                            msgs.Add($"PathogenTaxonMismatch: 路径节点[{step.SourceId}:{step.CleanNameZh}]属于[{nt}]，与诊断病原体大类[{string.Join("/", diagTaxons)}]跨属冲突。");
                        }
                    }
                }
            }

            // 3. 用药暴露模式语义冲突检查（如过量诊断撞 ProperUseOnly 节点 T88.7）
            var tailNode = path.Nodes[^1];
            var tailTags = snapshot.GetSemanticTags(tailNode.SourceId);
            if (isOverdose && tailTags.Any(t => t.TagCategory == "ExposureMode" && t.TagValue == "ProperUseOnly"))
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add($"ExposureModeConflict: 节点[{tailNode.SourceId}:{tailNode.CleanNameZh}]仅限恰当使用正确药物，与“过量”冲突。");
            }

            // 4. 临床前置条件约束（如 14316 T78.2 Anaphylaxis vs 局部过敏）
            if (!hasAnaphylaxis && tailTags.Any(t => t.TagCategory == "ClinicalConstraint" && t.TagValue == "AnaphylaxisOnly"))
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add($"ClinicalConstraintMismatch: 节点[{tailNode.SourceId}]英文原意为Anaphylaxis(全身过敏性休克)，与诊断“局部过敏”冲突。");
            }

            // 5. 疾病类型跨类冲突（如食物中毒 vs 普通葡萄球菌肠炎 A04.8）
            if (isFoodPoisoning && path.PrimarySubcategoryCode == "A04.8")
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add("DiseaseTypeMismatch: 诊断为食物中毒(FoodPoisoning)，排除普通细菌性肠炎A04.8。");
            }

            // 6. 无败血症禁止走败血症码 A41.4
            if (!hasSepsis && path.PrimarySubcategoryCode == "A41.4")
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add("MissingCoreCondition: 诊断未描述败血症，排除A41.4。");
            }

            // 6b. 存在明确感染病原体时，排除非感染性腹泻 P78.3；且无先天/围生期说明时，隔离患者年龄(新生儿)与 P39.8/P39.9
            if (diagTaxons.Count > 0 && path.PrimarySubcategoryCode == "P78.3")
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add("NonInfectiousExclusion: 诊断存在明确感染性病原体，排除新生儿非感染性腹泻P78.3。");
            }
            if (hasNeonatal && !hasExplicitPerinatalOrCongenital && hasSpecificOrganInfectionBranch &&
                path.PrimarySubcategoryCode is "P39.8" or "P39.9")
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add("AgeVsPerinatalIsolation: “新生儿”属患者年龄属性，原文未说明先天性或围生期起源，不可仅凭年龄归入P39.8/P39.9。");
            }

            // 6c. 交叉验证入口单码抑制（如从 [35324] 肾盂肾炎 进入但未命中双重编码且原文未提肾盂肾炎，禁止输出默认/转引单码 N12）
            if (path.Nodes[0].SourceId == 35324 &&
                !path.IsDaggerStar &&
                !parseResult.NormalizedText.Contains("肾盂肾炎", StringComparison.Ordinal))
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add("CrossValidationLeadDefaultSuppressed: 原文未提及肾盂肾炎，禁止输出[35324]交叉验证入口产生的单码N12。");
            }

            // 6d. 父路径疾病类型语义约束：病原体匹配子节点不代表父路径疾病类型成立（如未明确肠炎/小肠炎/腹泻等，禁止进入小肠炎/肠炎/胃肠炎主导词分支）
            if (path.Nodes[0].SourceId is 42714 or 40549 or 4993 && !hasEntericDiseaseContext)
            {
                status = PathSemanticStatus.Invalid;
                msgs.Add($"ParentDiseaseTypeMismatch: 病原体或修饰词虽可能命中子节点，但父路径疾病类型[{path.Nodes[0].SourceId}:{path.Nodes[0].CleanNameZh}]未在诊断中体现，禁止跨疾病类型落码。");
            }

            // 6e. 原表错缩进生殖器官结核剑星码护栏（如 22727 瘘 → 22806 结核性 A18.1† N51.1*，原表缺失「附睾」父节点）
            if (string.Equals(path.PrimarySubcategoryCode, "A18.1", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(path.SecondaryCode, "N51.1", StringComparison.OrdinalIgnoreCase) &&
                snapshot.NodesBySourceId.TryGetValue(tailNode.SourceId, out var tailMeta) &&
                tailMeta.Level == 1 &&
                tailMeta.CleanNameZh is "结核性" or "结核")
            {
                string[] maleGenitalKeywords =
                [
                    "附睾", "睾丸", "阴囊", "精索", "精囊", "前列腺", "输精管", "生殖", "泌尿", "阴茎"
                ];
                var parentHasGenitalSite = maleGenitalKeywords.Any(k => path.Nodes[0].CleanNameZh.Contains(k, StringComparison.Ordinal));
                var diagHasGenitalSite = maleGenitalKeywords.Any(k => parseResult.NormalizedText.Contains(k, StringComparison.Ordinal));
                if (!parentHasGenitalSite && !diagHasGenitalSite)
                {
                    status = PathSemanticStatus.Invalid;
                    msgs.Add($"OrphanedOrganSpecificDaggerStar: 节点[{tailNode.SourceId}:{tailNode.CleanNameZh}]携带男性生殖器官(附睾/睾丸)特异星号码[A18.1† N51.1*]但父链缺失对应器官节点且诊断未提及生殖器官，屏蔽错挂落码。");
                }
            }

            // 7. 检查同一分支（不含跨转引链展开的新子树、也不含 Suspected 错挂长链）是否已被更深层有效/有条件子节点覆盖
            // 例外：若当前节点为 .9 编码且深层后代全部为有条件 NEC 占位分支（如 42757 A04.9 与 42758 A04.8），两者并存供 .9 具体性复核
            var myKey = string.Join(">", path.Nodes.Select(n => n.SourceId)) + ">";
            var deeperChildren = status != PathSemanticStatus.Valid
                ? new List<IndexMatchPath>()
                : paths.Where(other =>
                    other.PathId != path.PathId &&
                    other.RedirectChain.Count == path.RedirectChain.Count &&
                    string.Join(">", other.Nodes.Select(n => n.SourceId)).StartsWith(myKey, StringComparison.Ordinal) &&
                    other.InitialSemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                    !HasTaxonConflictInNodes(other, diagTaxons, snapshot)).ToList();

            var allDeeperAreConditionalNec = deeperChildren.Count > 0 &&
                deeperChildren.All(o => o.InitialSemanticStatus == PathSemanticStatus.Conditional &&
                                        snapshot.NodesBySourceId.TryGetValue(o.Nodes[^1].SourceId, out var dn) &&
                                        dn.HasNec);
            var unlistedPathogenNecChildren = allDeeperAreConditionalNec
                ? deeperChildren.Where(o => o.ConditionWarnings.Any(w =>
                    w.StartsWith("UnlistedPathogenSpecifiedNec:", StringComparison.Ordinal))).ToList()
                : new List<IndexMatchPath>();

            var shouldDemoteUpperForUnlistedPathogen =
                status == PathSemanticStatus.Valid &&
                unlistedPathogenNecChildren.Count > 0 &&
                PathogenSpecificityHelper.IsGenericUnspecifiedUpperCode(path.PrimarySubcategoryCode);

            var preserveDot9WithNecPlaceholder =
                PathogenSpecificityHelper.IsGenericUnspecifiedUpperCode(path.PrimarySubcategoryCode)
                && allDeeperAreConditionalNec
                && !shouldDemoteUpperForUnlistedPathogen
                // 例外：诊断明确给出肠道具体病原体时，A04 泛化大类码不得与通用占位分支并存抢占 Bucket 1
                // （如 吡邻单胞菌肠炎：42757 细菌 NEC A04.9 应让位，专属/特指候选才可上浮）
                && !hasExplicitEntericPathogen;

            if (shouldDemoteUpperForUnlistedPathogen)
            {
                overriddenBy = unlistedPathogenNecChildren
                    .OrderByDescending(o => o.Nodes.Count)
                    .First().PrimarySubcategoryCode;
                msgs.Add($"OverriddenByUnlistedPathogenNec: 诊断含明确具体病原体且已归类至更特指NEC分支[{overriddenBy}]，当前上位未特指父码降级参照。");
            }
            else if (deeperChildren.Count > 0 && !preserveDot9WithNecPlaceholder && status == PathSemanticStatus.Valid)
            {
                var isOnlyConfirmationExtended = deeperChildren.All(o =>
                {
                    if (o.Nodes.Count != path.Nodes.Count + 1) return false;
                    var tailId = o.Nodes[^1].SourceId;
                    if (snapshot.GetSemanticTags(tailId).Any(t => t.TagCategory == "TestConstraint"))
                        return true;
                    return snapshot.NodesBySourceId.TryGetValue(tailId, out var dNode)
                           && dNode.CleanNameZh == "伴有细菌学和组织学证实";
                });

                if (isOnlyConfirmationExtended)
                {
                    overriddenBy = deeperChildren[0].PrimarySubcategoryCode;
                    msgs.Add($"OverriddenByConfirmationBranch: 已被更特指的确认状态子路径[{overriddenBy}]覆盖，当前未证实父码降级为备选参照。");
                }
                else
                {
                    status = PathSemanticStatus.Invalid;
                    msgs.Add("SupersededByDeeperChild: 同一索引分支已有更具体子节点命中，当前粗略中间节点自动让位。");
                }
            }
            else if (status == PathSemanticStatus.Conditional &&
                     snapshot.NodesBySourceId.TryGetValue(tailNode.SourceId, out var tailRt) &&
                     PathogenSpecificityHelper.IsPathogenSpecifiedNecNode(tailRt))
            {
                // 同分支粗略中间「特指的 NEC」（如 9132 肺炎 → 9307 特指的 NEC J18.8）若已细化至具体生物大类 NEC 子节点（如 9310 细菌 J15.8 / 9308 病毒 J12.8），抑制中间占位父码
                var deeperSpecificNec = paths.Where(other =>
                    other.PathId != path.PathId &&
                    other.RedirectChain.Count == path.RedirectChain.Count &&
                    string.Join(">", other.Nodes.Select(n => n.SourceId)).StartsWith(myKey, StringComparison.Ordinal) &&
                    other.InitialSemanticStatus == PathSemanticStatus.Conditional &&
                    !HasTaxonConflictInNodes(other, diagTaxons, snapshot)).ToList();
                if (deeperSpecificNec.Count > 0)
                {
                    status = PathSemanticStatus.Invalid;
                    msgs.Add($"SupersededByMoreSpecificNecChild: 同分支已细化至更具体病原体大类NEC分支[{deeperSpecificNec[0].PrimarySubcategoryCode}]，当前粗略中间占位父码自动让位。");
                }
            }

            // 8. 专门路径 vs 泛化术后眼部并发症路径（H59.8 优于 H59.9）
            if (hasEyeSpecializedScar && path.PrimarySubcategoryCode == "H59.9")
            {
                overriddenBy = "H59.8";
                msgs.Add("OverriddenByMoreSpecificPath: 存在专门瘢痕术后路径H59.8，泛化并发症路径H59.9降级参照。");
            }

            var coreEntitiesMatched = CountMatchedCoreEntities(path, parseResult);
            var isTerminal = snapshot.NodesBySourceId.TryGetValue(tailNode.SourceId, out var tn) && tn.IsLeaf;
            results.Add(new PathSemanticValidation(path, status, msgs, overriddenBy, coreEntitiesMatched, isTerminal));
        }

        ApplyClaimedCausalIsolation(results, parseResult);
        ApplyRedirectSemanticDriftGuard(results, parseResult, snapshot);
        PromoteFullCoverageInvertedPathsOverBareRoots(results, parseResult);
        ApplySequelaeOverActiveDiseaseDominance(results, parseResult, snapshot);
        ApplyPostproceduralAndObstetricSystemDominance(results, parseResult);
        ApplyCrossLeadConfirmationSync(results, snapshot);
        ApplyOrganOverSystemSiteDominance(results, parseResult);
        // 尾节点要求「，多处」而诊断未提及任何多处/多发/双侧语境时，必须在特异性压制前降级为 Conditional，
        // 防止未证实的 .7 多处分支提前把同父的 .8 特指 NEC 候选抑制成 Invalid（如 S44.8/S45.8/S46.8/S70.8）。
        var origTextForMulti = parseResult.NormalizedText;
        var hasMultiSiteCue = origTextForMulti.Contains("多处", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多发", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多个", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多部位", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多神经", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多血管", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多肌", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多脏器", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多组织", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多韧带", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多指", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("多趾", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("累及多", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("数处", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("两处", StringComparison.Ordinal) ||
                              origTextForMulti.Contains("双侧", StringComparison.Ordinal);
        if (!hasMultiSiteCue)
        {
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.SemanticStatus == PathSemanticStatus.Valid &&
                    r.Path.Nodes.Count >= 2 &&
                    (r.Path.Nodes[^1].CleanNameZh.EndsWith("，多处", StringComparison.Ordinal) ||
                     r.Path.Nodes[^1].CleanNameZh.EndsWith(",多处", StringComparison.Ordinal)))
                {
                    results[i] = r with
                    {
                        SemanticStatus = PathSemanticStatus.Conditional,
                        Messages = [.. r.Messages, "UnconfirmedMultipleSite: 索引节点要求「多处」而诊断未提及，降级待核验。"]
                    };
                }
            }
        }
        ApplySpecificityDominanceSuppression(results, parseResult, snapshot, hasExplicitEntericPathogen, hasEntericDiseaseContext, hasIntestinalSiteContext, hasOrganSpecificDisease);
        ApplyCompositeLeafAndEtiologyDominance(results, parseResult, snapshot);
        ApplyRedirectExtensionSuppression(results, snapshot);
        ApplySameRootQualifierOverAcuteDominance(results, parseResult, snapshot);
        ApplySameParentJointBranchDominance(results);
        ApplyStatusEpilepticusDominance(results, parseResult);
        // 家族史护栏：诊断明确含「家族史」（无「无/否认」）且存在 Z80-Z84 家族史路径时，所有非 Z 类活动性疾病路径让位给家族史编码。
        var diagForFh = parseResult.NormalizedText;
        if (diagForFh.Contains("家族史", StringComparison.Ordinal) &&
            !diagForFh.Contains("无家族史", StringComparison.Ordinal) &&
            !diagForFh.Contains("否认家族史", StringComparison.Ordinal))
        {
            var fhCand = results.FirstOrDefault(x =>
                x.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                string.IsNullOrEmpty(x.OverriddenBySubcategory) &&
                x.Path.PrimarySubcategoryCode.Length >= 3 &&
                x.Path.PrimarySubcategoryCode[0] == 'Z' &&
                x.Path.PrimarySubcategoryCode[1] == '8' &&
                x.Path.PrimarySubcategoryCode[2] is >= '0' and <= '4');
            if (fhCand is not null)
            {
                var fhCode = fhCand.Path.PrimarySubcategoryCode;
                for (var i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    if (r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                        string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                        !r.Path.PrimarySubcategoryCode.StartsWith("Z", StringComparison.OrdinalIgnoreCase))
                    {
                        results[i] = r with
                        {
                            OverriddenBySubcategory = fhCode,
                            Messages = [.. r.Messages, $"FamilyHistoryDominance: 诊断为家族史，非 Z 类疾病路径[{r.Path.PrimarySubcategoryCode}]让位给家族史编码[{fhCode}]。"]
                        };
                    }
                }
            }
        }
        // 单层纯形容词/修饰词泛根（如 [32146] 缺血，缺血性 I99，仅消费 1 个以「性」结尾的词元）
        // 若存在无否定/伪前缀冲突的多级（≥3 层）InvertedFallback 路径严格多覆盖器官/核心词元（如 H47.0 缺血性视神经病变），降级让位。
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus != PathSemanticStatus.Valid ||
                !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                r.Path.Nodes.Count != 1 ||
                r.Path.PathChannel != "PrimaryDirect" ||
                r.Path.ConsumedTokens.Count != 1 ||
                !r.Path.ConsumedTokens[0].EndsWith('性'))
                continue;
            var adjTok = r.Path.ConsumedTokens[0];
            var better = results.FirstOrDefault(o =>
                o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
                o.Path.PathChannel == "InvertedFallback" &&
                o.Path.Nodes.Count >= 3 &&
                !string.Equals(o.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase) &&
                !o.Path.PrimarySubcategoryCode.EndsWith(".-", StringComparison.Ordinal) &&
                !(o.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal) &&
                  !r.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal)) &&
                o.Path.ConsumedTokens.Contains(adjTok, StringComparer.OrdinalIgnoreCase) &&
                o.Path.ConsumedTokens.Count >= 2 &&
                !o.Messages.Any(m => m.StartsWith("IncompleteLead:", StringComparison.Ordinal) ||
                                     m.StartsWith("FalsePseudoPrefixConflict:", StringComparison.Ordinal) ||
                                     m.StartsWith("MisSplitAnatomicalTerm:", StringComparison.Ordinal)));
            if (better is not null)
            {
                results[i] = r with
                {
                    OverriddenBySubcategory = better.Path.PrimarySubcategoryCode,
                    Messages = [.. r.Messages, $"AdjectiveRootOverriddenByMultiStep: 单层形容词泛根[{adjTok} -> {r.Path.PrimarySubcategoryCode}]让位给多级完整路径[{better.Path.PrimarySubcategoryCode}]。"]
                };
            }
        }
        ApplyCrossLeadConfirmationSync(results, snapshot);
        ApplyCongenitalInfectiousConflictGuard(results, parseResult, snapshot);
        // 诊断含「创伤后/创伤性」且已存在非 T14.x 器官疾病路径时，单层泛化根 [6078] 创伤 (T14.9) 让位给器官疾病路径。
        if ((parseResult.NormalizedText.Contains("创伤后", StringComparison.Ordinal) ||
             parseResult.NormalizedText.Contains("创伤性", StringComparison.Ordinal)) &&
            results.Any(r => r.SemanticStatus == PathSemanticStatus.Valid &&
                             string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                             !r.Path.PrimarySubcategoryCode.StartsWith("T14", StringComparison.OrdinalIgnoreCase) &&
                             r.Path.Nodes.Any(n => n.SourceId != 6078) &&
                             (r.Path.Nodes.Count >= 2 || r.Path.ConsumedTokens.Any(t => t.Length >= 2 && t != "创伤"))))
        {
            var organCode = results.First(r => r.SemanticStatus == PathSemanticStatus.Valid &&
                                               string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                                               !r.Path.PrimarySubcategoryCode.StartsWith("T14", StringComparison.OrdinalIgnoreCase) &&
                                               r.Path.Nodes.Any(n => n.SourceId != 6078) &&
                                               (r.Path.Nodes.Count >= 2 || r.Path.ConsumedTokens.Any(t => t.Length >= 2 && t != "创伤")))
                .Path.PrimarySubcategoryCode;
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.SemanticStatus == PathSemanticStatus.Valid &&
                    string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                    r.Path.Nodes.Count == 1 &&
                    r.Path.Nodes[0].SourceId == 6078 &&
                    r.Path.PrimarySubcategoryCode == "T14.9")
                {
                    results[i] = r with
                    {
                        OverriddenBySubcategory = organCode,
                        Messages = [.. r.Messages, $"TraumaModifierOverridden: 诊断为创伤后/创伤性器官疾病，泛化根[创伤 T14.9]让位给[{organCode}]。"]
                    };
                }
            }
        }
        ApplySameTreeSeeConceptReviewNotes(results, parseResult, snapshot);
        // 同 3 位类目下，若已存在经“编码于...伴有第四位数”或特异病理/形态节点命中的 .0-.7 细目候选，
        // 则未特指 .9 路径不得压制该细目（如 N06.9 vs N06.1 局灶性和节段性肾小球损害）。
        var specificDigit3Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results)
        {
            if (r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                r.Path.PrimarySubcategoryCode.Length >= 5 &&
                r.Path.PrimarySubcategoryCode[3] == '.' &&
                r.Path.PrimarySubcategoryCode[4] is >= '0' and <= '7' &&
                r.Path.Nodes.Any(n =>
                {
                    var text = snapshot.NodesBySourceId.TryGetValue(n.SourceId, out var rn)
                        ? rn.OriginalNameZh
                        : n.CleanNameZh;
                    return text.Contains("编码于", StringComparison.Ordinal) &&
                           text.Contains("第四位数", StringComparison.Ordinal);
                }))
            {
                specificDigit3Map.TryAdd(r.Path.PrimarySubcategoryCode[..3], r.Path.PrimarySubcategoryCode);
            }
        }
        if (specificDigit3Map.Count > 0)
        {
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.SemanticStatus == PathSemanticStatus.Valid &&
                    string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                    r.Path.PrimarySubcategoryCode.Length >= 5 &&
                    r.Path.PrimarySubcategoryCode[3] == '.' &&
                    r.Path.PrimarySubcategoryCode[4] == '9' &&
                    specificDigit3Map.TryGetValue(r.Path.PrimarySubcategoryCode[..3], out var specCode))
                {
                    results[i] = r with
                    {
                        OverriddenBySubcategory = specCode,
                        Messages = [.. r.Messages, $"FourthDigitMorphologyPreferred: 同3位类目已命中第四位数规则特指细分[{specCode}]，未特指.9让位参照。"]
                    };
                }
                else if (r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                         !string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                         r.Path.PrimarySubcategoryCode.Length >= 5 &&
                         r.Path.PrimarySubcategoryCode[3] == '.' &&
                         r.Path.PrimarySubcategoryCode[4] is >= '0' and <= '7' &&
                         r.OverriddenBySubcategory.Length >= 5 &&
                         r.OverriddenBySubcategory[3] == '.' &&
                         r.OverriddenBySubcategory[4] == '9' &&
                         r.OverriddenBySubcategory[..3].Equals(r.Path.PrimarySubcategoryCode[..3], StringComparison.OrdinalIgnoreCase) &&
                         specificDigit3Map.TryGetValue(r.Path.PrimarySubcategoryCode[..3], out var ownSpec) &&
                         ownSpec.Equals(r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase))
                {
                    results[i] = r with
                    {
                        OverriddenBySubcategory = null,
                        Messages = [.. r.Messages, $"FourthDigitMorphologyPreferred: 恢复第四位数规则特指细分[{ownSpec}]主选资格。"]
                    };
                }
            }
        }
        // 跨链同步后复核孤立末项，防止倒排或同码路径再次将缺少主病的短语提升为有效。
        var original = parseResult.OriginalText.Trim().Replace('，', ',');
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            var nodes = r.Path.Nodes;
            if (r.SemanticStatus != PathSemanticStatus.Valid || nodes.Count == 0) continue;
            // 仅当主导词唯一出现于明确否定的句尾，且路径未表达该否定时，阻止其被当作阳性主病。
            var lead = nodes[0].CleanNameZh;
            if (lead.Length >= 2 && original.IndexOf(lead, StringComparison.Ordinal) == original.LastIndexOf(lead, StringComparison.Ordinal) &&
                (original.EndsWith(",非" + lead, StringComparison.Ordinal) ||
                 original.EndsWith(",无" + lead + "诊断", StringComparison.Ordinal) ||
                 original.EndsWith("未" + lead, StringComparison.Ordinal)) &&
                !nodes.Skip(1).Any(n => n.CleanNameZh.Contains("不伴", StringComparison.Ordinal) ||
                    n.CleanNameZh.Contains("未" + lead, StringComparison.Ordinal) || n.CleanNameZh.Contains("无" + lead, StringComparison.Ordinal)))
            {
                results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid,
                    Messages = [.. r.Messages, "NegatedLead: 主导词仅出现在否定分句中。"] };
                continue;
            }
            // 同理：句尾明确否定某一特征词（如“,未破裂”），且该特征词在原文中唯一出现于否定尾缀时，
            // 禁止肯定该特征的子级分支（如“脑 -> 破裂 NEC”）作为有效路径。
            var negatedChild = nodes.Skip(1).Select(n => n.CleanNameZh.Replace(" NEC", "", StringComparison.Ordinal)
                    .Replace(" NOS", "", StringComparison.Ordinal).Trim())
                .FirstOrDefault(term =>
                    term.Length >= 2 &&
                    !term.Contains("未", StringComparison.Ordinal) &&
                    !term.Contains("无", StringComparison.Ordinal) &&
                    !term.Contains("不伴", StringComparison.Ordinal) &&
                    !term.Contains("非", StringComparison.Ordinal) &&
                    original.IndexOf(term, StringComparison.Ordinal) == original.LastIndexOf(term, StringComparison.Ordinal) &&
                    (original.EndsWith(",未" + term, StringComparison.Ordinal) ||
                     original.EndsWith(",非" + term, StringComparison.Ordinal) ||
                     original.EndsWith(",无" + term, StringComparison.Ordinal)));
            if (negatedChild != null)
            {
                results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid,
                    Messages = [.. r.Messages, $"NegatedNode: 子节点[{negatedChild}]仅出现在句尾否定限定中。"] };
                continue;
            }
            if (nodes.Count == 1)
            {
                // 诊断含显式新生儿语境（NeonatalContext）但仅停留在非新生儿单层 G40.9 裸根时，禁止替代新生儿特定分型/P90 惊厥。
                if (string.Equals(r.Path.PrimarySubcategoryCode, "G40.9", StringComparison.OrdinalIgnoreCase) &&
                    parseResult.Entities.Any(e => e.Dimension == "NeonatalContext" && e.Status == ClinicalAssertionStatus.PresentPositive) &&
                    !nodes[0].CleanNameZh.Contains("新生儿", StringComparison.Ordinal))
                {
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid,
                        Messages = [.. r.Messages, "NeonatalBareRootConflict: 诊断含新生儿语境，禁止以非新生儿单层裸根[G40.9]替代。"] };
                    continue;
                }
                // 防止解剖复合名词被右端同形病名误拆（如「视神经乳头炎」不得命中乳腺[33416]乳头炎 N61）。
                if (nodes[0].CleanNameZh == "乳头炎" &&
                    string.Equals(r.Path.PrimarySubcategoryCode, "N61", StringComparison.OrdinalIgnoreCase) &&
                    (original.Contains("视神经乳头", StringComparison.Ordinal) || original.Contains("视乳头", StringComparison.Ordinal)))
                {
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid,
                        Messages = [.. r.Messages, "MisSplitAnatomicalTerm: 诊断为眼部视神经乳头病变，禁止误匹配乳腺乳头炎[N61]。"] };
                    continue;
                }
                // 单层倒装标题仅命中部位或共用词尾时，不能据此确认整条疾病。
                var segments = IndexTermSplitter.SplitCommaSegments(lead);
                // 首段为「假/伪…」而诊断全文不含「假/伪」时，不得借次要部位段误捞（如 [17913] 假视神经炎，视(神经)(盘)，先天性）。
                if (!IndexTermSplitter.IsSynonymCommaNode(lead) &&
                    segments.Length >= 2 &&
                    (segments[0].StartsWith('假') || segments[0].StartsWith('伪')) &&
                    !original.Contains('假') && !original.Contains('伪'))
                {
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid,
                        Messages = [.. r.Messages, "FalsePseudoPrefixConflict: 索引首段要求「假/伪」限定而诊断未提及。"] };
                    continue;
                }
                var hasPrimaryAndBracketEvidence =
                    segments.Length >= 2 &&
                    original.Contains(segments[0], StringComparison.Ordinal) &&
                    snapshot.NodesBySourceId.TryGetValue(nodes[0].SourceId, out var leadNode) &&
                    ((!leadNode.NonEssentialModifiers.IsDefaultOrEmpty &&
                      leadNode.NonEssentialModifiers.Any(m => m.Length >= 2 && original.Contains(m, StringComparison.Ordinal))) ||
                     (!leadNode.BracketSynonyms.IsDefaultOrEmpty &&
                      leadNode.BracketSynonyms.Any(s =>
                          (s.Length >= 2 && original.Contains(s, StringComparison.Ordinal)) ||
                          (s.Length >= 4 && original.Contains(s[..3], StringComparison.Ordinal)))));
                static bool SegmentMatchesOriginal(string seg, string orig)
                {
                    var trimmed = seg.TrimEnd('的');
                    if (orig.Contains(trimmed, StringComparison.Ordinal))
                        return true;
                    // 「上皮 ↔ 黏膜/粘膜」表层组织等价，且支持「X上皮和Y」中任一长度≥2的具体组织子段命中
                    if (trimmed.Contains("上皮", StringComparison.Ordinal))
                    {
                        foreach (var part in trimmed.Split(['和', '及', '、'], StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (part.Length >= 2 && part.Contains("上皮", StringComparison.Ordinal))
                            {
                                var m1 = part.Replace("上皮", "黏膜", StringComparison.Ordinal);
                                var m2 = part.Replace("上皮", "粘膜", StringComparison.Ordinal);
                                if ((orig.Contains(m1, StringComparison.Ordinal) && !orig.Contains("非" + m1, StringComparison.Ordinal) && !orig.Contains("无" + m1, StringComparison.Ordinal)) ||
                                    (orig.Contains(m2, StringComparison.Ordinal) && !orig.Contains("非" + m2, StringComparison.Ordinal) && !orig.Contains("无" + m2, StringComparison.Ordinal)))
                                {
                                    return true;
                                }
                            }
                        }
                    }
                    return false;
                }
                if (r.Path.PathChannel == "PrimaryDirect" &&
                    (lead.Contains('、') && lead.Contains('或') && !original.Contains(segments[0], StringComparison.Ordinal) ||
                     !IndexTermSplitter.IsSynonymCommaNode(lead) && segments.Length >= 2 &&
                     !original.Equals(segments[0], StringComparison.Ordinal) &&
                     !hasPrimaryAndBracketEvidence &&
                     !segments.All(t => SegmentMatchesOriginal(t, original)) &&
                     segments.Any(t => original.Contains(t, StringComparison.Ordinal)) &&
                     segments.Any(t => !SegmentMatchesOriginal(t, original))))
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Conditional,
                        Messages = [.. r.Messages, "IncompleteLead: 倒装主导词缺少完整限定。"] };
                continue;
            }
            if (nodes[^1].CleanNameZh.Replace('，', ',') != original) continue;
            // 否定分句和“见于”之后的背景疾病不能证明前面的疾病。
            var subject = original.Split([",无", ",见于"], StringSplitOptions.None)[0];
            var root = nodes[0].CleanNameZh;
            if (original.EndsWith("引起的", StringComparison.Ordinal) ||
                original.EndsWith('性') && !original.Contains(',') && IndexTermSplitter.SplitCommaSegments(root).Any(t => original.EndsWith(t + "性", StringComparison.Ordinal)) ||
                subject != original && nodes.SkipLast(1).Any(n => !IndexTermSplitter.SplitCommaSegments(n.CleanNameZh)
                    .Any(t => subject.Contains(t, StringComparison.Ordinal))) ||
                r.Path.PathChannel == "InvertedFallback" && !IndexTermSplitter.IsSynonymCommaNode(root) &&
                    !IndexTermSplitter.SplitCommaSegments(root).All(t => subject.Contains(t, StringComparison.Ordinal)))
                results[i] = r with { SemanticStatus = PathSemanticStatus.Conditional,
                    Messages = [.. r.Messages, "MissingParentEvidence: 末项缺少独立的主病或上级限定证据。"] };
        }
        // 若存在无否定/冲突、叶节点与整句原文一字不差相等的 InvertedFallback 精确叶节点
        // （如“甲虫皮炎”“对应激事件的过分担心和偏见”“刻板性运动障碍”），
        // 且其祖先链未引入原文未提及的强病因/时相/前提限定（如“后遗症”“结核”“梅毒”“脊髓痨”“免疫缺陷”“缺乏”“肾小球”），
        // 仅命中原文真子串的 PrimaryDirect 单层短泛根不能以 Bucket 1 压制它；
        // 双方均保留 ConditionalCandidate 人工复核提示，让完整诊断节点在同档内竞争胜出。
        static bool AncestorsHaveUnmentionedPremise(IndexMatchPath path, string text)
        {
            string[] strongPremises =
                ["后遗症", "晚期效应", "结核", "梅毒", "脊髓痨", "免疫缺陷", "缺乏", "肾小球", "先天性", "新生儿", "妊娠", "产后"];
            foreach (var anc in path.Nodes.SkipLast(1))
            {
                var name = anc.CleanNameZh;
                foreach (var p in strongPremises)
                {
                    if (name.Contains(p, StringComparison.Ordinal) && !text.Contains(p, StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }
        var exactLeafMatch = results.FirstOrDefault(r =>
            r.Path.PathChannel == "InvertedFallback" &&
            r.Path.Nodes.Count >= 2 &&
            r.SemanticStatus == PathSemanticStatus.Conditional &&
            r.Path.Nodes[^1].CleanNameZh.Replace('，', ',') == original &&
            !r.Messages.Any(m => !m.StartsWith("InvertedFallbackRecall:", StringComparison.Ordinal)) &&
            !AncestorsHaveUnmentionedPremise(r.Path, original));
        if (exactLeafMatch != null)
        {
            var exactCode = exactLeafMatch.Path.PrimarySubcategoryCode;
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.SemanticStatus != PathSemanticStatus.Valid ||
                    r.Path.PathChannel != "PrimaryDirect" ||
                    r.Path.Nodes.Count != 1 ||
                    r.Path.PrimarySubcategoryCode == exactCode)
                    continue;
                var leadTerm = r.Path.Nodes[0].CleanNameZh;
                if (leadTerm.Length > 0 && leadTerm.Length < original.Length &&
                    IndexTermSplitter.SplitCommaSegments(leadTerm)
                        .Any(seg => seg.Length >= 2 && original.Contains(seg, StringComparison.Ordinal)))
                {
                    results[i] = r with
                    {
                        SemanticStatus = PathSemanticStatus.Conditional,
                        OverriddenBySubcategory = exactCode,
                        Messages = [.. r.Messages, $"OverriddenByExactLeaf: 已有整句同名叶节点[{exactCode}]命中，单层短泛根降级同档复核。"]
                    };
                }
            }
        }
        ApplyExplicitRelationEvidence(results, parseResult, snapshot);
        AnnotateCrossComponentNegativeCheck(results, parseResult);
        return results;
    }

    // 仅在整句命中且真实目标路径通过语义校验时，处理与父项默认解释冲突的候选。
    private static void ApplyExplicitRelationEvidence(List<PathSemanticValidation> results,
        DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        if (!snapshot.OverlappingTerms.TryGetValue(parse.OriginalText.Trim(), out var form) || form.Surfaces == null) return;
        var full = results.FirstOrDefault(r => r.Path.Nodes.LastOrDefault()?.SourceId == form.TargetId &&
            r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional);
        if (full == null || full.Path.Nodes.Count < 2) return;
        var leaf = full.Path.Nodes[^1];
        var parent = full.Path.Nodes[^2];
        var meaning = leaf.CleanNameZh.StartsWith("意指", StringComparison.Ordinal);
        var confirmed = leaf.CleanNameZh.EndsWith("已证实", StringComparison.Ordinal) &&
            parent.OriginalDisplayNameZh?.Contains("未证实", StringComparison.Ordinal) == true;
        if (!meaning && !confirmed) return;
        if (full.SemanticStatus != PathSemanticStatus.Valid && form.RequiredExclusion == null) return;
        for (var i = 0; i < results.Count; i++)
        {
            var other = results[i];
            if (other.SemanticStatus != PathSemanticStatus.Valid) continue;
            if (other.Path.PrimarySubcategoryCode == full.Path.PrimarySubcategoryCode)
            {
                if (form.RequiredExclusion != null)
                    results[i] = other with { SemanticStatus = PathSemanticStatus.Conditional,
                        Messages = [.. other.Messages, $"需核实是否不伴有{form.RequiredExclusion}。"] };
                continue;
            }
            // 相同默认码可能来自另一个主导词。仅在本句关系已明确时统一降为参照。
            var isParent = snapshot.NodesBySourceId[parent.SourceId].Codes.Any(c =>
                c.PrimaryCode == other.Path.PrimarySubcategoryCode && c.SecondaryCode == other.Path.SecondaryCode);
            var fragment = meaning && other.Path.Nodes.Count == 1 &&
                leaf.CleanNameZh.Contains(other.Path.Nodes[0].CleanNameZh, StringComparison.Ordinal);
            if (isParent || fragment)
                results[i] = other with { OverriddenBySubcategory = full.Path.PrimarySubcategoryCode,
                    Messages = [.. other.Messages, "明确关系已细化默认分支，父项或局部词仅作参照。"] };
        }
    }

    private static bool HasTaxonConflictInNodes(
        IndexMatchPath path,
        HashSet<string> diagTaxons,
        IcdKnowledgeSnapshot snapshot)
    {
        if (diagTaxons.Count == 0) return false;
        foreach (var step in path.Nodes)
        {
            var nodeTaxons = snapshot.GetSemanticTags(step.SourceId)
                .Where(t => t.TagCategory == "TaxonClass")
                .Select(t => t.TagValue);
            if (nodeTaxons.Any(nt => !diagTaxons.Contains(nt)))
                return true;
        }
        return false;
    }

    private static void AnnotateCrossComponentNegativeCheck(List<PathSemanticValidation> results, DiagnosisParseResult parseResult)
    {
        if (!parseResult.Relations.Any(r => r.RelationType == "COMPLICATED_BY"))
            return;

        var hasDirectCombo = results.Any(r =>
            r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
            r.Path.PathChannel == "CrossComponentCombination");
        if (hasDirectCombo)
            return;

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional))
                continue;
            if (!string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;
            if (r.Messages.Any(m => m.StartsWith("RedirectSemanticDrift:", StringComparison.Ordinal)))
                continue;

            var msgs = new List<string>(r.Messages)
            {
                "CrossComponentNegativeCheck: 主疾病与并发症索引子树双向检索未命中直接组合节点，保留独立候选路径待编码规则核验。"
            };
            results[i] = r with { Messages = msgs };
        }
    }

    /// <summary>
    /// 「后遗症（Sequelae）」无码引导根优先与陈旧病变双层分流：
    /// 1) 显式提及「后遗症 / 晚期效应」且 14975 树已命中有效具体落码子节点时，压制同诊断活动期原发病路径至 Bucket 4；
    /// 2) 仅含「陈旧性」时：原病树自带「陈旧」修饰节点绝对优先并抑制桥接；仅当原病树无陈旧节点且 14975 命中明确疾病后遗症子节点时才桥接并压制活动期原发病。
    /// </summary>
    private static void ApplySequelaeOverActiveDiseaseDominance(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot)
    {
        if (results.Count == 0)
            return;

        static bool IsSequelaePath(IndexMatchPath p) =>
            p.Nodes.Count >= 2 &&
            (p.Nodes[0].SourceId is 14975 or 40097 ||
             p.RedirectChain.Any(r => r.ToSourceId == 14975));

        static bool IsOldNode(PathNodeStep step, IcdKnowledgeSnapshot snap)
        {
            if (step.CleanNameZh.Contains("陈旧", StringComparison.Ordinal))
                return true;
            if (snap.NodesBySourceId.TryGetValue(step.SourceId, out var rt))
            {
                if (rt.OriginalNameZh.Contains("陈旧", StringComparison.Ordinal))
                    return true;
                if (!rt.NonEssentialModifiers.IsDefaultOrEmpty &&
                    rt.NonEssentialModifiers.Any(m => m.Contains("陈旧", StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        static bool IsQualifiedOldLesionBridgeCode(IndexMatchPath p)
        {
            var code = p.PrimarySubcategoryCode;
            if (string.IsNullOrWhiteSpace(code))
                return false;
            if (code.StartsWith("B90.", StringComparison.OrdinalIgnoreCase) ||
                code is "B91" or "B92" or "B94.0" or "B94.1" or "B94.2" or "G09" ||
                code.StartsWith("I69.", StringComparison.OrdinalIgnoreCase) ||
                code.StartsWith("E64.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            // 具体部位骨折后遗症（排除泛化默认 T94.1）
            if ((code.StartsWith("T90.", StringComparison.OrdinalIgnoreCase) ||
                 code.StartsWith("T91.", StringComparison.OrdinalIgnoreCase) ||
                 code.StartsWith("T92.", StringComparison.OrdinalIgnoreCase) ||
                 code.StartsWith("T93.", StringComparison.OrdinalIgnoreCase)) &&
                p.Nodes.Count >= 3)
            {
                return true;
            }
            return false;
        }

        var hasExplicitSequelae =
            parseResult.Entities.Any(e =>
                e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "CoreDisease" &&
                e.NormalizedValue is "后遗症" or "晚期效应") ||
            parseResult.NormalizedText.Contains("晚期效应", StringComparison.Ordinal);

        var hasOldLesionModifier = parseResult.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.CanonicalConceptId == "MOD_OLD_SEQUELAE");

        if (!hasExplicitSequelae && !hasOldLesionModifier)
            return;

        if (hasExplicitSequelae)
        {
            // 在 14975 后遗症树内部，若已有比「传染病(的) B94.9」更特指的具体疾病节点（如 15068 结核 B90.x），抑制泛化 14995 B94.9
            var hasSpecificSeqIn14975 = results.Any(r =>
                r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                IsSequelaePath(r.Path) &&
                r.Path.PrimarySubcategoryCode is not ("B94.9" or "B94.8") &&
                !r.Path.Nodes.Any(n => n.SourceId == 14995));

            if (hasSpecificSeqIn14975)
            {
                for (var i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    if (r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                        IsSequelaePath(r.Path) &&
                        r.Path.Nodes.Any(n => n.SourceId == 14995))
                    {
                        var msgs = new List<string>(r.Messages)
                        {
                            "SupersededBySpecificSequelaeNode: 同树已命中具体疾病后遗症路径，泛化传染病后遗症节点自动让位。"
                        };
                        results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                    }
                }
            }

            var bestSeq = results
                .Where(r => r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                            string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                            r.Path.PathChannel != "InvertedFallback" &&
                            IsSequelaePath(r.Path))
                .OrderByDescending(r => r.Path.PrimarySubcategoryCode is not ("B94.9" or "T94.1" or "T98.1"))
                .ThenByDescending(r => r.Path.Nodes.Count)
                .FirstOrDefault();

            if (bestSeq is null)
                return;

            var seqCode = bestSeq.Path.PrimarySubcategoryCode;
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                    !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                    IsSequelaePath(r.Path) ||
                    string.Equals(r.Path.PrimarySubcategoryCode, seqCode, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (r.Path.ConsumedTokens.Any(t => t is "后遗症" or "晚期效应"))
                    continue;

                var msgs = new List<string>(r.Messages)
                {
                    $"OverriddenBySequelaePath: 诊断明确为后遗症/晚期效应且已命中真实后遗症路径[{seqCode}]，活动期原发病路径[{r.Path.PrimarySubcategoryCode}]降级为辅助参照。"
                };
                results[i] = r with { OverriddenBySubcategory = seqCode, Messages = msgs };
            }
            return;
        }

        // 仅含「陈旧性」修饰时的双层分流
        var hasNativeOldNodePath = results.Any(r =>
            r.SemanticStatus == PathSemanticStatus.Valid &&
            string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
            !IsSequelaePath(r.Path) &&
            r.Path.Nodes.Any(step => IsOldNode(step, snapshot)));

        if (hasNativeOldNodePath)
        {
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (IsSequelaePath(r.Path) &&
                    r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional)
                {
                    var msgs = new List<string>(r.Messages)
                    {
                        "NativeOldLesionPreferred: 原病索引树已命中自带「陈旧性」修饰的专属节点，抑制后遗症桥接路径。"
                    };
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                }
            }
            return;
        }

        var qualifiedBridge = results
            .Where(r => r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                        string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                        IsSequelaePath(r.Path) &&
                        IsQualifiedOldLesionBridgeCode(r.Path))
            .OrderByDescending(r => r.Path.Nodes.Count)
            .FirstOrDefault();

        if (qualifiedBridge is null)
        {
            // 无明确对应的陈旧后遗症路径时，清理非专属桥接噪声（如 B94.9 / T94.1）
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (IsSequelaePath(r.Path) &&
                    r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional)
                {
                    var msgs = new List<string>(r.Messages)
                    {
                        "UnqualifiedOldLesionBridgeSuppressed: 原病无对应具体后遗症子节点，抑制泛化后遗症桥接。"
                    };
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                }
            }
            return;
        }

        var bridgeCode = qualifiedBridge.Path.PrimarySubcategoryCode;
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (IsSequelaePath(r.Path))
            {
                if (!IsQualifiedOldLesionBridgeCode(r.Path) &&
                    r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional)
                {
                    var msgs = new List<string>(r.Messages)
                    {
                        "UnqualifiedOldLesionBridgeSuppressed: 已命中明确后遗症子节点，抑制泛化后遗症桥接。"
                    };
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                }
                else if (r.Path.PathId == qualifiedBridge.Path.PathId)
                {
                    var msgs = new List<string>(r.Messages)
                    {
                        $"SequelaeFromOldLesion: 诊断为「陈旧性」且原病树无专属陈旧节点，已受控桥接至真实后遗症节点[{bridgeCode}]。"
                    };
                    results[i] = r with { Messages = msgs };
                }
                continue;
            }

            if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                string.Equals(r.Path.PrimarySubcategoryCode, bridgeCode, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var activeMsgs = new List<string>(r.Messages)
            {
                $"OverriddenBySequelaePath: 「陈旧性」病变已桥接至后遗症路径[{bridgeCode}]，活动期原发病路径[{r.Path.PrimarySubcategoryCode}]降级为辅助参照。"
            };
            results[i] = r with { OverriddenBySubcategory = bridgeCode, Messages = activeMsgs };
        }
    }

    private static void ApplyPostproceduralAndObstetricSystemDominance(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult)
    {
        if (results.Count <= 1)
            return;

        var norm = parseResult.NormalizedText;
        var hasCoordinate =
            parseResult.Relations.Any(rel => rel.RelationType is "COMPLICATED_BY" or "CLAIMED_CAUSED_BY") &&
            (norm.Contains("伴有", StringComparison.Ordinal) ||
             norm.Contains('、') ||
             norm.Contains('+') ||
             norm.Contains(','));
        if (hasCoordinate)
            return;

        // 1. 手术后/操作后专属器官章节（J95/K91/N99/I97/G97/H59/H95/M96/E89）支配泛化 T81.9 与非术后常规器官码
        var hasFollowingProcedure = parseResult.Relations.Any(r => r.RelationType == "FOLLOWING_PROCEDURE");
        if (hasFollowingProcedure)
        {
            var postopChapterBest = results
                .Where(r => r.SemanticStatus == PathSemanticStatus.Valid &&
                            string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                            r.Path.PathChannel != "InvertedFallback" &&
                            r.Path.Category3Prefix is "J95" or "K91" or "N99" or "I97" or "G97" or "H59" or "H95" or "M96" or "E89")
                .OrderByDescending(r => !r.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal))
                .ThenByDescending(r => r.Path.Nodes.Count)
                .FirstOrDefault();

            if (postopChapterBest is not null)
            {
                var domCode = postopChapterBest.Path.PrimarySubcategoryCode;
                for (var i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                        !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                        string.Equals(r.Path.PrimarySubcategoryCode, domCode, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isGenericT819 = r.Path.PrimarySubcategoryCode == "T81.9";
                    var isSuppressedNonPostopResp =
                        postopChapterBest.Path.Category3Prefix == "J95" &&
                        r.Path.PrimarySubcategoryCode is "J39.8" or "J38.6" or "J98.0" or "J98.9" &&
                        !r.Path.ConsumedTokens.Any(t => t is "手术后" or "操作后" or "术后") &&
                        !r.Path.Nodes.Any(n => n.CleanNameZh.Contains("手术后", StringComparison.Ordinal) ||
                                               n.CleanNameZh.Contains("操作后", StringComparison.Ordinal));

                    if (isGenericT819 || isSuppressedNonPostopResp)
                    {
                        var msgs = new List<string>(r.Messages)
                        {
                            $"OverriddenByPostproceduralChapter: 诊断具备术后/操作后背景且已命中专属操作后章节路径[{domCode}]，泛化兜底或未消费术后修饰的常规编码[{r.Path.PrimarySubcategoryCode}]降级为辅助参照。"
                        };
                        results[i] = r with { OverriddenBySubcategory = domCode, Messages = msgs };
                    }
                }
            }
        }

        // 2. 妊娠/分娩/产褥期合并系统疾病（O99.x / O23.x / O86.1-O86.3）支配泛化 O26.9 / O86.4 与常规非产科泛化码
        var hasObstetric = norm.Contains("妊娠", StringComparison.Ordinal) ||
                           norm.Contains("产褥", StringComparison.Ordinal) ||
                           norm.Contains("产后", StringComparison.Ordinal);
        if (hasObstetric)
        {
            var obSystemBest = results
                .Where(r => r.SemanticStatus == PathSemanticStatus.Valid &&
                            string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                            r.Path.PathChannel != "InvertedFallback" &&
                            (r.Path.Category3Prefix is "O99" or "O23" ||
                             r.Path.PrimarySubcategoryCode is "O86.1" or "O86.2" or "O86.3"))
                .OrderByDescending(r => !r.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal))
                .ThenByDescending(r => r.Path.Nodes.Count)
                .FirstOrDefault();

            if (obSystemBest is not null)
            {
                var domCode = obSystemBest.Path.PrimarySubcategoryCode;
                for (var i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                        !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                        string.Equals(r.Path.PrimarySubcategoryCode, domCode, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var isGenericObFallback = r.Path.PrimarySubcategoryCode is "O26.9" or "O90.9" or "O86.4" or "O99.8" &&
                                              r.Path.PrimarySubcategoryCode != domCode &&
                                              (r.Path.PrimarySubcategoryCode != "O99.8" || obSystemBest.Path.Category3Prefix == "O99");
                    var isUnqualifiedNonOb = r.Path.PrimarySubcategoryCode is "J98.9" or "K92.9" or "B99" &&
                                             !r.Path.ConsumedTokens.Any(t => t.Contains("妊娠", StringComparison.Ordinal) ||
                                                                             t.Contains("产褥", StringComparison.Ordinal) ||
                                                                             t.Contains("产后", StringComparison.Ordinal));

                    if (isGenericObFallback || isUnqualifiedNonOb)
                    {
                        var msgs = new List<string>(r.Messages)
                        {
                            $"OverriddenByObstetricSystemPath: 诊断为妊娠/产褥期合并系统疾病且已命中专属产科路径[{domCode}]，泛化产科兜底或未消费产科上下文的常规路径[{r.Path.PrimarySubcategoryCode}]降级为辅助参照。"
                        };
                        results[i] = r with { OverriddenBySubcategory = domCode, Messages = msgs };
                    }
                }
            }
        }
    }

    private static void ApplySpecificityDominanceSuppression(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        bool hasExplicitEntericPathogen,
        bool hasEntericDiseaseContext,
        bool hasIntestinalSiteContext,
        bool hasOrganSpecificDisease)
    {
        if (results.Count <= 1) return;

        // 存在声称因果隔离关系时，保护独立分支不被互抑
        var isClaimedCausal = parseResult.Relations.Any(r => r.RelationType == "CLAIMED_CAUSED_BY");
        var specificPathogens = PathogenSpecificityHelper.GetSpecificPathogens(parseResult);
        var hasSpecificPathogen = specificPathogens.Count > 0;
        var hasExplicitEntericBacteria = hasEntericDiseaseContext &&
            parseResult.Entities.Any(e =>
                (e.Dimension == "Pathogen" || e.Dimension == "PathogenSubtype") &&
                e.Source != "semantic-inference" &&
                e.TaxonClass == "Bacteria");

        var consumedNegatedTokens = results
            .Where(r => r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional)
            .SelectMany(r => r.Path.ConsumedTokens)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var trackedEntities = parseResult.Entities
            .Where(e => e.Source != "semantic-inference" &&
                        (e.Dimension is "CoreDisease" or "AnatomicalSite" or "Pathogen" or "PathogenModifier"
                            or "PathogenSubtype" or "ClinicalSubtype" or "Etiology" or "TemporalRelation" or "Procedure"
                            // 病名仍是有效证据，不能让仅覆盖年龄修饰词的路径因角色纠偏而升为完整匹配。
                            or "DiseaseMention"
                            or "DrugResistance" or "TreatmentHistory" or "NeonatalContext" ||
                         (e.Dimension == "SiteQualifier" && e.CanonicalConceptId is "MOD_OTHER_SITE" or "MOD_SPECIFIED_SITE_NEC") ||
                         (e.Dimension == "NegatedFeature" &&
                          (consumedNegatedTokens.Contains(e.SurfaceText) || consumedNegatedTokens.Contains(e.NormalizedValue)))))
            .ToList();

        HashSet<string> GetCoveredEntityIds(IndexMatchPath p)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in trackedEntities)
            {
                if (p.ConsumedTokens.Contains(e.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
                    p.ConsumedTokens.Contains(e.NormalizedValue, StringComparer.OrdinalIgnoreCase))
                {
                    ids.Add(e.EntityId);
                }
            }
            return ids;
        }

        HashSet<string> GetCoveredCoreDiseaseIds(IndexMatchPath p)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in trackedEntities.Where(x => x.Dimension == "CoreDisease"))
            {
                if (p.ConsumedTokens.Contains(e.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
                    p.ConsumedTokens.Contains(e.NormalizedValue, StringComparer.OrdinalIgnoreCase))
                {
                    ids.Add(e.EntityId);
                }
            }
            return ids;
        }

        var hasExplicitOtherSpecified = parseResult.Entities.Any(e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");

        // 「不定型/未特指」= 病原体未分型，与「其他特指」同等语义地位：
        // 诊断已明确标注菌种未分型时，「特指的 NEC」占位分支即为该诊断的对应落点，不应再按通用占位降级。
        var hasExplicitUnspecifiedType = parseResult.Entities.Any(e => e.CanonicalConceptId == "MOD_UNSPECIFIED_TYPE");
        var hasExplicitOtherSite = parseResult.Entities.Any(e =>
            e.CanonicalConceptId is "MOD_OTHER_SITE" or "MOD_SPECIFIED_SITE_NEC");

        bool ConsumedOtherSpecified(IndexMatchPath p)
            => hasExplicitOtherSpecified &&
               p.ConsumedTokens.Any(t => t is "其他特指" or "其他特指的" or "其他的");

        bool ConsumedUnspecifiedType(IndexMatchPath p)
            => hasExplicitUnspecifiedType &&
               p.ConsumedTokens.Any(t => t is "不定型" or "未特指" or "未分型");

        bool ConsumedOtherSite(IndexMatchPath p)
            => hasExplicitOtherSite &&
               p.ConsumedTokens.Any(t => t is "其他部位" or "其他部位的" or "其他特指部位" or "其他特指部位的" or "特指部位" or "特指部位的" or "特指部位 NEC" or "特指部位NEC" or "单个特指部位");

        bool IsGenericNecOrBroadFallback(IndexMatchPath p, IndexNodeRuntime? tail, HashSet<string> covered)
        {
            if (tail is null) return false;
            if (ConsumedOtherSpecified(p) || ConsumedUnspecifiedType(p) || ConsumedOtherSite(p)) return false;
            if (tail.CleanNameZh == "细菌") return true;
            if (tail.HasNec && (tail.CleanNameZh.Contains("细菌", StringComparison.Ordinal)
                                || tail.CleanNameZh.Contains("特指", StringComparison.Ordinal)
                                || tail.CleanNameZh.Contains("食物", StringComparison.Ordinal)
                                || tail.CleanNameZh.Contains("手术后", StringComparison.Ordinal)
                                || tail.CleanNameZh.Contains("操作后", StringComparison.Ordinal)
                                || tail.CleanNameZh.Contains("葡萄球菌", StringComparison.Ordinal)
                                || tail.CleanNameZh.Contains("大肠杆菌", StringComparison.Ordinal)))
            {
                return true;
            }
            if (tail.RedirectType == RedirectType.SeeAlso)
            {
                // 深层、非 NEC、非 .9 且已完整覆盖诊断全部追踪实体的 SeeAlso 节点（如 20800/20817 阿米巴肠溃疡 A06.1）
                // 属于明确落码，不应剥夺 Anchor 资格
                var isFullCoverageSpecific = tail.Level >= 1 &&
                                             !tail.HasNec &&
                                             !p.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal) &&
                                             trackedEntities.Count > 0 &&
                                             covered.Count >= trackedEntities.Count;
                if (!isFullCoverageSpecific)
                    return true;
            }
            if (p.Nodes.Count == 1 && tail.Level == 0) return true;
            return false;
        }

        bool IsNecPlaceholderTail(IndexMatchPath p, IndexNodeRuntime? tail)
        {
            if (ConsumedOtherSpecified(p) || ConsumedUnspecifiedType(p) || ConsumedOtherSite(p) || tail is null) return false;
            // 专病树下的分型节点（如 21675 痢疾→细菌性 A03.9）不是通用细菌 NEC 占位
            if (tail.CleanNameZh == "细菌性" && p.Category3Prefix != "A04") return false;
            // 带 NEC 的微生物大类或特指节点属于通用分类占位（如 10701 细菌 NEC / 42801 特指的 NEC / 25472 特指病原体的 NEC）
            if (PathogenSpecificityHelper.IsPathogenSpecifiedNecNode(tail) ||
                (tail.HasNec && (tail.CleanNameZh.Contains("特指", StringComparison.Ordinal) ||
                                 PathogenSpecificityHelper.ResolveGenericTaxonNodeClass(tail) is not null)))
                return true;
            // 当诊断已给出明确肠道具体病原体时，无 NEC 的泛称大类节点（如 42757 细菌 / 42799 细菌性 / 42730 病毒性 / 42807 原虫性）视为兜底占位；
            // 若诊断本身仅写泛称（如「细菌性腹泻」「病毒性肠炎」），直接匹配非占位
            return hasExplicitEntericPathogen &&
                   ((p.Category3Prefix == "A04" && tail.CleanNameZh is "细菌" or "细菌性") ||
                    (p.Category3Prefix == "A08" && tail.CleanNameZh is "病毒" or "病毒性") ||
                    (p.Category3Prefix == "A07" && tail.CleanNameZh is "原虫" or "原虫性"));
        }

        // 构建每条有效路径的评估档案
        var profiles = results.Select((r, idx) =>
        {
            snapshot.NodesBySourceId.TryGetValue(r.Path.Nodes[^1].SourceId, out var tail);
            var covered = GetCoveredEntityIds(r.Path);
            var coveredCoreDiseases = GetCoveredCoreDiseaseIds(r.Path);
            var isGeneric = IsGenericNecOrBroadFallback(r.Path, tail, covered);
            var isNecPlaceholder = IsNecPlaceholderTail(r.Path, tail);
            var isAnchor = r.SemanticStatus == PathSemanticStatus.Valid
                           && string.IsNullOrEmpty(r.OverriddenBySubcategory)
                           && !isGeneric
                           && !isNecPlaceholder
                           && (covered.Count >= 2 || (r.Path.Nodes.Count >= 1 && coveredCoreDiseases.Count >= 1 && tail is not null && tail.OriginalNameZh.Contains(parseResult.Entities.FirstOrDefault(x => x.Dimension == "CoreDisease")?.NormalizedValue ?? string.Empty, StringComparison.Ordinal) && tail.RawCode != "A09.0"));
            return new
            {
                Index = idx,
                Validation = r,
                Tail = tail,
                Covered = covered,
                CoveredCoreDiseases = coveredCoreDiseases,
                IsGeneric = isGeneric,
                IsGenericFallback = isGeneric,
                IsNecPlaceholder = isNecPlaceholder,
                IsAnchor = isAnchor
            };
        }).ToList();

        var anchors = profiles.Where(p => p.IsAnchor).ToList();
        var hasBacteria = parseResult.Entities.Any(e => e.TaxonClass == "Bacteria");
        var hasBacteriaBranch = results.Any(r => r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional
                                                && r.Path.Category3Prefix == "A04");
        var hasEntericVirusOrProtozoaBranch = results.Any(r =>
            r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
            r.Path.Category3Prefix is "A08" or "A07" &&
            r.Path.PrimarySubcategoryCode != "A08.5");
        var hasSpecificA04Branch = profiles.Any(p =>
            p.Validation.SemanticStatus == PathSemanticStatus.Valid &&
            string.IsNullOrEmpty(p.Validation.OverriddenBySubcategory) &&
            p.Validation.Path.Category3Prefix == "A04" &&
            !p.IsGeneric &&
            !p.IsNecPlaceholder);
        var hasSpecificInfectiousBranch = results.Any(o =>
            o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
            string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
            o.Path.PrimarySubcategoryCode != "B99" &&
            (o.Path.Nodes[0].SourceId == 20368 ||
             (o.Path.Category3Prefix is not ("A48" or "A49") &&
              (o.Path.Category3Prefix.StartsWith("A", StringComparison.Ordinal) ||
               o.Path.Category3Prefix.StartsWith("B", StringComparison.Ordinal) ||
               (hasOrganSpecificDisease && o.Path.Nodes.Count >= 2 && o.Path.Nodes[0].SourceId != 11051)))));
        var hasEntericCategoryBranch = results.Any(o =>
            o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
            string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
            o.Path.Category3Prefix is "A00" or "A01" or "A02" or "A03" or "A04" or "A05" or "A06" or "A07" or "A08");

        for (var i = 0; i < profiles.Count; i++)
        {
            var cur = profiles[i];
            var r = cur.Validation;
            if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional))
                continue;
            if (!string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;
            if (r.Messages.Any(m => m.StartsWith("RedirectSemanticDrift:", StringComparison.Ordinal)))
                continue;

            // 情形 1a：已命中具体传染病/肠道分支时，抑制纯泛化裸根 B99（11051 感染），防止污染 Bucket 1 / Bucket 4
            if (hasSpecificInfectiousBranch &&
                r.Path.PrimarySubcategoryCode == "B99" &&
                r.Path.Nodes.Count == 1)
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededBySpecificInfectiousBranch: 已命中更具体的传染病编码分支，抑制泛化裸根B99。"
                };
                results[cur.Index] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                continue;
            }

            // 情形 1b：已命中 A00..A08 具体肠道传染病分支时，抑制「感染 -> 细菌性 NEC -> 特指的 NEC」泛化占位 A48.8
            if (hasEntericCategoryBranch &&
                r.Path.PrimarySubcategoryCode == "A48.8" &&
                (cur.IsNecPlaceholder || IsGenericInfectionPlaceholderPath(r.Path, snapshot)))
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededByEntericCategory: 已命中具体肠道传染病分支(A00-A08)，抑制非肠道通用细菌占位A48.8。"
                };
                results[cur.Index] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                continue;
            }

            // 情形 1c：已明确肠道病原体并命中专属 A04 分支（如 A04.4 / A04.6 / A04.7 / A04.8 专属菌种）时，
            // 抑制通用细菌占位 A04.9（42757 细菌 NEC）与通用 A04.8 占位（42757→42758 特指的 NEC）
            if (hasExplicitEntericPathogen &&
                hasEntericDiseaseContext &&
                hasSpecificA04Branch &&
                !hasExplicitOtherSpecified &&
                r.Path.PrimarySubcategoryCode is "A04.9" or "A04.8" &&
                cur.IsNecPlaceholder)
            {
                var msgs = new List<string>(r.Messages)
                {
                    $"SupersededBySpecificEntericPathogen: 已命中明确肠道病原体专属A04分支，抑制通用细菌占位{r.Path.PrimarySubcategoryCode}。"
                };
                results[cur.Index] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                continue;
            }

            // 情形 2：已进入更特指的肠道生物大类分支（细菌 A04 / 病毒 A08.3-A08.4 / 原虫 A07）时，抑制宽泛的跨大类占位 A08.5
            if (((hasBacteria && hasBacteriaBranch) || hasEntericVirusOrProtozoaBranch) &&
                r.Path.PrimarySubcategoryCode == "A08.5" &&
                cur.IsNecPlaceholder)
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededByBacteriaCategory: 已进入更特指微生物大类肠道分支，抑制上位泛化占位A08.5。"
                };
                results[cur.Index] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                continue;
            }

            // 情形 2b：诊断明确给出肠道病原体时，泛化的胃肠道上位码（A09.0/A09.9 传染性病因的胃肠炎等）
            // 让位给明确的微生物肠道分支（A04 / A08 / A07），避免上位泛化码抢占 Bucket 1。
            if ((hasExplicitEntericPathogen || hasExplicitEntericBacteria) && hasEntericDiseaseContext &&
                r.Path.Category3Prefix == "A09" &&
                r.Path.PrimarySubcategoryCode is "A09.0" or "A09.9" &&
                results.Any(o => o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                                 o.Path.Category3Prefix is "A04" or "A08" or "A07" &&
                                 o.Path.PrimarySubcategoryCode != "A08.5"))
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededByEntericPathogen: 已明确肠道病原体并进入对应微生物肠道感染分支，泛化胃肠道上位码降级参照。"
                };
                results[cur.Index] = r with { OverriddenBySubcategory = "A04/A08", Messages = msgs };
                continue;
            }

            // 情形 2c：诊断明确给出肠道病原体且已进入 A04 细菌性肠道感染分支时，
            // 「感染」根节点 B99 只是泛化兜底码，应降级让位，避免抢占 Bucket 1。
            if (hasExplicitEntericPathogen && hasEntericDiseaseContext &&
                r.Path.PrimarySubcategoryCode == "B99" &&
                results.Any(o => o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                                 o.Path.Category3Prefix == "A04"))
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededByEntericPathogen: 已明确肠道病原体并进入A04细菌性肠道感染分支，泛化「感染」根码 B99 降级参照。"
                };
                results[cur.Index] = r with { OverriddenBySubcategory = "A04", Messages = msgs };
                continue;
            }

            // 情形 2d：诊断明确肠道部位时，非肠道的细菌性疾病泛化类目（A48 其他细菌性疾病、A49 其他细菌感染）
            // 不得与 A04 细菌性肠道感染分支并列抢占 Bucket 1，应降级让位。
            if (hasIntestinalSiteContext && hasEntericDiseaseContext &&
                r.Path.Category3Prefix is "A48" or "A49" &&
                results.Any(o => o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                                 o.Path.Category3Prefix == "A04"))
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededByEntericCategory: 已明确肠道感染，泛化的其他细菌性疾病类目（A48/A49）降级参照。"
                };
                results[cur.Index] = r with { OverriddenBySubcategory = "A04", Messages = msgs };
                continue;
            }

            // 情形 2e：诊断已给出器官特异性疾病（如「龟头炎」N48.1、「肺炎」J15.8、「脑膜炎」G00.8、「菌血症」A49.8）且存在该器官的特异编码候选时，
            // 11051「感染」主导词树下泛化的细菌感染占位码（A48.8/A49.8/A49.9 等）不得与器官特异码并列抢占 Bucket 1 或干扰 Rank 1。
            // 注意：保留 20368「菌血症」专属树与非 11051 树路径，且 A49.0（葡萄球菌性）等非泛化 NEC 节点不在此列。
            if (hasOrganSpecificDisease &&
                r.Path.Category3Prefix is "A48" or "A49" &&
                r.Path.Nodes[0].SourceId == 11051 &&
                IsGenericInfectionPlaceholderPath(r.Path, snapshot) &&
                results.Any(o => o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                                 string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
                                 o.Path.Nodes[0].SourceId != 11051 &&
                                 (o.Path.Nodes[0].SourceId == 20368 ||
                                  o.Path.Category3Prefix is not ("A48" or "A49" or "B99"))))
            {
                var msgs = new List<string>(r.Messages)
                {
                    "SupersededByOrganSpecificDisease: 已明确器官特异性疾病，泛化细菌感染占位码（A48/A49）降级参照。"
                };
                results[cur.Index] = r with { OverriddenBySubcategory = "ORGAN-SPECIFIC", Messages = msgs };
                continue;
            }

            // 情形 2f：同 3 位类目跨分支上位未特指码让位：
            // 当诊断含未专属命中的 Tier 1 具体病原体、且同 3 位类目已产出有效的 UnlistedPathogenSpecifiedNec 条件分支（如 P36.8 / J15.8 / A04.8）时，
            // 同类目其余分支产生的上位未特指父码（如 902→951 P36.9 或 9157→9173 J15.9）统一降级至 Bucket 4，防止多路径归并时把 .9 拉回 Bucket 1。
            if (hasSpecificPathogen &&
                r.SemanticStatus == PathSemanticStatus.Valid &&
                PathogenSpecificityHelper.IsGenericUnspecifiedUpperCode(r.Path.PrimarySubcategoryCode) &&
                !PathogenSpecificityHelper.HasSpecificPathogenMatchedInAncestors(r.Path.Nodes, specificPathogens, snapshot))
            {
                var necPeer = results.FirstOrDefault(o =>
                    o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                    string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
                    string.Equals(o.Path.Category3Prefix, r.Path.Category3Prefix, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(o.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase) &&
                    o.Messages.Any(m => m.StartsWith("UnlistedPathogenSpecifiedNec:", StringComparison.Ordinal)));
                if (necPeer is not null)
                {
                    var msgs = new List<string>(r.Messages)
                    {
                        $"OverriddenByUnlistedPathogenNec: 同3位类目[{r.Path.Category3Prefix}]已有明确具体病原体归类分支[{necPeer.Path.PrimarySubcategoryCode}]，当前上位未特指码降级参照。"
                    };
                    results[cur.Index] = r with { OverriddenBySubcategory = necPeer.Path.PrimarySubcategoryCode, Messages = msgs };
                    continue;
                }
            }

            if (isClaimedCausal)
                continue;

            // 残缺单节点裸根（如 18793 结核->A16.9）若存在非倒排兜底、无语义漂移且严格覆盖更多核心要素的多级有效/条件确认路径（如 结核->肺->仅被培养 A15.1），降级为备选参照
            if (r.Path.Nodes.Count == 1 &&
                cur.Tail?.Level == 0 &&
                !cur.IsAnchor &&
                !cur.Covered.SetEquals(trackedEntities.Select(e => e.EntityId)))
            {
                var multiStepDominator = profiles.FirstOrDefault(c =>
                {
                    var liveC = results[c.Index];
                    if (liveC.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                        !string.IsNullOrEmpty(liveC.OverriddenBySubcategory))
                        return false;
                    if (liveC.Path.Nodes.Count < 2 || liveC.Path.PathChannel == "InvertedFallback")
                        return false;
                    if (liveC.Messages.Any(m => m.StartsWith("RedirectSemanticDrift:", StringComparison.Ordinal)))
                        return false;
                    if (c.IsNecPlaceholder ||
                        c.IsGenericFallback ||
                        string.Equals(liveC.Path.PrimarySubcategoryCode, "B99", StringComparison.OrdinalIgnoreCase))
                        return false;
                    if (string.Equals(liveC.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase))
                        return false;
                    return cur.CoveredCoreDiseases.IsSubsetOf(c.CoveredCoreDiseases) &&
                           cur.Covered.IsSubsetOf(c.Covered) &&
                           cur.Covered.Count < c.Covered.Count;
                });

                if (multiStepDominator is not null)
                {
                    var domCode = results[multiStepDominator.Index].Path.PrimarySubcategoryCode;
                    var msgs = new List<string>(r.Messages)
                    {
                        $"OverriddenByMoreSpecificPath: 已有高覆盖多级路径[{domCode}]命中，当前残缺单节点裸根降级参照。"
                    };
                    results[cur.Index] = r with { OverriddenBySubcategory = domCode, Messages = msgs };
                    continue;
                }
            }

            if (anchors.Count == 0)
                continue;

            // 查找能严格支配当前路径的专属锚点（实时校验锚点当前仍处于 Valid 且未被覆盖，防止相互误杀）
            var curHasConfirmation = r.Path.Nodes.Any(n => IsConfirmationConstraintNode(n.SourceId, snapshot));
            var dominator = anchors.FirstOrDefault(a =>
            {
                var liveAnchor = results[a.Index];
                if (liveAnchor.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(liveAnchor.OverriddenBySubcategory))
                    return false;
                if (curHasConfirmation && !liveAnchor.Path.Nodes.Any(n => IsConfirmationConstraintNode(n.SourceId, snapshot)))
                    return false;
                if (string.Equals(a.Validation.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(a.Validation.Path.SecondaryCode ?? string.Empty, r.Path.SecondaryCode ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    return false;
                // 若当前路径覆盖了锚点未覆盖的 CoreDisease，不能轻易抑制（保护如 T81.4 + B00.9 双成分）
                if (!cur.CoveredCoreDiseases.IsSubsetOf(a.CoveredCoreDiseases))
                    return false;

                // 肠道感染专用：诊断已限定肠道部位时，A04（细菌性肠道感染）分支不得被
                // A48/A49 等「其他细菌性疾病」泛化类目支配。
                // 例：「细菌性肠道感染，其他特指的」应走 [42714 小肠炎 → 42799 细菌性 → 42801 特指的 NEC A04.8]，
                //     而非 [11051 感染 → 11658 细菌性 → 11663 A48.8]。
                if (hasIntestinalSiteContext && cur.Validation.Path.Category3Prefix == "A04" &&
                    a.Validation.Path.Category3Prefix is not ("A04" or "A00" or "A01" or "A02" or "A03" or "A05" or "A06" or "A07" or "A08"))
                    return false;

                // 如果锚点本身覆盖 >= 2 个实体且当前路径仅为泛化 NEC / 细菌占位 / 过渡节点 / 裸根默认码，或覆盖实体为真子集
                var isCoveredSubset = cur.Covered.IsSubsetOf(a.Covered);
                var isStrictSubset = isCoveredSubset && cur.Covered.Count < a.Covered.Count;

                // 只有非 .9 的更特指专属锚点才允许抑制 NEC 占位分支；.9 泛化路径不得消灭 .8 条件占位候选
                if (cur.IsNecPlaceholder && isCoveredSubset &&
                    !a.Validation.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal))
                    return true;

                if (isStrictSubset)
                    return true;

                // 裸根 A09.0 (如 21647 痢疾) 被专病入口 (如 49347 A03.9 细菌性痢疾) 覆盖
                if (r.Path.Nodes.Count == 1 && r.Path.PrimarySubcategoryCode == "A09.0" && a.Validation.Path.PrimarySubcategoryCode == "A03.9")
                    return true;

                // SeeAlso 过渡节点兜底码（如 11589 食物->A05.9, 2631 手术后->T81.9）被专属码覆盖；
                // 仅对残缺/兜底型 SeeAlso 节点生效，且禁止 .9 未特指泛化码反杀非 .9 具体编码（如 98 阿米巴病 A06.9 反杀 42720 小肠炎→阿米巴 A06.0）
                if (cur.Tail?.RedirectType == RedirectType.SeeAlso &&
                    cur.IsGenericFallback &&
                    isCoveredSubset &&
                    !(a.Validation.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal) &&
                      !r.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal)))
                    return true;

                // 感染主树全身未特指 NEC / .9 节点（如 11537 A02.9、11172 A49.8、11494 A49.0）被消费要素不少于它的具体表现编码覆盖
                if (isCoveredSubset &&
                    r.Path.ConsumedTokens.Count <= a.Validation.Path.ConsumedTokens.Count &&
                    (r.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal) || r.Path.PrimarySubcategoryCode == "A49.8") &&
                    !a.Validation.Path.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal) &&
                    r.Path.Nodes[0].CleanNameZh.StartsWith("感染", StringComparison.Ordinal))
                    return true;

                return false;
            });

            if (dominator is null)
                continue;

            var anchorCode = dominator.Validation.Path.PrimarySubcategoryCode;
            if (cur.IsNecPlaceholder)
            {
                var msgs = new List<string>(r.Messages)
                {
                    $"SupersededBySpecificPathogen: 已有更特指专属路径[{anchorCode}]覆盖全部核心要素，抑制泛化NEC兜底路径。"
                };
                results[cur.Index] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
            }
            else
            {
                var msgs = new List<string>(r.Messages)
                {
                    $"OverriddenByMoreSpecificPath: 已有高覆盖专属路径[{anchorCode}]命中，当前残缺/泛化路径降级参照。"
                };
                results[cur.Index] = r with { OverriddenBySubcategory = anchorCode, Messages = msgs };
            }
        }
    }

    /// <summary>
    /// 复合叶根成分等价抑制 + 明确病因与部位路径对未消费病因独立形态/症状路径的泛化支配：
    /// 1) 孤立单节点复合叶根（如 30334 气管狭窄 J39.8 / 49062 支气管狭窄 J98.0）在存在覆盖部位与前置病因/性质的高特指多级路径时降级参照；
    /// 2) 当诊断无并列连接词且存在「前置病因 + 受累部位」有效病因路径（如 结核→支气管 A16.4）时，
    ///    派生形态路径中未消费前置病因的独立器官形态分支（如 狭窄→支气管 J98.0）降级至 Bucket 4，禁止覆盖或自动组合。
    /// </summary>
    private static void ApplyCompositeLeafAndEtiologyDominance(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot)
    {
        if (results.Count <= 1)
            return;

        var compositeLeaves = parseResult.Entities
            .Where(e => e.Dimension == "CoreDisease" &&
                        string.Equals(e.Source, "index-snapshot-composite-leaf", StringComparison.Ordinal))
            .ToList();
        if (compositeLeaves.Count == 0)
            return;

        static bool ConsumesEntity(IndexMatchPath p, ParsedEntity e) =>
            p.ConsumedTokens.Contains(e.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
            p.ConsumedTokens.Contains(e.NormalizedValue, StringComparer.OrdinalIgnoreCase);

        static string StripBracketClauses(string text)
        {
            var sb = new System.Text.StringBuilder(text.Length);
            var depth = 0;
            foreach (var ch in text)
            {
                if (ch is '(' or '[' or '（' or '［')
                {
                    depth++;
                    continue;
                }
                if (ch is ')' or ']' or '）' or '］')
                {
                    if (depth > 0) depth--;
                    continue;
                }
                if (depth == 0)
                    sb.Append(ch);
            }
            return sb.ToString();
        }

        static bool SameCode(IndexMatchPath a, IndexMatchPath b) =>
            string.Equals(a.PrimarySubcategoryCode, b.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.SecondaryCode ?? string.Empty, b.SecondaryCode ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var mainClauseText = StripBracketClauses(parseResult.NormalizedText);
        var hasCoordinateOrComplication =
            parseResult.Relations.Any(rel => rel.RelationType is "COMPLICATED_BY" or "CLAIMED_CAUSED_BY") ||
            mainClauseText.Contains("伴有", StringComparison.Ordinal) ||
            mainClauseText.Contains('伴') ||
            mainClauseText.Contains("合并", StringComparison.Ordinal) ||
            mainClauseText.Contains("并发", StringComparison.Ordinal) ||
            mainClauseText.Contains("伴发", StringComparison.Ordinal) ||
            mainClauseText.Contains('、') ||
            mainClauseText.Contains('+') ||
            mainClauseText.Contains(',') ||
            mainClauseText.Contains(';');

        foreach (var comp in compositeLeaves)
        {
            var compEnd = comp.TextStart + comp.TextLength;
            var siteEntity = parseResult.Entities.FirstOrDefault(e =>
                e.Dimension == "AnatomicalSite" &&
                string.Equals(e.Source, "composite-root-decomp", StringComparison.Ordinal) &&
                e.TextStart >= comp.TextStart &&
                e.TextStart + e.TextLength <= compEnd);
            var headEntity = parseResult.Entities.FirstOrDefault(e =>
                e.Dimension == "CoreDisease" &&
                string.Equals(e.Source, "composite-root-decomp", StringComparison.Ordinal) &&
                e.TextStart >= comp.TextStart &&
                e.TextStart + e.TextLength <= compEnd);
            if (siteEntity is null || headEntity is null)
                continue;

            var excludedDominatorTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                comp.SurfaceText,
                comp.NormalizedValue,
                siteEntity.SurfaceText,
                siteEntity.NormalizedValue,
                headEntity.SurfaceText,
                headEntity.NormalizedValue
            };

            var headSynonyms = IndexMatchSynonymHelper.ExpandForIndexSearch(headEntity.NormalizedValue, snapshot)
                .Concat([headEntity.SurfaceText, headEntity.NormalizedValue])
                .Where(s => s.Length >= 2)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 规则 2A：孤立单节点复合叶根成分等价抑制 + 同码拆解去重
            for (var i = 0; i < results.Count; i++)
            {
                var r = results[i];
                if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                    !string.IsNullOrEmpty(r.OverriddenBySubcategory))
                    continue;
                if (r.Path.Nodes.Count != 1 || r.Path.PathChannel == "InvertedFallback" || !ConsumesEntity(r.Path, comp))
                    continue;

                var sameCodeExpanded = results.Any(other =>
                    other.Path.PathId != r.Path.PathId &&
                    other.SemanticStatus == PathSemanticStatus.Valid &&
                    string.IsNullOrEmpty(other.OverriddenBySubcategory) &&
                    other.Path.Nodes.Count >= 2 &&
                    other.Path.PathChannel != "InvertedFallback" &&
                    SameCode(other.Path, r.Path) &&
                    ConsumesEntity(other.Path, siteEntity) &&
                    (ConsumesEntity(other.Path, headEntity) ||
                     headSynonyms.Any(hs => other.Path.Nodes[0].CleanNameZh.Contains(hs, StringComparison.OrdinalIgnoreCase))));
                if (sameCodeExpanded)
                {
                    var msgs = new List<string>(r.Messages)
                    {
                        "DeduplicatedCompositeLeafSameCode: 复合叶根与拆解后的同编码多级路径重复，去重以避免人为膨胀支持路径数。"
                    };
                    results[i] = r with { SemanticStatus = PathSemanticStatus.Invalid, Messages = msgs };
                    continue;
                }

                var dom = results.FirstOrDefault(other =>
                    other.SemanticStatus == PathSemanticStatus.Valid &&
                    string.IsNullOrEmpty(other.OverriddenBySubcategory) &&
                    other.Path.Nodes.Count >= 2 &&
                    other.Path.PathChannel != "InvertedFallback" &&
                    !SameCode(other.Path, r.Path) &&
                    ConsumesEntity(other.Path, siteEntity) &&
                    other.Path.ConsumedTokens.Any(tok => !excludedDominatorTokens.Contains(tok)));

                if (dom is not null)
                {
                    var domCode = dom.Path.PrimarySubcategoryCode;
                    var msgs = new List<string>(r.Messages)
                    {
                        $"OverriddenByEtiologyOrQualifierPath: 已有覆盖明确病因或性质与受累部位的高特指路径[{domCode}]，孤立默认形态叶根[{r.Path.PrimarySubcategoryCode}]降级为辅助参照，禁止覆盖或自动组合。"
                    };
                    results[i] = r with { OverriddenBySubcategory = domCode, Messages = msgs };
                }
            }

            // 规则 2B：无并列连接词时，「前置特异性病因 / 强性质限定(先天性/遗传性) + 受累部位」路径支配「未消费病因/性质的派生局部形态路径」
            if (hasCoordinateOrComplication)
                continue;

            var segLeft = comp.TextStart;
            while (segLeft > 0 && !(char.IsWhiteSpace(parseResult.NormalizedText[segLeft - 1]) ||
                                    parseResult.NormalizedText[segLeft - 1] is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'))
            {
                segLeft--;
            }

            var etioEntities = parseResult.Entities
                .Where(e => e.EntityId != comp.EntityId &&
                            e.EntityId != headEntity.EntityId &&
                            e.Status == ClinicalAssertionStatus.PresentPositive &&
                            e.Source != "semantic-inference" &&
                            e.CanonicalConceptId != "DIS_INFECTION" &&
                            e.TextStart >= segLeft &&
                            e.TextStart < comp.TextStart &&
                            e.Dimension is "CoreDisease" or "Pathogen" or "PathogenSubtype" or "PathogenModifier")
                .ToList();

            var strongQualifiers = parseResult.Entities
                .Where(e => e.EntityId != comp.EntityId &&
                            e.EntityId != headEntity.EntityId &&
                            e.Status == ClinicalAssertionStatus.PresentPositive &&
                            e.Source != "semantic-inference" &&
                            e.TextStart >= segLeft &&
                            e.TextStart < comp.TextStart &&
                            e.NormalizedValue is "先天性" or "遗传性" or "家族性")
                .ToList();

            var dominatorEntities = etioEntities.Count > 0 ? etioEntities : strongQualifiers;
            var isStrongQualifierMode = etioEntities.Count == 0 && strongQualifiers.Count > 0;
            if (dominatorEntities.Count == 0)
                continue;

            var etioDom = results.FirstOrDefault(other =>
                other.SemanticStatus == PathSemanticStatus.Valid &&
                string.IsNullOrEmpty(other.OverriddenBySubcategory) &&
                other.Path.Nodes.Count >= 2 &&
                other.Path.PathChannel != "InvertedFallback" &&
                ConsumesEntity(other.Path, siteEntity) &&
                dominatorEntities.Any(et => ConsumesEntity(other.Path, et)));
            if (etioDom is null)
                continue;

            var etioTokenSet = dominatorEntities
                .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < results.Count; i++)
            {
                var sym = results[i];
                if (sym.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                    !string.IsNullOrEmpty(sym.OverriddenBySubcategory) ||
                    sym.Path.PathChannel == "InvertedFallback" ||
                    SameCode(sym.Path, etioDom.Path))
                    continue;

                if (!ConsumesEntity(sym.Path, siteEntity))
                    continue;

                var hitsHead = ConsumesEntity(sym.Path, headEntity) ||
                               headSynonyms.Any(hs => sym.Path.Nodes[0].CleanNameZh.Contains(hs, StringComparison.OrdinalIgnoreCase));
                if (!hitsHead)
                    continue;

                if (sym.Path.ConsumedTokens.Any(tok => etioTokenSet.Contains(tok)))
                    continue;

                var domCode = etioDom.Path.PrimarySubcategoryCode;
                var msg = isStrongQualifierMode
                    ? $"OverriddenByStrongQualifierSitePath: 诊断含强性质限定[{string.Join("/", strongQualifiers.Select(q => q.NormalizedValue).Distinct())}]且路径[{domCode}]已覆盖性质与受累部位[{siteEntity.NormalizedValue}]，未消费该强性质的独立局部形态路径[{sym.Path.PrimarySubcategoryCode}]降级至辅助参照，禁止滞留Bucket 1引发误复核。"
                    : $"OverriddenByEtiologySitePath: 诊断已明确病因且病因路径[{domCode}]覆盖病因与受累部位[{siteEntity.NormalizedValue}]，未消费病因的独立症状/形态路径[{sym.Path.PrimarySubcategoryCode}]降级为辅助参照，不得覆盖病因路径或自动组合。";
                var msgs = new List<string>(sym.Messages) { msg };
                results[i] = sym with { OverriddenBySubcategory = domCode, Messages = msgs };
            }
        }
    }

    /// <summary>
    /// 同树「具体器官路径支配所属上位系统路径」护栏：
    /// 当诊断同时包含系统名称与下属具体器官（如「泌尿系统肾结核」「女性生殖系统子宫结核」「男性生殖系统附睾结核」），
    /// 且同一主导词树已命中有效具体器官路径（如 A18.1† N29.1*）时，同树上位系统级路径（如 A18.1）降级至 Bucket 4 辅助参照，
    /// 严禁与具体器官剑星编码并列或重复追加。
    /// </summary>
    private static void ApplyOrganOverSystemSiteDominance(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult)
    {
        if (results.Count <= 1)
            return;

        static bool ConsumesEntity(IndexMatchPath p, ParsedEntity e) =>
            p.ConsumedTokens.Contains(e.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
            p.ConsumedTokens.Contains(e.NormalizedValue, StringComparer.OrdinalIgnoreCase);

        static bool SameCode(IndexMatchPath a, IndexMatchPath b) =>
            string.Equals(a.PrimarySubcategoryCode, b.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.SecondaryCode ?? string.Empty, b.SecondaryCode ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var siteEntities = parseResult.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                        e.Source != "semantic-inference" &&
                        e.Dimension is "AnatomicalSite" or "IndexModifier")
            .ToList();
        if (siteEntities.Count < 2)
            return;

        var systemEntities = siteEntities
            .Where(e => AnatomicalSiteHierarchy.IsKnownSystemSite(e.NormalizedValue) ||
                        AnatomicalSiteHierarchy.IsKnownSystemSite(e.SurfaceText))
            .ToList();
        var organEntities = siteEntities
            .Where(e => !AnatomicalSiteHierarchy.IsKnownSystemSite(e.NormalizedValue) &&
                        !AnatomicalSiteHierarchy.IsKnownSystemSite(e.SurfaceText))
            .ToList();
        if (systemEntities.Count == 0 || organEntities.Count == 0)
            return;

        for (var i = 0; i < results.Count; i++)
        {
            var sysPath = results[i];
            if (sysPath.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                !string.IsNullOrEmpty(sysPath.OverriddenBySubcategory) ||
                sysPath.Path.PathChannel == "InvertedFallback" ||
                sysPath.Path.Nodes.Count < 2)
            {
                continue;
            }

            var matchedSys = systemEntities.FirstOrDefault(se => ConsumesEntity(sysPath.Path, se));
            if (matchedSys is null)
                continue;

            if (organEntities.Any(oe => ConsumesEntity(sysPath.Path, oe)))
                continue;

            var sysRootId = sysPath.Path.Nodes[0].SourceId;
            var sysName = AnatomicalSiteHierarchy.IsKnownSystemSite(matchedSys.NormalizedValue)
                ? matchedSys.NormalizedValue
                : matchedSys.SurfaceText;

            PathSemanticValidation? organDom = null;
            ParsedEntity? domOrganEntity = null;
            foreach (var other in results)
            {
                if (other.SemanticStatus != PathSemanticStatus.Valid ||
                    !string.IsNullOrEmpty(other.OverriddenBySubcategory) ||
                    other.Path.PathChannel == "InvertedFallback" ||
                    other.Path.Nodes.Count < 2 ||
                    other.Path.Nodes[0].SourceId != sysRootId ||
                    SameCode(other.Path, sysPath.Path))
                {
                    continue;
                }

                var hitOrgan = organEntities.FirstOrDefault(oe =>
                    ConsumesEntity(other.Path, oe) &&
                    AnatomicalSiteHierarchy.IsOrganUnderSystem(oe.NormalizedValue, sysName));
                if (hitOrgan is not null)
                {
                    organDom = other;
                    domOrganEntity = hitOrgan;
                    break;
                }
            }

            if (organDom is null || domOrganEntity is null)
                continue;

            var organSubcat = organDom.Path.PrimarySubcategoryCode;
            var organDisplay = string.IsNullOrEmpty(organDom.Path.SecondaryCode)
                ? organSubcat
                : $"{organSubcat}† {organDom.Path.SecondaryCode}*";
            var msgs = new List<string>(sysPath.Messages)
            {
                $"OverriddenBySpecificOrganPath: 诊断已明确具体受累器官[{domOrganEntity.NormalizedValue}]并命中具体器官路径[{organDisplay}]，同树上位系统路径[{sysName} -> {sysPath.Path.PrimarySubcategoryCode}]降级为辅助参照，禁止与器官编码重复组合。"
            };
            results[i] = sysPath with { OverriddenBySubcategory = organSubcat, Messages = msgs };
        }
    }

    private static bool IsConfirmationConstraintNode(int sourceId, IcdKnowledgeSnapshot snapshot) =>
        snapshot.GetSemanticTags(sourceId).Any(t => t.TagCategory == "TestConstraint") ||
        (snapshot.NodesBySourceId.TryGetValue(sourceId, out var node) &&
         node.CleanNameZh is "伴有细菌学和组织学证实" or "被未特指的方法");

    /// <summary>
    /// 跨主导词确认状态同步降级：
    /// 当任一分支已被确认状态子节点（如 19088/19238 伴有细菌学和组织学证实 -> A15.5）覆盖时，
    /// 其他主导词产出的同未证实编码且未消费证实节点的路径（如 狭窄→气管→结核性 NEC A16.4）同步降级至 Bucket 4。
    /// </summary>
    private static void ApplyCrossLeadConfirmationSync(
        List<PathSemanticValidation> results,
        IcdKnowledgeSnapshot snapshot)
    {
        if (results.Count <= 1)
            return;

        var confirmationOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in results)
        {
            if (string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;
            if (!r.Messages.Any(m =>
                    m.StartsWith("OverriddenByConfirmationBranch:", StringComparison.Ordinal) ||
                    m.StartsWith("OverriddenByRedirectConfirmationBranch:", StringComparison.Ordinal)))
                continue;

            var targetConfirmed = r.OverriddenBySubcategory;
            var hasActiveConfirmed = results.Any(o =>
                o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
                string.Equals(o.Path.PrimarySubcategoryCode, targetConfirmed, StringComparison.OrdinalIgnoreCase) &&
                o.Path.Nodes.Any(n => IsConfirmationConstraintNode(n.SourceId, snapshot)));
            if (hasActiveConfirmed)
            {
                confirmationOverrides.TryAdd(r.Path.PrimarySubcategoryCode, targetConfirmed);
            }
        }

        if (confirmationOverrides.Count == 0)
            return;

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;
            if (!confirmationOverrides.TryGetValue(r.Path.PrimarySubcategoryCode, out var confirmedCode))
                continue;
            if (r.Path.Nodes.Any(n => IsConfirmationConstraintNode(n.SourceId, snapshot)))
                continue;

            var msgs = new List<string>(r.Messages)
            {
                $"OverriddenByConfirmationBranch: 其他主导词路径已命中确认状态编码[{confirmedCode}]，当前未证实编码[{r.Path.PrimarySubcategoryCode}]同步降级为备选参照。"
            };
            results[i] = r with { OverriddenBySubcategory = confirmedCode, Messages = msgs };
        }
    }

    /// <summary>
    /// 交叉引用递归延伸父路径覆盖：
    /// 当索引节点（如 41979 纤维变性→肺、9269 肺炎→结核性、30393 气胸→结核性、49053 支气管扩张→结核性）
    /// 沿同树真子节点继续深入后转引，或经「另见」转引至目标分支并进一步命中 TestConstraint 确认节点（如 18849/18851/18850/18848）时，
    /// 原入口/过渡节点的默认编码（如 J84.1 / A16.2）自动降级为 PartialPathMatch 备选参照，禁止抢占 Bucket 1。
    /// </summary>
    private static void ApplyRedirectExtensionSuppression(
        List<PathSemanticValidation> results,
        IcdKnowledgeSnapshot snapshot)
    {
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;

            var prefixLen = r.Path.Nodes.Count;
            if (prefixLen == 0)
                continue;

            var tailId = r.Path.Nodes[^1].SourceId;
            var baseRedirCount = r.Path.RedirectChain.Count;

            PathSemanticValidation? bestExtension = null;
            var bestIsTestConfirmation = false;

            foreach (var other in results)
            {
                if (other.Path.PathId == r.Path.PathId)
                    continue;
                if (other.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                    !string.IsNullOrEmpty(other.OverriddenBySubcategory))
                    continue;
                if (other.Messages.Any(m => m.StartsWith("RedirectSemanticDrift:", StringComparison.Ordinal)))
                    continue;
                if (string.Equals(other.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (other.Path.RedirectChain.Count <= baseRedirCount || other.Path.Nodes.Count <= prefixLen)
                    continue;

                var samePrefix = true;
                for (var k = 0; k < prefixLen; k++)
                {
                    if (other.Path.Nodes[k].SourceId != r.Path.Nodes[k].SourceId)
                    {
                        samePrefix = false;
                        break;
                    }
                }
                if (!samePrefix)
                    continue;

                var hasLocalChildBeforeRedirect = other.Path.RedirectChain[baseRedirCount].FromSourceId != tailId;
                var hasRedirectTestConfirmation = false;
                for (var k = prefixLen; k < other.Path.Nodes.Count; k++)
                {
                    var node = other.Path.Nodes[k];
                    if (snapshot.GetSemanticTags(node.SourceId).Any(t => t.TagCategory == "TestConstraint") ||
                        node.CleanNameZh is "伴有细菌学和组织学证实" or "被未特指的方法")
                    {
                        hasRedirectTestConfirmation = true;
                        break;
                    }
                }

                if (!hasLocalChildBeforeRedirect && !hasRedirectTestConfirmation)
                    continue;

                if (bestExtension is null ||
                    (other.SemanticStatus == PathSemanticStatus.Valid && bestExtension.SemanticStatus != PathSemanticStatus.Valid) ||
                    (other.SemanticStatus == bestExtension.SemanticStatus && other.Path.Nodes.Count > bestExtension.Path.Nodes.Count))
                {
                    bestExtension = other;
                    bestIsTestConfirmation = hasRedirectTestConfirmation;
                }
            }

            if (bestExtension is null)
                continue;

            var targetCode = bestExtension.Path.PrimarySubcategoryCode;
            var reason = bestIsTestConfirmation
                ? $"OverriddenByRedirectConfirmationBranch: 交叉引用已展开至确认状态子路径[{targetCode}]，当前入口默认编码降级为备选参照。"
                : $"OverriddenByRedirectDeeperChild: 同一分支继续下钻并转引至更特指路径[{targetCode}]，当前前置默认编码降级为备选参照。";
            var msgs = new List<string>(r.Messages) { reason };
            results[i] = r with { OverriddenBySubcategory = targetCode, Messages = msgs };
        }
    }

    /// <summary>
    /// 转引目标语义漂移护栏：
    /// 当索引存在明确的 See 转引边且跨出原主导词树、跳转到临床性质不完全等价的目标疾病主导词
    /// （如「腹泻 → 细菌性 - 见 痢疾，细菌性(A03.9)」），但诊断原文未提及目标疾病且存在非转引一般路径（如 A04.9）时，
    /// 不得无条件采纳转引目标编码为最终结论，须降级为 ConditionalCandidate 并标出语义冲突供临床核验。
    /// </summary>
    private static void ApplyRedirectSemanticDriftGuard(List<PathSemanticValidation> results, DiagnosisParseResult parseResult, IcdKnowledgeSnapshot snapshot)
    {
        static bool IsNonGenericDirectPath(PathSemanticValidation v) =>
            v.SemanticStatus == PathSemanticStatus.Valid &&
            string.IsNullOrEmpty(v.OverriddenBySubcategory) &&
            v.Path.RedirectChain.Count == 0 &&
            !(v.Path.Nodes.Count == 1 && v.Path.PrimarySubcategoryCode == "B99");

        var hasDirectAlternativeCode = results.Any(IsNonGenericDirectPath);
        if (!hasDirectAlternativeCode)
            return;

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;

            var seeRedirect = r.Path.RedirectChain.FirstOrDefault(rc => rc.RedirectType == RedirectType.See);
            if (seeRedirect is null)
                continue;

            var srcRoot = r.Path.Nodes[0];
            var targetRoot = r.Path.Nodes.LastOrDefault(n => n.Level == 0);
            if (targetRoot is null || targetRoot.SourceId == srcRoot.SourceId)
                continue;

            // 若源主导词与目标主导词在同义词表内等价（如 肠炎 ↔ 小肠炎），不视为语义漂移
            if (IndexMatchSynonymHelper.ExpandForIndexSearch(srcRoot.CleanNameZh, snapshot)
                .Contains(targetRoot.CleanNameZh, StringComparer.OrdinalIgnoreCase))
                continue;

            // 若存在同编码的非转引直接路径（如 10550 副伤寒→32216 热 与直接 32216 热 同为 A01.1），不视为语义漂移
            var hasSameCodeDirect = results.Any(o =>
                o.SemanticStatus == PathSemanticStatus.Valid &&
                o.Path.RedirectChain.Count == 0 &&
                string.Equals(o.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase));
            if (hasSameCodeDirect)
                continue;

            // 若存在编码不同的非转引有效路径，且诊断原文及实体均未提及目标疾病主导词（如未提痢疾/菌痢/志贺），触发语义漂移保护
            var hasDifferentCodeDirect = results.Any(o =>
                IsNonGenericDirectPath(o) &&
                !string.Equals(o.Path.PrimarySubcategoryCode, r.Path.PrimarySubcategoryCode, StringComparison.OrdinalIgnoreCase));
            if (!hasDifferentCodeDirect)
                continue;

            var targetSegments = IndexTermSplitter.SplitCommaSegments(targetRoot.CleanNameZh)
                .Where(s => s.Length >= 2)
                .ToArray();
            var targetMentionedInDiag =
                parseResult.NormalizedText.Contains(targetRoot.CleanNameZh, StringComparison.OrdinalIgnoreCase) ||
                targetSegments.Any(seg => parseResult.NormalizedText.Contains(seg, StringComparison.OrdinalIgnoreCase)) ||
                parseResult.Entities.Any(e =>
                    e.NormalizedValue.Contains(targetRoot.CleanNameZh, StringComparison.OrdinalIgnoreCase) ||
                    targetSegments.Any(seg =>
                        e.NormalizedValue.Contains(seg, StringComparison.OrdinalIgnoreCase) ||
                        e.SurfaceText.Contains(seg, StringComparison.OrdinalIgnoreCase)) ||
                    (targetRoot.CleanNameZh == "痢疾" && e.NormalizedValue is "菌痢" or "志贺菌"));
            if (targetMentionedInDiag)
                continue;

            // 「晚期效应」与「后遗症」在 ICD-10 第三卷为完全等价同义入口（40097 晚期效应 - 见 后遗症），不视作语义漂移
            if (targetRoot.SourceId == 14975 &&
                parseResult.NormalizedText.Contains("晚期效应", StringComparison.Ordinal))
                continue;

            var msgs = new List<string>(r.Messages)
            {
                $"RedirectSemanticDrift: 索引节点[{seeRedirect.FromSourceId}]转引至[{targetRoot.CleanNameZh}({r.Path.PrimarySubcategoryCode})]，但诊断未明确提及[{targetRoot.CleanNameZh}]，一般{srcRoot.CleanNameZh}与{targetRoot.CleanNameZh}临床语义不完全等价；保留为条件候选，禁止无条件当成最终编码。"
            };
            results[i] = r with
            {
                SemanticStatus = PathSemanticStatus.Conditional,
                Messages = msgs
            };
        }
    }

    private static void ApplyClaimedCausalIsolation(List<PathSemanticValidation> results, DiagnosisParseResult parseResult)
    {
        var claimedRels = parseResult.Relations.Where(r => r.RelationType == "CLAIMED_CAUSED_BY").ToList();
        if (claimedRels.Count == 0) return;

        var entityById = parseResult.Entities.ToDictionary(e => e.EntityId, StringComparer.Ordinal);
        var subjectTokens = parseResult.Entities
            .Where(e => e.Dimension is "CoreDisease" or "AnatomicalSite")
            .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var causeTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in claimedRels)
        {
            if (entityById.TryGetValue(rel.TargetEntityId, out var causeEntity))
            {
                causeTokens.Add(causeEntity.SurfaceText);
                causeTokens.Add(causeEntity.NormalizedValue);
                if (causeEntity.CanonicalConceptId == "DIS_FOOD_POISONING")
                    causeTokens.Add("食物");
            }
        }
        if (subjectTokens.Count == 0 || causeTokens.Count == 0) return;

        var activePaths = results.Where(r => r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional).ToList();
        var hasSubjectHit = activePaths.Any(r => r.Path.ConsumedTokens.Any(t => subjectTokens.Contains(t)));
        var hasCombinedHit = activePaths.Any(r =>
            r.Path.ConsumedTokens.Any(t => subjectTokens.Contains(t)) &&
            r.Path.ConsumedTokens.Any(t => causeTokens.Contains(t)));

        if (!hasSubjectHit || hasCombinedHit) return;

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional)) continue;

            var hitsSubject = r.Path.ConsumedTokens.Any(t => subjectTokens.Contains(t));
            var hitsCause = r.Path.ConsumedTokens.Any(t => causeTokens.Contains(t));

            if (hitsSubject && !hitsCause)
            {
                var msgs = new List<string>(r.Messages)
                {
                    "PrimarySubjectBranch: 疾病主体真实索引路径命中；第一卷索引未发现与声称病因的直接修饰或转引关系，禁止强行拼接复合编码。"
                };
                results[i] = r with { Messages = msgs };
            }
            else if (hitsCause && !hitsSubject)
            {
                var msgs = new List<string>(r.Messages)
                {
                    "IndependentEtiologyBranch: 独立病因线索分支（与主体路径隔离保留）；适用条件及致病类型需结合临床记录另行核实，不可替代主体编码，亦不允许自动合并为复合编码。"
                };
                results[i] = r with
                {
                    SemanticStatus = PathSemanticStatus.Conditional,
                    Messages = msgs
                };
            }
        }
    }

    /// <summary>
    /// 高覆盖完整倒排路径晋升：
    /// 当当前 Bucket 1（Valid）全部只是单节点残缺裸根（如「水疱 R23.8」），而全库倒排召回的多级路径
    /// 实现了诊断全部有效汉字的 100% 覆盖、无冲突告警且严格消费更多核心要素时，
    /// 晋升该完整路径为 Valid，交由后续支配规则自动抑制残缺裸根。
    /// （保护无 Bucket 1 路径的纯倒排兜底案例如「沃-弗综合征」维持 Bucket 3。）
    /// </summary>
    private static void PromoteFullCoverageInvertedPathsOverBareRoots(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult)
    {
        var activeValid = results
            .Where(r => r.SemanticStatus == PathSemanticStatus.Valid &&
                        string.IsNullOrEmpty(r.OverriddenBySubcategory))
            .ToList();

        if (activeValid.Count == 0 || activeValid.Any(v => v.Path.Nodes.Count > 1))
            return;

        var diagChars = new HashSet<char>();
        foreach (var ch in parseResult.NormalizedText)
        {
            if (ch >= '\u4e00' && ch <= '\u9fff' && ch is not ('的' or '性'))
                diagChars.Add(ch);
        }
        if (diagChars.Count < 3)
            return;

        var maxValidConsumed = activeValid.Max(v => v.Path.ConsumedTokens.Count);

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.Path.PathChannel != "InvertedFallback" ||
                r.SemanticStatus != PathSemanticStatus.Conditional ||
                !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                r.Path.Nodes.Count < 2 ||
                r.Path.ConsumedTokens.Count <= maxValidConsumed)
            {
                continue;
            }

            if (r.Messages.Any(m => !m.StartsWith("InvertedFallbackRecall:", StringComparison.Ordinal)))
                continue;

            var pathChars = new HashSet<char>();
            foreach (var step in r.Path.Nodes)
            {
                foreach (var ch in step.CleanNameZh)
                {
                    if (ch >= '\u4e00' && ch <= '\u9fff')
                        pathChars.Add(ch);
                }
            }

            // 反向覆盖也要成立。单独输入末层原文时，字面全覆盖不能补出缺失的父级疾病或关系。
            var leaf = r.Path.Nodes[^1].CleanNameZh.Replace('，', ',');
            var input = parseResult.NormalizedText;
            if ((input == leaf || "伴有" + input == leaf) &&
                r.Path.Nodes.SkipLast(1).Any(n => !IndexTermSplitter.SplitCommaSegments(n.CleanNameZh)
                    .Any(t => input.Contains(t, StringComparison.Ordinal)))) continue;

            if (diagChars.IsSubsetOf(pathChars))
            {
                results[i] = r with { SemanticStatus = PathSemanticStatus.Valid };
            }
        }
    }

    private static int CountMatchedCoreEntities(IndexMatchPath path, DiagnosisParseResult parse)
    {
        var coreDims = parse.Entities
            .Where(e => e.Dimension is "CoreDisease" or "AnatomicalSite" or "Pathogen" or "Etiology" or "TemporalRelation")
            .ToList();
        var count = 0;
        foreach (var e in coreDims)
        {
            if (path.ConsumedTokens.Contains(e.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
                path.ConsumedTokens.Contains(e.NormalizedValue, StringComparer.OrdinalIgnoreCase))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// 判定 A04 分支路径的末级是否为「细菌 NEC / 特指的 NEC」这类通用占位节点。
    /// 通用占位路径不得视为病原体专属路径命中。
    /// </summary>
    private static bool IsGenericBacterialNecTail(IndexMatchPath path, IcdKnowledgeSnapshot snapshot)
    {
        var tail = path.Nodes[^1];
        if (!snapshot.NodesBySourceId.TryGetValue(tail.SourceId, out var node))
            return false;

        return node.CleanNameZh is "细菌" or "细菌性" or "特指的" ||
               (node.HasNec && (node.CleanNameZh.Contains("细菌", StringComparison.Ordinal) ||
                                node.CleanNameZh.Contains("特指", StringComparison.Ordinal)));
    }

    /// <summary>
    /// 判定 A48/A49 路径是否为泛化的细菌感染占位路径。
    /// 典型形态：[11051 感染] → [11311 假单胞菌 NEC] A49.8、[11051 感染] → [11658 细菌性] → [11663 其他特指] A48.8。
    /// 这些节点只表达「其他细菌感染」的分类占位，不代表器官特异性临床表现。
    /// </summary>
    private static bool IsGenericInfectionPlaceholderPath(IndexMatchPath path, IcdKnowledgeSnapshot snapshot)
    {
        var tail = path.Nodes[^1];
        if (!snapshot.NodesBySourceId.TryGetValue(tail.SourceId, out var node))
            return false;

        // NEC 占位特征在 OriginalNameZh 中（CleanNameZh 已剥离 NEC 后缀）。
        // 只认**纯泛化**的 NEC 占位节点（如「假单胞菌 NEC」A49.8）；
        // 「葡萄球菌性 NEC(溶血性)」A49.0、「链球菌 NEC(溶血性)」A49.1 带括号限定，
        // 已表达病原体特异性，不在泛化之列。
        if (node.HasNec)
        {
            var orig = node.OriginalNameZh ?? string.Empty;
            var necIdx = orig.IndexOf("NEC", StringComparison.Ordinal);
            if (necIdx < 0)
                return false;

            var afterNec = orig[(necIdx + 3)..].TrimStart();
            return !afterNec.StartsWith("(", StringComparison.Ordinal) &&
                   !afterNec.StartsWith("（", StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>
    /// 同父节点下若存在「{单字A}和{单字B}」联合分支（如 [30465] 大和小 K57.5 → [30466] K57.4）有效命中，
    /// 则同父下单字分支 A 或 B（如 [30463] 大 / [30467] 小）降级让位，避免双侧/联合诊断误选单侧编码。
    /// </summary>
    private static void ApplySameParentJointBranchDominance(List<PathSemanticValidation> results)
    {
        for (var i = 0; i < results.Count; i++)
        {
            var joint = results[i];
            if (joint.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(joint.OverriddenBySubcategory))
                continue;
            var jNodes = joint.Path.Nodes;
            for (var depth = 1; depth < jNodes.Count; depth++)
            {
                var jName = jNodes[depth].CleanNameZh;
                if (jName.Length != 3 || jName[1] != '和')
                    continue;
                var parentId = jNodes[depth - 1].SourceId;
                var charA = jName[0].ToString();
                var charB = jName[2].ToString();
                var jointCode = joint.Path.PrimarySubcategoryCode;
                for (var j = 0; j < results.Count; j++)
                {
                    if (j == i) continue;
                    var peer = results[j];
                    if (peer.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(peer.OverriddenBySubcategory))
                        continue;
                    var pNodes = peer.Path.Nodes;
                    if (pNodes.Count <= depth || pNodes[depth - 1].SourceId != parentId)
                        continue;
                    var pName = pNodes[depth].CleanNameZh;
                    if (pName == charA || pName == charB)
                    {
                        results[j] = peer with
                        {
                            OverriddenBySubcategory = jointCode,
                            Messages = [.. peer.Messages, $"JointBranchDominance: 同父联合分支[{jName} -> {jointCode}]覆盖双侧，单侧分支[{pName}]让位。"]
                        };
                    }
                }
            }
        }
    }

    /// <summary>
    /// 诊断包含强修饰限定词（陈旧性/复发性/习惯性/先天性）时，优先保留消费该限定词的非急性/非创伤分支，
    /// 避免同根未消费该限定的急性 S/T 编码反向压制（并跳过诊断未提「软组织」的软组织占位分支）。
    /// </summary>
    private static void ApplySameRootQualifierOverAcuteDominance(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot)
    {
        var text = parseResult.NormalizedText;
        if (text.Contains("急性", StringComparison.Ordinal) || text.Contains("创伤性", StringComparison.Ordinal))
            return;

        string[] strongQualifiers = ["陈旧性", "复发性", "习惯性", "先天性"];
        static bool NodeContainsQual(PathNodeStep step, string qual, IcdKnowledgeSnapshot snap)
        {
            if (step.CleanNameZh.Contains(qual, StringComparison.Ordinal))
                return true;
            if (snap.NodesBySourceId.TryGetValue(step.SourceId, out var rt))
            {
                if (rt.OriginalNameZh.Contains(qual, StringComparison.Ordinal))
                    return true;
                if (!rt.NonEssentialModifiers.IsDefaultOrEmpty &&
                    rt.NonEssentialModifiers.Any(m => m.Contains(qual, StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        foreach (var qual in strongQualifiers)
        {
            if (!text.Contains(qual, StringComparison.Ordinal))
                continue;
            if (text.Contains("非" + qual, StringComparison.Ordinal) || text.Contains("无" + qual, StringComparison.Ordinal))
                continue;

            var byRoot = results
                .Select((r, idx) => (r, idx))
                .Where(x => x.r.Path.Nodes.Count >= 2 &&
                            x.r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional)
                .GroupBy(x => x.r.Path.Nodes[0].SourceId);

            foreach (var grp in byRoot)
            {
                var qualWinner = grp
                    .Where(x => x.r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                                !x.r.Path.PrimarySubcategoryCode.StartsWith("S", StringComparison.OrdinalIgnoreCase) &&
                                !x.r.Path.PrimarySubcategoryCode.StartsWith("T", StringComparison.OrdinalIgnoreCase) &&
                                !(x.r.Path.Nodes[^1].CleanNameZh.Contains("软组织", StringComparison.Ordinal) &&
                                  !text.Contains("软组织", StringComparison.Ordinal)) &&
                                x.r.Path.Nodes.Skip(1).Any(n => NodeContainsQual(n, qual, snapshot)))
                    .OrderByDescending(x => x.r.SemanticStatus == PathSemanticStatus.Valid)
                    .ThenByDescending(x => string.IsNullOrEmpty(x.r.OverriddenBySubcategory))
                    .ThenByDescending(x => x.r.Path.Nodes.Count)
                    .FirstOrDefault();

                if (qualWinner.r is null)
                    continue;

                var winCode = qualWinner.r.Path.PrimarySubcategoryCode;
                if (!string.IsNullOrEmpty(qualWinner.r.OverriddenBySubcategory))
                {
                    results[qualWinner.idx] = qualWinner.r with
                    {
                        OverriddenBySubcategory = null,
                        Messages = [.. qualWinner.r.Messages, $"QualifierOverAcutePreferred: 诊断含强限定[{qual}]，恢复非急性专属分支[{winCode}]主选资格。"]
                    };
                }
                foreach (var (r, idx) in grp)
                {
                    if (string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                        (r.Path.PrimarySubcategoryCode.StartsWith("S", StringComparison.OrdinalIgnoreCase) ||
                         r.Path.PrimarySubcategoryCode.StartsWith("T", StringComparison.OrdinalIgnoreCase)) &&
                        !r.Path.Nodes.Skip(1).Any(n => NodeContainsQual(n, qual, snapshot)))
                    {
                        results[idx] = r with
                        {
                            OverriddenBySubcategory = winCode,
                            Messages = [.. r.Messages, $"QualifierOverAcutePreferred: 诊断含强限定[{qual}]且同根已命中非急性专属分支[{winCode}]，未消费该限定的急性创伤编码降级参照。"]
                        };
                    }
                }
            }
        }
    }

    /// <summary>
    /// 同树 See 转引概念扩展核验：
    /// 当索引节点经「见(See)」强制转引至同一主导词树下带明确炎症/病变后缀的目标节点
    /// （如 18793 结核 → 18942 腱(鞘) -[见: 结核，腱鞘炎]→ 18944 腱鞘炎），
    /// 且诊断原文未明确提及目标病变名称（如仅写“肌腱结核”未写“腱鞘炎”）时，
    /// 保留 Bucket 1 主推荐并附加概念差异人工核验提示，严禁无提示直接将“肌腱”等同于“腱鞘炎”。
    /// </summary>
    private static void ApplySameTreeSeeConceptReviewNotes(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot)
    {
        static int GetRootSourceId(IndexNodeRuntime node, IcdKnowledgeSnapshot snap)
        {
            var cur = node;
            var guard = 0;
            while (cur.ParentSourceId > 0 && guard++ < 16)
            {
                if (!snap.NodesBySourceId.TryGetValue(cur.ParentSourceId, out var parent))
                    break;
                cur = parent;
            }
            return cur.SourceId;
        }

        string[] pathologySuffixes = ["囊肿", "脓肿", "炎", "病", "瘤"];

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus != PathSemanticStatus.Valid || !string.IsNullOrEmpty(r.OverriddenBySubcategory))
                continue;
            if (r.Path.RedirectChain.Count == 0)
                continue;

            foreach (var seeEdge in r.Path.RedirectChain)
            {
                if (seeEdge.RedirectType != RedirectType.See || !seeEdge.ToSourceId.HasValue)
                    continue;
                if (!snapshot.NodesBySourceId.TryGetValue(seeEdge.FromSourceId, out var srcNode) ||
                    !snapshot.NodesBySourceId.TryGetValue(seeEdge.ToSourceId.Value, out var targetNode))
                    continue;

                if (GetRootSourceId(srcNode, snapshot) != GetRootSourceId(targetNode, snapshot))
                    continue;

                var targetName = targetNode.CleanNameZh?.Trim() ?? string.Empty;
                var srcName = srcNode.CleanNameZh?.Trim() ?? string.Empty;
                if (targetName.Length < 3 || string.IsNullOrWhiteSpace(srcName))
                    continue;

                var matchedSuffix = pathologySuffixes.FirstOrDefault(s => targetName.EndsWith(s, StringComparison.Ordinal));
                if (matchedSuffix is null || srcName.EndsWith(matchedSuffix, StringComparison.Ordinal))
                    continue;

                var targetStem = targetName[..^matchedSuffix.Length];
                if (parseResult.NormalizedText.Contains(targetName, StringComparison.Ordinal) ||
                    (targetStem.Length >= 2 && parseResult.NormalizedText.Contains(targetStem, StringComparison.Ordinal)))
                    continue;

                var note = $"RedirectConceptReview: 索引节点[{srcNode.SourceId}:{srcNode.OriginalNameZh}]经[见:{seeEdge.TargetText}]转引归并至[{targetNode.SourceId}:{targetName}({r.Path.PrimarySubcategoryCode})]，原诊断未明确提及“{targetName}”，请核实临床实际是否确属{targetName}或局部解剖组织病变。";
                if (!r.Messages.Contains(note, StringComparer.Ordinal))
                {
                    var msgs = new List<string>(r.Messages) { note };
                    results[i] = r with { Messages = msgs };
                    r = results[i];
                }
            }
        }
    }

    /// <summary>
    /// 通用「先天性发育畸形(Q章) × 特定感染性病因(A/B章)」概念冲突护栏：
    /// 当诊断未注明先天性/围生期起源且未明确并列双诊断时，若特定感染性病因（如结核、梅毒、明确病原体）
    /// 与 Q 章先天畸形在第一卷索引树中不存在真实交叉修饰链，禁止单边将 Q 章编码放入 Bucket 1 或自动拼接，
    /// 须拦截降级并提示临床核实（并存双诊断 / 感染性局部病变 / 窦道或瘘 / 原文存疑）。
    /// </summary>
    private static void ApplyCongenitalInfectiousConflictGuard(
        List<PathSemanticValidation> results,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot)
    {
        if (results.Count == 0)
            return;

        var norm = parseResult.NormalizedText;
        if (norm.Contains("先天", StringComparison.Ordinal) ||
            norm.Contains("围生期", StringComparison.Ordinal) ||
            norm.Contains("宫内", StringComparison.Ordinal) ||
            norm.Contains("母婴", StringComparison.Ordinal) ||
            norm.Contains("遗传性", StringComparison.Ordinal))
        {
            return;
        }

        if (parseResult.Relations.Any(r => r.RelationType is "COMPLICATED_BY" or "CLAIMED_CAUSED_BY") ||
            norm.Contains("伴有", StringComparison.Ordinal) ||
            norm.Contains("合并", StringComparison.Ordinal) ||
            norm.Contains("并发", StringComparison.Ordinal) ||
            norm.Contains("伴发", StringComparison.Ordinal) ||
            norm.Contains('、') ||
            norm.Contains('+'))
        {
            return;
        }

        var specificInfectiousEntities = parseResult.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                        e.Source != "semantic-inference" &&
                        e.CanonicalConceptId != "DIS_INFECTION" &&
                        ((e.Dimension is "Pathogen" or "PathogenSubtype") ||
                         (e.Dimension == "CoreDisease" &&
                          (e.CanonicalConceptId.StartsWith("TB_", StringComparison.Ordinal) ||
                           e.NormalizedValue is "结核" or "梅毒" or "麻风" or "风疹" or "弓形虫病" or "巨细胞病毒病"
                               or "艾滋病" or "布鲁菌病" or "伤寒" or "沙门菌病" or "包虫病" or "血吸虫病" or "囊虫病"
                               or "疟疾" or "放线菌病"))))
            .ToList();
        if (specificInfectiousEntities.Count == 0)
            return;

        var infTokens = specificInfectiousEntities
            .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var qChapterCandidates = results
            .Where(r => r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                        r.Path.PathChannel != "InvertedFallback" &&
                        r.Path.PrimarySubcategoryCode.StartsWith("Q", StringComparison.OrdinalIgnoreCase) &&
                        !r.Path.ConsumedTokens.Any(t => infTokens.Contains(t)))
            .ToList();
        if (qChapterCandidates.Count == 0)
            return;

        var qConsumedCoreTokens = qChapterCandidates
            .SelectMany(q => q.Path.ConsumedTokens)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 若直接索引树存在同时消费「特定感染病因 + 先天畸形核心词」的有效通道，说明索引允许组合，不拦截
        var hasDirectCombined = results.Any(r =>
            r.Path.PathChannel != "InvertedFallback" &&
            r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
            r.Path.ConsumedTokens.Any(t => infTokens.Contains(t)) &&
            r.Path.ConsumedTokens.Any(t => qConsumedCoreTokens.Contains(t)));
        if (hasDirectCombined)
            return;

        var infLabel = string.Join("/", specificInfectiousEntities.Select(e => e.SurfaceText).Distinct(StringComparer.Ordinal));
        var qLabel = string.Join("/", qChapterCandidates.Select(q => $"{q.Path.Nodes[0].CleanNameZh}({q.Path.PrimarySubcategoryCode})").Distinct(StringComparer.Ordinal));

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional))
                continue;

            var hitsInf = r.Path.ConsumedTokens.Any(t => infTokens.Contains(t));
            var hitsQCore = r.Path.ConsumedTokens.Any(t => qConsumedCoreTokens.Contains(t));

            if (r.Path.PrimarySubcategoryCode.StartsWith("Q", StringComparison.OrdinalIgnoreCase) && !hitsInf)
            {
                var msgs = new List<string>(r.Messages)
                {
                    $"CongenitalInfectiousConflict: [{r.Path.Nodes[0].CleanNameZh}({r.Path.PrimarySubcategoryCode})]属先天性发育畸形(Q章)，与诊断特定感染病因[{infLabel}]存在本质概念冲突且第一卷索引无此修饰路径；禁止单边定码或与感染码自动拼接，请临床核实（先天畸形伴发感染双诊断 / 感染性器官或脊柱病变 / 窦道或瘘 / 原文存疑）。"
                };
                results[i] = r with
                {
                    SemanticStatus = PathSemanticStatus.Suspect,
                    OverriddenBySubcategory = null,
                    Messages = msgs
                };
            }
            else if (hitsInf && !hitsQCore)
            {
                var msgs = new List<string>(r.Messages)
                {
                    $"CongenitalInfectiousConflict: 诊断同时包含特定感染病因[{infLabel}]与先天性畸形词[{qLabel}]且索引树无交叉路径；单边感染候选[{r.Path.PrimarySubcategoryCode}]须经人工核实，禁止未核实即定码或自动拼接Q章编码。"
                };
                results[i] = r with
                {
                    SemanticStatus = PathSemanticStatus.Conditional,
                    OverriddenBySubcategory = null,
                    Messages = msgs
                };
            }
        }
    }

    private static void ApplyStatusEpilepticusDominance(List<PathSemanticValidation> results, DiagnosisParseResult parseResult)
    {
        var text = parseResult.NormalizedText;
        if (!text.Contains("状态", StringComparison.Ordinal) ||
            text.Contains("无状态", StringComparison.Ordinal) ||
            text.Contains("非状态", StringComparison.Ordinal))
            return;

        var hasExplicitStatusEp = text.Contains("持续状态", StringComparison.Ordinal) &&
                                  !text.Contains("非持续状态", StringComparison.Ordinal) &&
                                  !text.Contains("无持续状态", StringComparison.Ordinal);

        if (hasExplicitStatusEp)
        {
            var g41Cand = results.FirstOrDefault(r =>
                r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                r.Path.PrimarySubcategoryCode.StartsWith("G41", StringComparison.OrdinalIgnoreCase) &&
                r.Path.Nodes.Any(n => n.CleanNameZh.Contains("持续", StringComparison.Ordinal)));
            if (g41Cand is not null)
            {
                var target = g41Cand.Path.PrimarySubcategoryCode;
                for (var i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    if (r.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                        string.IsNullOrEmpty(r.OverriddenBySubcategory) &&
                        r.Path.PrimarySubcategoryCode.StartsWith("G40", StringComparison.OrdinalIgnoreCase))
                    {
                        results[i] = r with
                        {
                            OverriddenBySubcategory = target,
                            Messages = [.. r.Messages, $"StatusEpilepticusDominance: 诊断明确含「持续状态」，非持续状态路径让位给[{target}]。"]
                        };
                    }
                }
            }
            return;
        }

        // 句尾为「状态」（如「癫痫大发作状态」）：若存在单层漏掉「状态」的 G40 根路径，
        // 且同时存在消费了「持续状态」并命中该单层根主型词（如「大发作」「小发作」）的多级 G41 路径，则单层让位。
        if (!text.EndsWith("状态", StringComparison.Ordinal))
            return;

        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.SemanticStatus is not (PathSemanticStatus.Valid or PathSemanticStatus.Conditional) ||
                !string.IsNullOrEmpty(r.OverriddenBySubcategory) ||
                r.Path.Nodes.Count != 1 ||
                !r.Path.PrimarySubcategoryCode.StartsWith("G40", StringComparison.OrdinalIgnoreCase))
                continue;

            var rootName = r.Path.Nodes[0].CleanNameZh;
            var subtypeKey = rootName.StartsWith("癫痫", StringComparison.Ordinal) && rootName.Length >= 4
                ? rootName[2..]
                : rootName;
            if (subtypeKey.Length < 2) continue;

            var better = results.FirstOrDefault(o =>
                o.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                string.IsNullOrEmpty(o.OverriddenBySubcategory) &&
                o.Path.Nodes.Count >= 2 &&
                o.Path.PrimarySubcategoryCode.StartsWith("G41", StringComparison.OrdinalIgnoreCase) &&
                o.Path.Nodes.Any(n => n.CleanNameZh.Contains("持续", StringComparison.Ordinal)) &&
                o.Path.Nodes.Any(n => n.CleanNameZh.Contains(subtypeKey, StringComparison.Ordinal)));
            if (better is not null)
            {
                results[i] = r with
                {
                    OverriddenBySubcategory = better.Path.PrimarySubcategoryCode,
                    Messages = [.. r.Messages, $"StatusSuffixDominance: 单层根遗漏句尾「状态」，让位给多级持续状态路径[{better.Path.PrimarySubcategoryCode}]。"]
                };
            }
        }
    }
}
