using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Application.Options;
using ICD.Engine.Domain.Enums;
using Microsoft.Extensions.Options;

namespace ICD.Engine.Matching;

/// <summary>
/// Phase 1 普通 ICD 策略实现（V2.1 第 2.4 节可插拔策略路由唯一激活策略）。
/// </summary>
public sealed class CommonIcdStrategy : IMatchingStrategy
{
    private readonly ILeadTermGenerator _leadTermGenerator;
    private readonly IIndexTreeMatcher _indexTreeMatcher;
    private readonly IPathSemanticValidator _semanticValidator;
    private readonly IClassificationRuleValidator _ruleValidator;
    private readonly IClinicalCodeDrillDownService _clinicalDrillDown;
    private readonly ICandidateRanker _ranker;
    private readonly MatchingLimitsOptions _limits;

    public string StrategyCode => "COMMON_ICD";

    public CommonIcdStrategy(
        ILeadTermGenerator leadTermGenerator,
        IIndexTreeMatcher indexTreeMatcher,
        IPathSemanticValidator semanticValidator,
        IClassificationRuleValidator ruleValidator,
        IClinicalCodeDrillDownService clinicalDrillDown,
        ICandidateRanker ranker,
        IOptions<MatchingLimitsOptions> limits)
    {
        _leadTermGenerator = leadTermGenerator;
        _indexTreeMatcher = indexTreeMatcher;
        _semanticValidator = semanticValidator;
        _ruleValidator = ruleValidator;
        _clinicalDrillDown = clinicalDrillDown;
        _ranker = ranker;
        _limits = limits.Value;
    }

