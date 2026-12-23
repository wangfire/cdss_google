using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Matching.Cm3.OmitCode;

/// <summary>遍历阶段收集到的 OmitCode 节点命中记录。</summary>
public sealed record Cm3OmitCodeHit(
    int OmitNodeId,
    int ExcelRow,
    Cm3PathEvidence PathEvidence,
    bool HasSatisfiedCodedDescendant);

/// <summary>OmitCode 判定结果。</summary>
public sealed record Cm3OmitCodeDecision(
    bool ShouldOmit,
    IReadOnlyList<Cm3PathEvidence> OmittedPaths,
    IReadOnlyList<string> ReviewReasons);

/// <summary>
/// OmitCode 下级例外判定器（V1.0 §6.4）：
/// - 遇到 OmitCode 节点绝不直接剪枝；
/// - 先检查其下级是否存在更具体且证据充分的带码分支（如第 10931–10932 行“同时伴置换”）；
/// - 仅当无适用带码下级，且事实确属入路/辅助步骤或完整匹配省略节点时，标记 OmittedByIndexRule。
/// </summary>
public static class Cm3OmitCodeEvaluator
{
    public static Cm3OmitCodeDecision Evaluate(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3OmitCodeHit> omitHits,
        IReadOnlyList<Cm3PathEvidence> completeCodedPaths)
    {
        ArgumentNullException.ThrowIfNull(fact);

        if (omitHits.Count == 0)
            return new Cm3OmitCodeDecision(false, Array.Empty<Cm3PathEvidence>(), Array.Empty<string>());

        var reasons = new List<string>();
        var activeOmitPaths = new List<Cm3PathEvidence>();

        foreach (var hit in omitHits)
        {
            // 检查是否已有该省略节点下的更具体带码后代命中
            var hasCodedDescendant = hit.HasSatisfiedCodedDescendant || completeCodedPaths.Any(p =>
                p.SourceNodeIds.Contains(hit.OmitNodeId) &&
                p.SourceNodeIds[^1] != hit.OmitNodeId &&
                p.MissingConditions.Count == 0);

            if (hasCodedDescendant)
            {
                reasons.Add($"OmitCodeDescendantException:节点 {hit.OmitNodeId}(行{hit.ExcelRow})存在更具体的带码下级分支，按具体分支优先评估");
                continue;
            }

            // 省略路径本身必须满足所有必要前提才可触发省略指示
            if (hit.PathEvidence.MissingConditions.Count == 0)
            {
                activeOmitPaths.Add(hit.PathEvidence);
            }
        }

        if (activeOmitPaths.Count == 0)
            return new Cm3OmitCodeDecision(false, Array.Empty<Cm3PathEvidence>(), reasons);

        // 若另有不经过该省略节点的其他完整有效编码路径，不贸然整体省略，转人工核实争议
        var nonOmitCodedPaths = completeCodedPaths.Where(p =>
            p.MissingConditions.Count == 0 &&
            !activeOmitPaths.Any(om => om.SourceNodeIds.SequenceEqual(p.SourceNodeIds))).ToArray();

        if (nonOmitCodedPaths.Length > 0)
        {
            reasons.Add("OmitCodeConflictWithCodedBranch:同时存在省略编码分支与其他完整带码分支，需人工复核");
            return new Cm3OmitCodeDecision(false, activeOmitPaths, reasons);
        }

        // 独立性明确为辅助/组成步骤，或省略分支本身完整命中且无任何带码下级例外
        var isAuxiliaryOrStep = fact.Independence is Cm3Independence.AuxiliaryStep or Cm3Independence.ComponentStep;
        if (isAuxiliaryOrStep || activeOmitPaths.Count > 0)
        {
            reasons.Add("OmittedByIndexRule:命中索引省略编码指示且无适用带码下级例外");
            return new Cm3OmitCodeDecision(true, activeOmitPaths, reasons);
        }

        return new Cm3OmitCodeDecision(false, activeOmitPaths, reasons);
    }
}
