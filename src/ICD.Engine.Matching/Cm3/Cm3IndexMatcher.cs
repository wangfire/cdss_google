using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Matching.Cm3.OmitCode;
using ICD.Engine.Matching.Cm3.Recall;
using ICD.Engine.Matching.Cm3.ReferralGraph;
using ICD.Engine.Matching.Cm3.ResultGrading;
using ICD.Engine.Matching.Cm3.TreeTraversal;
using Microsoft.Extensions.Options;

namespace ICD.Engine.Matching.Cm3;

/// <summary>
/// 纯通用确定性 CM3 索引推理引擎（V1.0 §6 / §8.2）：
/// 串联多源主导词召回、全量转引图、父链验证、OmitCode 例外、特殊码形保护与四级定级；
/// 首版只输出 CM3 原始索引编码，预留分类表与国临 3.0 扩展插槽（V1 为空实现）。
/// </summary>
public sealed class Cm3IndexMatcher : ICm3IndexMatcher
{
    private readonly Cm3Options _options;
    private readonly ICm3TerminologyAliasStore? _aliasStore;
    private readonly Cm3LeadTermRecaller _recaller;
    private readonly Cm3IndexTreeTraverser _traverser;
    private readonly ICm3TabularRuleValidator _tabularRuleValidator;
    private readonly ICm3ClinicalCodeDrillDownService _clinicalDrillDown;

    public Cm3IndexMatcher(
        IOptions<Cm3Options>? options = null,
        ICm3TerminologyAliasStore? aliasStore = null,
        ICm3TabularRuleValidator? tabularRuleValidator = null,
        ICm3ClinicalCodeDrillDownService? clinicalDrillDown = null)
    {
        _options = options?.Value ?? new Cm3Options();
        _aliasStore = aliasStore;
        _recaller = new Cm3LeadTermRecaller(aliasStore);
        _traverser = new Cm3IndexTreeTraverser();
        _tabularRuleValidator = tabularRuleValidator ?? new NullCm3TabularRuleValidator();
        _clinicalDrillDown = clinicalDrillDown ?? new NullCm3ClinicalCodeDrillDownService();
    }