    public Task<StrategyExecutionResult> ExecuteAsync(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options,
        CancellationToken ct)
    {
        var maxLead = options.MaxLeadTermCandidates > 0 ? options.MaxLeadTermCandidates : _limits.MaxLeadTermCandidates;

        // 1. 生成多主导词候选
        var leadTerms = _leadTermGenerator.Generate(parseResult, snapshot, maxLead);

        // 2. Stage 1 真实索引树扩展与转引展开
        var rawPaths = _indexTreeMatcher.SearchAndExpand(leadTerms, parseResult, snapshot, _limits);

        // 3. 语义一致性校验
        var validated = _semanticValidator.ValidateAll(rawPaths, parseResult, snapshot);

        // 过滤语义无效路径（但保留 Suspect 供告警展示）
        var activePaths = validated
            .Where(v => v.SemanticStatus != PathSemanticStatus.Invalid &&
                        (options.IncludeSuspectPaths || v.SemanticStatus != PathSemanticStatus.Suspect))
            .ToList();

        // 第一卷按完整术语独立核验，随后与第三卷共同分组、过规则和排序。
        if (VolumeOneInfectionReview.ValidatePrimary(parseResult) is { } primary)
            activePaths.Add(primary);

        // 4. 按 SubcategoryCode 归并，同编码多条证据全部保留
        var grouped = activePaths
            .GroupBy(v => $"{v.Path.PrimarySubcategoryCode}|{v.Path.SecondaryCode ?? string.Empty}", StringComparer.OrdinalIgnoreCase)
            .Select(grp => BuildCandidateGroup(grp.ToList(), parseResult))
            .ToList();

        // 若存在多个正常并列不同编码且不走组合，标记 MultipleCodeCandidates（例如 TC-STD-007 的 A15.0 vs A15.2）
        var validNonConflictCount = grouped.Count(g => g.DecisionStatus is CandidateDecisionStatus.ExactPathMatch or CandidateDecisionStatus.MultiPathSameCode or CandidateDecisionStatus.ConditionalCandidate);
        if (validNonConflictCount >= 2 &&
            parseResult.Ambiguities.Count > 0)
        {
            grouped = grouped.Select(g =>
                g.DecisionStatus != CandidateDecisionStatus.SemanticConflict
                    ? g with { DecisionStatus = CandidateDecisionStatus.MultipleCodeCandidates }
                    : g).ToList();
        }

        // 5. 分类表规则引擎验证 & .9 具体性复核
        var ruled = _ruleValidator.ValidateAndEnrich(grouped, parseResult, snapshot, options.RequireRuleValidation);

        // 6. Stage 2 临床版 2.0 受控下钻 + 同3位类目只读交叉印证
        var (drilled, alerts, finalUnmapped) = _clinicalDrillDown.DrillDown(
            ruled,
            parseResult,
            snapshot,
            options.EnableClinicalV2DrillDown,
            options.EnableClinicalCrossCheckAlert);

        // 7. 5 级硬分桶排序
        var ranked = _ranker.Rank(ReviewModifierCompetition(drilled, parseResult), options.IncludeRejected);

        // 7b. 从已确认活跃索引路径的消费词集合中，动态扣除解析阶段已消费修饰词（避免“已消费却仍报未映射”自相矛盾）
        var consumedInIndex = ranked
            .Where(g => g.DecisionStatus is not (CandidateDecisionStatus.RejectedByRule
                or CandidateDecisionStatus.SemanticConflict
                or CandidateDecisionStatus.PartialPathMatch))
            .SelectMany(g => g.ValidatedPaths)
            .SelectMany(vp => vp.Path.ConsumedTokens)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unmappedInIndex = parseResult.UnmappedModifiers
            .Where(m => !consumedInIndex.Contains(m))
            .ToList();
        var unmappedFinalAfterIndex = finalUnmapped
            .Where(m => !consumedInIndex.Contains(m))
            .ToList();

        // 8. 生成结构化转引语义冲突审计清单与人工审核引导清单
        var redirectConflicts = BuildRedirectSemanticConflicts(ranked, parseResult);
        var reviewItems = BuildManualReviewItems(ranked, alerts, unmappedFinalAfterIndex, parseResult, redirectConflicts);

        return Task.FromResult(new StrategyExecutionResult(
            StrategyCode,
            ranked,
            alerts,
            unmappedInIndex,
            unmappedFinalAfterIndex,
            reviewItems,
            redirectConflicts)
        {
            HasIndexedReviewBlocker = ruled.Any(g => g.DecisionStatus is CandidateDecisionStatus.RejectedByRule
                or CandidateDecisionStatus.SemanticConflict or CandidateDecisionStatus.RulePending ||
                g.RuleValidation.Status is RuleValidationStatus.Failed or RuleValidationStatus.RulePending
                    or RuleValidationStatus.ManualReviewRequired)
        });
    }

    // 修饰词独立成根时，须有另一条已通过校验的疾病路径才能降级，保留原候选供复核。
    private static IReadOnlyList<SubcategoryCandidateGroup> ReviewModifierCompetition(
        IReadOnlyList<SubcategoryCandidateGroup> groups, DiagnosisParseResult parse)
    {
        if (groups.Count < 2 || !parse.Entities.Any(e => e.Dimension == "DiseaseMention") ||
            parse.Entities.Where(e => e.Dimension == "DiseaseMention").ToArray() is not [var disease] ||
            parse.Entities.Any(e => e.Status != ClinicalAssertionStatus.PresentPositive)) return groups;
        var text = parse.NormalizedText;
        var alternatives = groups.Where(g => !g.IsIncomplete && !g.IsDaggerStar && g.DecisionStatus is
                CandidateDecisionStatus.ConditionalCandidate or CandidateDecisionStatus.ExactPathMatch or CandidateDecisionStatus.MultiPathSameCode)
            .SelectMany(g => g.ValidatedPaths.Where(v => v.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
                (g.ClinicalV2Candidates.FirstOrDefault()?.MatchType == "ExactClinicalMatch" ||
                 v.Path.Nodes.Count == 3 && v.Path.Nodes[1].CleanNameZh is "见于" or "由于")))
            .Select(v => v.Path.Nodes)
            .Where(nodes => nodes.Count >= 2 && nodes[0].CleanNameZh == disease.SurfaceText).ToArray();
        if (alternatives.Length == 0) return groups;
        bool IsModifier(IReadOnlyList<PathNodeStep> nodes)
        {
            if (nodes.Count == 1 && alternatives.Any(p => p[1].CleanNameZh is "老年性" or "幼年性" or "婴儿" &&
                text.Contains(p[1].CleanNameZh, StringComparison.Ordinal) &&
                nodes[0].CleanNameZh.Split('，').Contains(p[1].CleanNameZh))) return true;
            return alternatives.Any(p => p.Count == 3 && p[1].CleanNameZh is "见于" or "由于" &&
                (text == p[2].CleanNameZh + "性" + disease.SurfaceText ||
                 text == p[2].CleanNameZh + "引起的" + disease.SurfaceText) &&
                nodes.All(n => n.CleanNameZh.Length > 0 && p[2].CleanNameZh.Contains(n.CleanNameZh, StringComparison.Ordinal)));
        }
        return groups.Select(g =>
        {
            if (g.DecisionStatus is CandidateDecisionStatus.ExactPathMatch or CandidateDecisionStatus.MultiPathSameCode &&
                g.ValidatedPaths.Count > 0 && g.ValidatedPaths.All(v => IsModifier(v.Path.Nodes)))
                return g with { DecisionStatus = CandidateDecisionStatus.PartialPathMatch,
                    ClinicalV2Candidates = g.ClinicalV2Candidates.Select(c => c with
                        { InheritedDecisionStatus = CandidateDecisionStatus.PartialPathMatch }).ToArray(),
                    ConditionWarnings = [..g.ConditionWarnings, "仅覆盖年龄或病因，未覆盖疾病主体。"] };
            // 临床全名吻合不能消除索引阶段词不一致的风险。
            if (g.DecisionStatus == CandidateDecisionStatus.ConditionalCandidate && text.Contains('期') &&
                g.ClinicalV2Candidates.FirstOrDefault()?.MatchType == "ExactClinicalMatch" &&
                g.ValidatedPaths.Any(v => v.Path.Nodes is [_, _, var leaf] && leaf.CleanNameZh.EndsWith('期') &&
                    !text.Contains(leaf.CleanNameZh, StringComparison.Ordinal)))
                return g with { ConditionWarnings = [..g.ConditionWarnings, "索引阶段词与原文不一致，请核实分期。"] };
            return g;
        }).ToArray();
    }