    public Task<Cm3MatchResult> MatchAsync(Cm3IndexMatchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        // 1. 仅使用已通过原文校验的证据参与确定性推理；未验证/拒收证据一律屏蔽
        var usableEvidences = request.VerifiedEvidences
            .Where(e => e.FactId == request.Fact.FactId &&
                        e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
            .ToArray();

        // 2. 非本次已实施事实、主手术常规组成步骤（ComponentStep）或同场常规非编码步骤护栏直接拦截，不独立出码
        var routineGuardReason = TryClassifyNonCodableRoutineStep(request.Fact, request.CoPerformedSessionFacts, usableEvidences);
        if (request.Fact.ExecutionStatus is Cm3ExecutionStatus.NotPerformed or Cm3ExecutionStatus.Planned
            or Cm3ExecutionStatus.Historical or Cm3ExecutionStatus.Superseded ||
            request.Fact.Independence == Cm3Independence.ComponentStep ||
            routineGuardReason is not null)
        {
            var emptyTraversal = new Cm3TraversalOutput(
                true, null, 0, 0, 0,
                Array.Empty<Cm3CodedPathHit>(),
                Array.Empty<Cm3PathEvidence>(),
                Array.Empty<Cm3OmitCodeHit>(),
                Array.Empty<Cm3ReferralEdge>());
            var nonPerformed = Cm3ResultGrader.Grade(
                request.Fact, request.Snapshot, emptyTraversal,
                new Cm3OmitCodeDecision(false, Array.Empty<Cm3PathEvidence>(), Array.Empty<string>()),
                _options, request.AiDegraded, request.DegradeReason,
                routineGuardReason);
            return Task.FromResult(nonPerformed);
        }

        // 3. 获取或构建当前不可变快照的全量转引有向图
        var referralGraph = Cm3ReferralGraphBuilder.GetOrBuild(request.Snapshot);

        // 4. 多源主导词与真实节点召回（含版本化词证库与受控闭集对齐校验）
        var recallEntries = _recaller.Recall(request.Fact, usableEvidences, request.Snapshot, request.ClosedSetAlignment);

        // 5. 全父链验证、转引遍历、同场伴随归并与预算截断监控
        var traversal = _traverser.Traverse(
            request.Fact, usableEvidences, request.Snapshot, referralGraph, recallEntries, _options,
            request.CoPerformedSessionFacts, _aliasStore);

        // 6. OmitCode 下级例外优先判定
        var omitDecision = Cm3OmitCodeEvaluator.Evaluate(
            request.Fact,
            traversal.OmitHits,
            traversal.CodedHits.Select(c => c.PathEvidence).ToArray());

        // 7. 四级定级与置信度分离（V1 插槽 _tabularRuleValidator / _clinicalDrillDown 保持关闭）
        _ = _tabularRuleValidator.IsEnabled;
        _ = _clinicalDrillDown.IsEnabled;

        var result = Cm3ResultGrader.Grade(
            request.Fact,
            request.Snapshot,
            traversal,
            omitDecision,
            _options,
            request.AiDegraded,
            request.DegradeReason);

        return Task.FromResult(result);
    }

    /// <summary>向 M1c 闭集词表对齐提供当前快照中真实存在的候选主导词闭集。</summary>
    public IReadOnlyList<Cm3ClosedSetRecallItem> GetClosedSetCandidates(
        Cm3OperationFact fact,
        Cm3KnowledgeSnapshot snapshot,
        int limit = 25) =>
        _recaller.GetClosedSetCandidates(fact, snapshot, limit);

    /// <summary>
    /// 纯通用同场常规非编码步骤护栏（绝不针对单一器官或病例硬编码）：
    /// - 仅标本送病理检查（V1.0 §4.2 红线）一律不独立出码；
    /// - 同场存在已实施 Independent 主手术时，拦截常规切口/皮肤逐层关闭缝合、常规创面核查/电凝止血，
    ///   以及同一主切除靶器官的固有血管结扎、创面缝合、局部显露/亚叶分解步骤；
    /// - 严格放行引流放置（引流管/引流片/乳胶片）、腹腔冲洗、粘连松解、活检、修补、吻合、造口、移植等潜在独立操作。
    /// </summary>
    internal static string? TryClassifyNonCodableRoutineStep(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3OperationFact>? coPerformedSessionFacts,
        IReadOnlyList<Cm3OperationEvidence>? usableEvidences = null)
    {
        var actionRaw = fact.Action.Raw?.Trim() ?? string.Empty;
        var actionNorm = fact.Action.Normalized?.Trim() ?? string.Empty;
        var targetCombined = $"{fact.Target?.Raw} {fact.AnatomicalSite} {fact.Subsite} {fact.AnatomicalLayer}".Trim();
        var fullCue = $"{actionRaw} {actionNorm} {targetCombined}".Trim();

        // 1. 无条件非编码准备/送检步骤（消毒/铺巾/摆体位、仅标本送病理检查）-> 绝不独立编码
        var isPrepStep =
            actionRaw.Contains("消毒", StringComparison.Ordinal) ||
            actionRaw.Contains("铺巾", StringComparison.Ordinal) ||
            actionRaw.Contains("体位", StringComparison.Ordinal) ||
            actionNorm.Contains("Disinfection", StringComparison.OrdinalIgnoreCase) ||
            actionNorm.Contains("Draping", StringComparison.OrdinalIgnoreCase);
        if (isPrepStep)
            return "NonCodableRoutineStep:常规术前消毒/铺巾/体位准备步骤，不属于 CM3 手术编码";

        var isPathologySubmission =
            (actionRaw.Contains("送检", StringComparison.Ordinal) ||
             actionRaw.Contains("送病理", StringComparison.Ordinal) ||
             actionRaw.Contains("病理检查", StringComparison.Ordinal) ||
             fullCue.Contains("送病理检查", StringComparison.Ordinal) ||
             fullCue.Contains("标本送检", StringComparison.Ordinal) ||
             actionNorm.Contains("Pathology", StringComparison.OrdinalIgnoreCase)) &&
            !actionRaw.Contains("活检", StringComparison.Ordinal) &&
            !actionRaw.Contains("活组织检查", StringComparison.Ordinal) &&
            !actionRaw.Contains("穿刺", StringComparison.Ordinal) &&
            !actionRaw.Contains("切除", StringComparison.Ordinal) &&
            !actionNorm.Contains("Biopsy", StringComparison.OrdinalIgnoreCase);
        if (isPathologySubmission)
            return "NonCodableRoutineStep:仅标本送病理检查不属于独立手术或活检操作，不单独编码";

        // 以下同场护栏仅在同场次存在其他已实施 Independent 主手术时生效
        if (coPerformedSessionFacts is null || coPerformedSessionFacts.Count == 0)
            return null;

        var primaryOps = coPerformedSessionFacts
            .Where(o => o.Independence == Cm3Independence.Independent &&
                        o.ExecutionStatus is Cm3ExecutionStatus.Performed
                            or Cm3ExecutionStatus.PartiallyPerformed
                            or Cm3ExecutionStatus.AbortedAfterPartial)
            .ToArray();
        if (primaryOps.Length == 0)
            return null;

        // 1b. 同场存在主手术时：标题提及“神经/血管探查术”但已验证原文中仅有标题句或显露/保留描述，无独立神经/血管切开、松解、吻合、修补或重建操作证据
        // 严禁误沿 #14271 探查术―另见 切开术 推出神经切开(04.04)或血管切开(38.03)
        var isNeuroVascularExplore =
            (actionRaw.Contains("探查", StringComparison.Ordinal) ||
             actionNorm.Contains("Exploration", StringComparison.OrdinalIgnoreCase)) &&
            (targetCombined.Contains("神经", StringComparison.Ordinal) ||
             targetCombined.Contains("血管", StringComparison.Ordinal) ||
             targetCombined.Contains("脉管", StringComparison.Ordinal) ||
             (fact.SourceTitleText?.Contains("神经", StringComparison.Ordinal) ?? false) ||
             (fact.SourceTitleText?.Contains("血管", StringComparison.Ordinal) ?? false));

        if (isNeuroVascularExplore)
        {
            var evs = usableEvidences ?? Array.Empty<Cm3OperationEvidence>();
            var hasSubstantiveNeuroVascularAction = evs.Any(e =>
                !IsTitleOnlyQuote(e.Quote, e.SourceSection, fact.SourceTitleText) &&
                (e.Quote.Contains("神经切开", StringComparison.Ordinal) ||
                 e.Quote.Contains("切开神经", StringComparison.Ordinal) ||
                 e.Quote.Contains("松解", StringComparison.Ordinal) ||
                 e.Quote.Contains("吻合", StringComparison.Ordinal) ||
                 e.Quote.Contains("修补", StringComparison.Ordinal) ||
                 e.Quote.Contains("修复", StringComparison.Ordinal) ||
                 e.Quote.Contains("重建", StringComparison.Ordinal) ||
                 e.Quote.Contains("移植", StringComparison.Ordinal) ||
                 e.Quote.Contains("搭桥", StringComparison.Ordinal) ||
                 e.Quote.Contains("取栓", StringComparison.Ordinal) ||
                 e.Quote.Contains("血管切开", StringComparison.Ordinal) ||
                 e.Quote.Contains("切开血管", StringComparison.Ordinal)));

            if (!hasSubstantiveNeuroVascularAction)
            {
                return "TitleBodyDiscrepancy:标题提及神经/血管探查，但同场主手术正文仅见解剖显露与保护（无独立神经切开/松解/修补或血管切开/重建证据），暂不单独编码";
            }
        }

        // 严格保护可能具有独立或待核实编码意义的操作（引流、冲洗、松解、活检、修补、吻合、造口、移植、植入、插入、固定植入物、置换、支架、探查）
        if (IsProtectedPotentiallyCodableAction(actionRaw, actionNorm, fact.DeviceOrMaterial))
            return null;

        // 仅拦截 AuxiliaryStep 或无手术标题的正文细化步骤（带独立 SourceTitleText 的独立主手术绝不误拦）
        var isSubordinateStep = fact.Independence == Cm3Independence.AuxiliaryStep ||
                                string.IsNullOrWhiteSpace(fact.SourceTitleText);
        if (!isSubordinateStep)
            return null;

        // 2. 常规手术切口/皮肤/头皮/皮下/逐层组织关闭缝合
        var isSutureAction = actionRaw.Contains("缝合", StringComparison.Ordinal) ||
                             actionRaw.Contains("关闭", StringComparison.Ordinal) ||
                             actionNorm.Contains("Suture", StringComparison.OrdinalIgnoreCase) ||
                             actionNorm.Contains("Closure", StringComparison.OrdinalIgnoreCase);
        if (isSutureAction && IsRoutineClosureTarget(targetCombined))
            return "SubsumedRoutineStep:同场主手术的常规手术切口/皮肤组织关闭缝合，不单独编码";

        // 3. 常规创面核查/止血/显露/硬脑膜悬吊/常规开颅骨窗入路/单纯骨瓣复位步骤（非诊断性探查/活检/植入固定）
        var isRoutineInspectOrExpose =
            ((actionRaw.Contains("检查", StringComparison.Ordinal) ||
              actionRaw.Contains("止血", StringComparison.Ordinal) ||
              actionRaw.Contains("电凝", StringComparison.Ordinal) ||
              actionRaw.Contains("贴敷", StringComparison.Ordinal) ||
              actionNorm.Contains("Inspection", StringComparison.OrdinalIgnoreCase) ||
              actionNorm.Contains("Hemostasis", StringComparison.OrdinalIgnoreCase)) &&
             (targetCombined.Contains("创面", StringComparison.Ordinal) ||
              targetCombined.Contains("术野", StringComparison.Ordinal) ||
              targetCombined.Contains("术区", StringComparison.Ordinal) ||
              targetCombined.Contains("出血", StringComparison.Ordinal) ||
              targetCombined.Contains("残端", StringComparison.Ordinal) ||
              targetCombined.Contains("血肿腔", StringComparison.Ordinal))) ||
            actionRaw.Contains("显露", StringComparison.Ordinal) ||
            actionRaw.Contains("游离皮瓣", StringComparison.Ordinal) ||
            actionRaw.Contains("悬吊", StringComparison.Ordinal) ||
            (actionRaw.Contains("复位", StringComparison.Ordinal) && targetCombined.Contains("骨瓣", StringComparison.Ordinal)) ||
            ((actionRaw.Contains("切开", StringComparison.Ordinal) ||
              actionRaw.Contains("钻孔", StringComparison.Ordinal) ||
              actionRaw.Contains("铣切", StringComparison.Ordinal) ||
              (actionRaw.Contains("分离", StringComparison.Ordinal) && !targetCombined.Contains("粘连", StringComparison.Ordinal))) &&
             (targetCombined.Contains("皮肤", StringComparison.Ordinal) ||
              targetCombined.Contains("头皮", StringComparison.Ordinal) ||
              targetCombined.Contains("皮下", StringComparison.Ordinal) ||
              targetCombined.Contains("皮瓣", StringComparison.Ordinal) ||
              targetCombined.Contains("筋膜", StringComparison.Ordinal) ||
              targetCombined.Contains("肌群", StringComparison.Ordinal) ||
              targetCombined.Contains("肌肉", StringComparison.Ordinal) ||
              targetCombined.Contains("颈阔肌", StringComparison.Ordinal) ||
              targetCombined.Contains("骨窗", StringComparison.Ordinal) ||
              (targetCombined.Contains("颅骨", StringComparison.Ordinal) && fact.Independence == Cm3Independence.AuxiliaryStep)));
        if (isRoutineInspectOrExpose)
            return "SubsumedRoutineStep:同场主手术的常规入路显露/悬吊/创面止血或骨瓣复位步骤，不单独编码";

        // 4. 同一主切除靶器官的固有组成步骤（血管离断结扎、创面/腺体缝合、同器官局部亚叶/峡部分解处理）
        foreach (var primary in primaryOps)
        {
            if (!IsExcisionLikeAction(primary.Action.Raw, primary.Action.Normalized))
                continue;

            var primaryOrgan = ExtractCoreOrgan(primary.Target?.Raw ?? primary.AnatomicalSite);
            if (string.IsNullOrEmpty(primaryOrgan))
                continue;

            var sameOrganOrWound =
                targetCombined.Contains(primaryOrgan, StringComparison.Ordinal) ||
                targetCombined.Contains("创面", StringComparison.Ordinal) ||
                targetCombined.Contains("残端", StringComparison.Ordinal) ||
                targetCombined.Contains("断端", StringComparison.Ordinal) ||
                targetCombined.Contains("系膜", StringComparison.Ordinal) ||
                targetCombined.Contains("峡", StringComparison.Ordinal) ||
                targetCombined.Contains("锥体叶", StringComparison.Ordinal) ||
                targetCombined.Contains("椎体叶", StringComparison.Ordinal);

            if (!sameOrganOrWound)
                continue;

            // 4a. 同靶器官血管离断/结扎、峡部/系膜切断
            var isLigationOrDivision =
                actionRaw.Contains("结扎", StringComparison.Ordinal) ||
                actionRaw.Contains("离断", StringComparison.Ordinal) ||
                actionRaw.Contains("切断", StringComparison.Ordinal) ||
                actionNorm.Contains("Ligation", StringComparison.OrdinalIgnoreCase) ||
                actionNorm.Contains("Division", StringComparison.OrdinalIgnoreCase);
            if (isLigationOrDivision &&
                (targetCombined.Contains("血管", StringComparison.Ordinal) ||
                 targetCombined.Contains("动脉", StringComparison.Ordinal) ||
                 targetCombined.Contains("静脉", StringComparison.Ordinal) ||
                 targetCombined.Contains("断端", StringComparison.Ordinal) ||
                 targetCombined.Contains("残端", StringComparison.Ordinal) ||
                 targetCombined.Contains("系膜", StringComparison.Ordinal) ||
                 targetCombined.Contains("峡", StringComparison.Ordinal) ||
                 targetCombined.Contains(primaryOrgan, StringComparison.Ordinal)))
            {
                return $"SubsumedRoutineStep:属于同场主切除术（{primaryOrgan}）过程中的固有血管/组织处理步骤，归并主手术不单独编码";
            }

            // 4b. 同靶器官创面/残端常规缝合
            if (isSutureAction)
                return $"SubsumedRoutineStep:属于同场主切除术（{primaryOrgan}）后的常规创面/残端缝合步骤，归并主手术不单独编码";

            // 4c. 主切除术已覆盖同一靶器官时，被标为 AuxiliaryStep 的同器官亚叶/残端/附属叶分解切除不再单独叠加编码
            if (fact.Independence == Cm3Independence.AuxiliaryStep &&
                IsExcisionLikeAction(actionRaw, actionNorm) &&
                (targetCombined.Contains(primaryOrgan, StringComparison.Ordinal) ||
                 targetCombined.Contains("锥体叶", StringComparison.Ordinal) ||
                 targetCombined.Contains("椎体叶", StringComparison.Ordinal) ||
                 targetCombined.Contains("峡", StringComparison.Ordinal)))
            {
                return $"SubsumedRoutineStep:属于同场主切除术（{primaryOrgan}）范围内的组成切除步骤，归并主手术不单独编码";
            }
        }

        return null;
    }

    private static bool IsTitleOnlyQuote(string quote, string sourceSection, string? sourceTitleText)
    {
        if (string.IsNullOrWhiteSpace(quote)) return true;
        if (sourceSection.Contains("手术名称", StringComparison.Ordinal) ||
            sourceSection.Contains("拟行手术", StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrWhiteSpace(sourceTitleText) &&
            (string.Equals(quote.Trim(), sourceTitleText.Trim(), StringComparison.Ordinal) ||
             quote.Contains(sourceTitleText.Trim(), StringComparison.Ordinal)))
            return true;
        // 仅在总述句中复述术式名称（如“确诊为XX，行XX术+XX神经血管探查术”）而未描述具体神经/血管操作动作
        if ((quote.Contains("行", StringComparison.Ordinal) || quote.Contains("拟行", StringComparison.Ordinal)) &&
            quote.Contains("探查术", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool IsProtectedPotentiallyCodableAction(string actionRaw, string actionNorm, IReadOnlyList<string> devices)
    {
        string[] protectedZh = ["引流", "置管", "冲洗", "灌洗", "松解", "活检", "活组织检查", "修补", "吻合", "造口", "移植", "植入", "插入", "置换", "支架", "穿刺", "探查", "镜检", "取石", "扩张"];
        string[] protectedEn = ["Drainage", "Irrigation", "Lysis", "Biopsy", "Repair", "Anastomosis", "Ostomy", "Transplant", "Implant", "Insertion", "Replacement", "Stent", "Exploration"];
        if (protectedZh.Any(k => actionRaw.Contains(k, StringComparison.Ordinal)) ||
            protectedEn.Any(k => actionNorm.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return true;

        // 涉及接骨板/金属板/钛板/补片/假体等植入物固定操作受保护，交由索引树核验
        if (actionRaw.Contains("固定", StringComparison.Ordinal) &&
            devices.Any(d => d.Contains("接骨板", StringComparison.Ordinal) ||
                             d.Contains("金属板", StringComparison.Ordinal) ||
                             d.Contains("钛板", StringComparison.Ordinal) ||
                             d.Contains("钢板", StringComparison.Ordinal) ||
                             d.Contains("补片", StringComparison.Ordinal) ||
                             d.Contains("假体", StringComparison.Ordinal) ||
                             d.Contains("螺钉", StringComparison.Ordinal)))
            return true;

        return false;
    }

    private static bool IsRoutineClosureTarget(string targetCombined)
    {
        if (string.IsNullOrWhiteSpace(targetCombined)) return false;
        string[] closureCues = ["皮肤", "头皮", "皮内", "皮下", "切口", "逐层", "筋膜", "肌群", "组织", "伤口"];
        string[] vitalOrgans = ["胃", "肠", "肝", "胆", "胰", "脾", "肾", "肺", "心", "膀胱", "子宫", "卵巢", "神经", "肌腱", "韧带", "血管", "动脉", "静脉", "食管", "气管", "膈", "硬脑膜", "脑膜"];
        return closureCues.Any(c => targetCombined.Contains(c, StringComparison.Ordinal)) &&
               !vitalOrgans.Any(o => targetCombined.Contains(o, StringComparison.Ordinal));
    }

    private static bool IsExcisionLikeAction(string? actionRaw, string? actionNorm)
    {
        var zh = actionRaw ?? string.Empty;
        var en = actionNorm ?? string.Empty;
        return zh.Contains("切除", StringComparison.Ordinal) ||
               zh.Contains("摘除", StringComparison.Ordinal) ||
               en.Contains("ectomy", StringComparison.OrdinalIgnoreCase) ||
               en.Contains("Excision", StringComparison.OrdinalIgnoreCase) ||
               en.Contains("Resection", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractCoreOrgan(string? site)
    {
        if (string.IsNullOrWhiteSpace(site)) return string.Empty;
        var s = site.Trim();
        string[] prefixes = ["双侧", "两侧", "左侧", "右侧", "单侧", "患侧", "对侧", "同侧"];
        foreach (var p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.Ordinal) && s.Length > p.Length)
                s = s[p.Length..].Trim();
        }
        string[] suffixes = ["创面", "残端", "组织", "腺体", "大部", "部分", "病灶", "肿物", "肿瘤"];
        foreach (var suf in suffixes)
        {
            if (s.EndsWith(suf, StringComparison.Ordinal) && s.Length > suf.Length)
                s = s[..^suf.Length].Trim();
        }
        return s.Length >= 1 ? s : string.Empty;
    }
}