    private static SubcategoryCandidateGroup BuildCandidateGroup(
        List<PathSemanticValidation> paths,
        DiagnosisParseResult parse)
    {
        var first = paths[0].Path;
        var hasSuspect = paths.Any(p => p.SemanticStatus == PathSemanticStatus.Suspect);
        var isOverridden = paths.All(p => !string.IsNullOrEmpty(p.OverriddenBySubcategory));

        // 通用占位路径（「细菌 NEC」「特指的 NEC」）只是分类占位，不代表病原体专属命中。
        // 若组内存在非通用的有效路径，则通用占位路径的条件警告不应把整组拉低为条件候选。
        // 例：产气杆菌肠炎 → 专属路径 [42741 产气肠杆菌 A04.8] + 通用路径 [42757→42758 A04.8]，
        //     整组应按专属路径判定，而非因通用占位分支降级。
        var hasSpecificPath = paths.Any(p =>
            p.SemanticStatus == PathSemanticStatus.Valid && !IsGenericPlaceholderPath(p.Path));
        var hasOtherSpecified = parse.Entities.Any(e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");
        if (hasSpecificPath && !hasOtherSpecified)
        {
            var specificOnly = paths.Where(p => !IsGenericPlaceholderPath(p.Path)).ToList();
            if (specificOnly.Count > 0)
                paths = specificOnly;
        }
        var hasConditional = paths.Any(p => p.SemanticStatus == PathSemanticStatus.Conditional) && !hasSpecificPath;

        CandidateDecisionStatus decision;
        if (hasSuspect) decision = CandidateDecisionStatus.SemanticConflict;
        else if (isOverridden) decision = CandidateDecisionStatus.PartialPathMatch;
        else if (hasConditional) decision = CandidateDecisionStatus.ConditionalCandidate;
        else if (paths.Count > 1) decision = CandidateDecisionStatus.MultiPathSameCode;
        else decision = CandidateDecisionStatus.ExactPathMatch;

        var warnings = paths.SelectMany(p => p.Messages).Distinct(StringComparer.Ordinal).ToList();
        var extHints = paths.SelectMany(p => p.Path.ExternalTableHints).Distinct(StringComparer.Ordinal).ToList();
        var maxCoreMatched = paths.Max(p => p.MatchedCoreElementsCount);
        var isSpecialized = paths.Any(p => p.Path.IsSpecializedPath) && !isOverridden;

        var pathConf = decision switch
        {
            CandidateDecisionStatus.MultiPathSameCode => 0.96m,
            CandidateDecisionStatus.ExactPathMatch => 0.92m,
            CandidateDecisionStatus.ConditionalCandidate => 0.78m,
            CandidateDecisionStatus.PartialPathMatch => 0.65m,
            CandidateDecisionStatus.SemanticConflict => 0.30m,
            _ => 0.70m
        };

        var primaryRole = ResolvePrimaryComponentRole(paths, parse);

        return new SubcategoryCandidateGroup(
            first.PrimarySubcategoryCode,
            first.SecondaryCode,
            first.IsDaggerStar,
            first.IsIncomplete,
            first.Category3Prefix,
            decision,
            paths,
            warnings,
            extHints,
            new RuleValidationResultDto(RuleValidationStatus.Passed, Array.Empty<string>(), Array.Empty<string>()),
            new SpecificityReviewDto(false, "NOT_REQUIRED", null, null),
            Array.Empty<ClinicalV2CandidateDto>(),
            0,
            isSpecialized,
            maxCoreMatched,
            paths.Count,
            pathConf,
            0m,
            primaryRole);
    }

    private static DiagnosisComponentRole ResolvePrimaryComponentRole(
        List<PathSemanticValidation> paths,
        DiagnosisParseResult parse)
    {
        if (parse.StructuredProfile is not { Components.Count: > 0 } profile)
            return DiagnosisComponentRole.PrimaryDisease;

        var consumed = paths.SelectMany(p => p.Path.ConsumedTokens).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hitsPrimary = profile.Components.Any(c =>
            c.Role == DiagnosisComponentRole.PrimaryDisease &&
            (consumed.Contains(c.SurfaceText) || consumed.Contains(c.NormalizedName)));
        if (hitsPrimary)
            return DiagnosisComponentRole.PrimaryDisease;

        var secondary = profile.Components.FirstOrDefault(c =>
            c.Role is DiagnosisComponentRole.Complication or DiagnosisComponentRole.Manifestation or DiagnosisComponentRole.EtiologyCondition &&
            (consumed.Contains(c.SurfaceText) || consumed.Contains(c.NormalizedName)));
        return secondary?.Role ?? DiagnosisComponentRole.PrimaryDisease;
    }

    /// <summary>
    /// 判定路径是否为通用分类占位路径。
    /// 「细菌」「特指的」「特指类型」等带 NEC 占位特征的节点只表达「其他特指的细菌性肠道感染」这一分类占位，
    /// 并不代表病原体专属命中（如吡邻单胞菌、嗜水气单胞菌在索引中无专属节点，
    /// 只能落到 [42757 细菌 NEC] → [42758 特指的 NEC] A04.8 这条通用路径）。
    /// 注意：「痢疾 → 细菌性 [21675] A03.9」属于特定疾病分型（bacillary dysentery），不得误判为通用占位。
    /// </summary>
    private static bool IsGenericPlaceholderPath(IndexMatchPath path)
    {
        if (path.Nodes.Count == 0) return false;
        var tail = path.Nodes[^1].CleanNameZh;
        if (tail == "细菌性" && path.Category3Prefix != "A04")
            return false;
        return tail is "细菌" or "细菌性" or "特指的" or "特指型" or "特指类型" or "特指类型 NEC"
                   or "特指的病原体" or "特指病原体的" or "特指病原体" or "特指细菌性病原体" ||
               tail.Contains("特指类型", StringComparison.Ordinal);
    }

    private static IReadOnlyList<RedirectSemanticConflictDto> BuildRedirectSemanticConflicts(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        DiagnosisParseResult parse)
    {
        var conflicts = new List<RedirectSemanticConflictDto>();
        var bucket1DirectGroups = groups
            .Where(g => g.BucketRank == 1 && g.ValidatedPaths.Any(vp => vp.Path.RedirectChain.Count == 0))
            .ToList();
        if (bucket1DirectGroups.Count == 0)
            return conflicts;

        var primaryAlt = bucket1DirectGroups[0];
        var altPaths = primaryAlt.ValidatedPaths
            .Where(vp => vp.Path.RedirectChain.Count == 0)
            .Select(vp => string.Join(" → ", vp.Path.Nodes.Select(n => n.SourceId)))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var g in groups)
        {
            foreach (var vp in g.ValidatedPaths)
            {
                if (!vp.Messages.Any(m => m.StartsWith("RedirectSemanticDrift:", StringComparison.Ordinal)))
                    continue;

                var nodes = vp.Path.Nodes;
                var lastRootIdx = -1;
                for (var i = nodes.Count - 1; i >= 0; i--)
                {
                    if (nodes[i].Level == 0)
                    {
                        lastRootIdx = i;
                        break;
                    }
                }
                if (lastRootIdx <= 0)
                    continue;

                var srcChain = string.Join(" → ", nodes.Take(lastRootIdx).Select(n => n.SourceId));
                var targetRoot = nodes[lastRootIdx];
                var targetChain = string.Join(" → ", nodes.Skip(lastRootIdx).Select(n => n.SourceId));

                conflicts.Add(new RedirectSemanticConflictDto(
                    srcChain,
                    targetRoot.SourceId,
                    targetChain,
                    g.SubcategoryCode,
                    altPaths,
                    primaryAlt.SubcategoryCode,
                    $"一般{parse.NormalizedText}与{targetRoot.CleanNameZh}临床语义不完全等价（诊断未明确提及{targetRoot.CleanNameZh}）",
                    "RequiresClinicalSemanticReview"));
            }
        }

        return conflicts;
    }

    private static IReadOnlyList<string> BuildManualReviewItems(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        IReadOnlyList<ClinicalCrossCheckAlertDto> alerts,
        IReadOnlyList<string> finalUnmapped,
        DiagnosisParseResult parse,
        IReadOnlyList<RedirectSemanticConflictDto> redirectConflicts)
    {
        var items = new List<string>();
        // 只提示实际入选首位的有效双语或跨卷证据，避免被淘汰候选污染复核队列。
        if (groups.FirstOrDefault() is { } tissueTop)
            items.AddRange(tissueTop.ValidatedPaths.Where(p => p.SemanticStatus == PathSemanticStatus.Valid)
                .Select(p => p.Path.TissueReview).OfType<string>().Distinct());
        if (parse.Entities.Any(e => e.Source is "index-pathogen-disease" or "index-pathogen-subtype"))
        {
            items.AddRange(parse.ParseWarnings);
            if (parse.Relations.Any(r => r.RelationType == "ACCOMPANIED_BY"))
                items.Add("原文仅说明伴随疾病，请复核是否另行编码，不推定其由主病的病原体引起。");
        }
        if (groups.Count == 0 && parse.Entities.Any(e => e.Dimension == "DiseaseMention" &&
                e.Status == ClinicalAssertionStatus.PresentPositive && e.TextStart > 0))
            items.Add("已识别疾病提及，前置限定与疾病未形成有效索引路径，请核实暴露、病因或分型。");
        // 术后括注可能描述背景。若只命中括注而未覆盖末尾疾病，不把背景当作确诊结果。
        if (groups.FirstOrDefault() is { } post && post.ClinicalV2Candidates.FirstOrDefault()?.MatchType != "ExactClinicalMatch" &&
            parse.Entities.Any(e => e.Dimension == "TemporalRelation" && e.SurfaceText == "术后") &&
            parse.NormalizedText.LastIndexOf(')') is var end && end > 0 && end + 1 < parse.NormalizedText.Length &&
            parse.Entities.Any(e => e.Dimension == "CoreDisease" && e.TextStart > end &&
                e.TextStart + e.TextLength == parse.NormalizedText.Length &&
                post.ValidatedPaths.All(v => v.Path.Nodes.All(n => !n.CleanNameZh.Contains(e.SurfaceText, StringComparison.Ordinal)))))
            items.Add("术后括注之外的结果疾病未在首选路径直接体现，请核查手术背景及主要病变。");
        // 全名缺少印证时，指出首选与原文之间的分型、病因或主体证据缺口，不凭词尾改码。
        if (groups.FirstOrDefault() is { } top && top.ClinicalV2Candidates.FirstOrDefault()?.MatchType != "ExactClinicalMatch" &&
            parse.Entities.FirstOrDefault(e => e.Dimension == "DiseaseMention" &&
                e.Status == ClinicalAssertionStatus.PresentPositive) is { } mention)
        {
            var text = parse.NormalizedText;
            var paths = top.ValidatedPaths.Select(v => v.Path.Nodes).ToArray();
            if (paths.All(path => path.All(n => !n.CleanNameZh.Contains(mention.SurfaceText, StringComparison.Ordinal))))
                items.Add($"首选路径未直接覆盖疾病提及“{mention.SurfaceText}”，请核实括注、病因和表现的主次。");
            else if (paths.Any(path => path.Count >= 3 && path[1].CleanNameZh is "见于" or "由于" &&
                     path[^1].CleanNameZh.EndsWith(mention.SurfaceText, StringComparison.Ordinal) &&
                     !text.Contains(path[^1].CleanNameZh, StringComparison.Ordinal)))
                items.Add("索引将疾病提及置于病因分支且增加了限定，请核实因果方向。");
            else if (text.Contains("其他特指", StringComparison.Ordinal) && top.SubcategoryCode.EndsWith(".9", StringComparison.Ordinal))
                items.Add("其他特指与首选末位 9 可能不一致，请核查是否存在特指分支。");
            else if (mention.TextStart >= 2 && text.EndsWith(mention.SurfaceText, StringComparison.Ordinal) &&
                text[mention.TextStart - 1] == '性' && top.DecisionStatus == CandidateDecisionStatus.ConditionalCandidate &&
                paths.All(path => path.Any(n => n.CleanNameZh.EndsWith("性" + mention.SurfaceText, StringComparison.Ordinal) &&
                    !text.Contains(n.CleanNameZh, StringComparison.Ordinal))))
                items.Add("原文与索引疾病名称的前置分型不同，不能仅按相同疾病词尾确认。");
            else if (text.EndsWith(mention.SurfaceText, StringComparison.Ordinal) &&
                     text.Length > mention.SurfaceText.Length && top.DecisionStatus == CandidateDecisionStatus.ConditionalCandidate &&
                     paths.All(path => path.Any(n => n.CleanNameZh.Length >= 2 &&
                         (n.CleanNameZh.EndsWith('性') || n.CleanNameZh.EndsWith('期')) &&
                         !text.Contains(n.CleanNameZh, StringComparison.Ordinal))))
                items.Add("首选含原文未直接明示的分型或阶段，请复核年龄和性质限定。");
        }
        // 仅提示首选，防止次选范围码干扰已完整的主诊断。
        if (groups.FirstOrDefault() is { IsIncomplete: true } first && first.SubcategoryCode.EndsWith(".-", StringComparison.Ordinal))
        {
            if (first.SuggestedRangeSubcategory is { } code)
                items.Add($"索引主码 {first.SubcategoryCode} 未完整，国临全名支持 {code}，请复核细分依据。");
            else if (first.IsDaggerStar)
                items.Add("范围主码与星号组合缺少唯一全名印证，请分别核对病因与表现，不得单独落码。");
            else if (first.ClinicalV2Candidates.FirstOrDefault() is { MatchType: "ExactClinicalMatch" } exact)
            {
                // 外因占位字符并非可用于落码的数字细分，组合缺失也不能由全名自动补齐。
                if (exact.ClinicalCode.Contains('+'))
                    items.Add("索引仅有范围主码，国临全名另含星号表现，请核实主病因与表现关联后补充组合。");
                else if (exact.ClinicalCode.StartsWith(first.Category3Prefix + ".x", StringComparison.OrdinalIgnoreCase))
                    items.Add("国临全名含占位字符 x，未提供数字亚目，请核实外因所需补充信息。");
            }
        }
        foreach (var rc in redirectConflicts)
        {
            items.Add($"[转引语义冲突] 索引链 {rc.RedirectSource} 转引至 {rc.RedirectTargetPath}({rc.RedirectCode})，与一般路径 {rc.AlternativeCode}({string.Join(" / ", rc.AlternativePaths)}) 存在临床语义差异：{rc.SemanticConflict}，请结合临床实际核验。");
        }
        foreach (var g in groups.Where(x => x.DecisionStatus is not (CandidateDecisionStatus.RejectedByRule or CandidateDecisionStatus.PartialPathMatch)))
        {
            if (g.DecisionStatus == CandidateDecisionStatus.RulePending)
                items.Add($"[{g.SubcategoryCode}] 规则待核验：{string.Join("；", g.RuleValidation.Messages)}");
            if (g.DecisionStatus == CandidateDecisionStatus.ConditionalCandidate)
                items.Add($"[{g.SubcategoryCode}] 存在前提条件未确认：{string.Join("；", g.ConditionWarnings)}");
            if (g.SpecificityReview.Triggered)
                items.Add($"[{g.SubcategoryCode}] .9具体性复核：{g.SpecificityReview.Message}");
            if (g.DecisionStatus == CandidateDecisionStatus.SemanticConflict)
                items.Add($"[{g.SubcategoryCode}] 语义冲突告警：{string.Join("；", g.ConditionWarnings)}");
            foreach (var reviewNote in g.ValidatedPaths
                         .SelectMany(vp => vp.Messages)
                         .Where(m => m.StartsWith("RedirectConceptReview:", StringComparison.Ordinal))
                         .Distinct(StringComparer.Ordinal))
            {
                items.Add($"[{g.SubcategoryCode}] 转引概念核验：{reviewNote["RedirectConceptReview:".Length..].TrimStart()}");
            }
            foreach (var scopeNote in g.ValidatedPaths
                         .SelectMany(vp => vp.Messages)
                         .Where(m => m.StartsWith("SystemScopeReview:", StringComparison.Ordinal))
                         .Distinct(StringComparer.Ordinal))
            {
                items.Add($"[{g.SubcategoryCode}] 系统范围核验：{scopeNote["SystemScopeReview:".Length..].TrimStart()}");
            }
            foreach (var h in g.ExternalTableHints)
                items.Add($"[{g.SubcategoryCode}] {h}");
        }
        foreach (var amb in parse.Ambiguities)
            items.Add($"语义歧义提示：{amb}");
        foreach (var a in alerts)
        {
            // 单独星号只代表表现。与组合中的表现相同也不等于病因主码已获验证。
            if (a.SuggestedClinicalCode.EndsWith('*') && !a.SuggestedClinicalCode.Contains('+'))
                items.Add($"交叉印证的 {a.SuggestedClinicalCode} 仅为表现码，请另核病因主码。");
            items.Add($"交叉印证提示[{a.SuggestedClinicalCode}]: {a.Reason}");
        }
        if (finalUnmapped.Count > 0)
            items.Add($"存在未映射临床修饰词[{string.Join(",", finalUnmapped)}]，请人工核验是否影响编码细化。");
        return items.Distinct(StringComparer.Ordinal).ToList();
    }
}
