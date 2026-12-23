using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// 病原体粒度分层与索引树「特指的 NEC」节点语义统一助手。
/// 集中区分 Tier 0 泛称微生物大类（细菌/病毒/真菌/原虫）与 Tier 1 明确具体病原体，
/// 避免各层重复散落硬编码，同时守住「纯泛称不入 .8」「专属命中不入 .8」「专属兄弟优先」三条边界。
/// </summary>
internal static class PathogenSpecificityHelper
{
    private static readonly HashSet<string> GenericTaxonTerms = new(StringComparer.OrdinalIgnoreCase)
    {
        "细菌", "细菌性",
        "病毒", "病毒性",
        "真菌", "真菌性", "霉菌", "霉菌性",
        "原虫", "原虫性",
        "寄生虫", "寄生虫性",
        "病原体", "微生物"
    };

    private static readonly HashSet<string> SpecifiedNecNodeNames = new(StringComparer.Ordinal)
    {
        "特指的",
        "特指",
        "特指类型",
        "特指型",
        "特指的病原体",
        "特指病原体的",
        "特指病原体",
        "特指细菌性病原体"
    };

    private static readonly HashSet<string> ExplicitPathogenCueNodeNames = new(StringComparer.Ordinal)
    {
        "特指的病原体",
        "特指病原体的",
        "特指病原体",
        "特指细菌性病原体"
    };

    /// <summary>
    /// 判断解析实体是否属于 Tier 0 泛称微生物大类（如「细菌」「病毒」「真菌」「原虫」）。
    /// 注意：厌氧菌（PATH_ANAEROBE）及革兰阳性/阴性菌群返回 false，属于 Tier 1 明确具体病原体。
    /// </summary>
    public static bool IsGenericTaxonTerm(ParsedEntity entity)
    {
        if (entity.CanonicalConceptId == "PATH_BACTERIA")
            return true;

        return GenericTaxonTerms.Contains(entity.NormalizedValue) ||
               GenericTaxonTerms.Contains(entity.SurfaceText);
    }

    /// <summary>
    /// 提取诊断中所有非推断、正向断言的 Tier 1 明确具体病原体实体。
    /// 排除 BIOVAR_* 与 SEROGROUP_* 等附属分型标号实体。
    /// </summary>
    public static List<ParsedEntity> GetSpecificPathogens(DiagnosisParseResult parse)
    {
        return parse.Entities
            .Where(e =>
                e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Source != "semantic-inference" &&
                e.Dimension is "Pathogen" or "PathogenSubtype" &&
                !IsGenericTaxonTerm(e) &&
                !e.CanonicalConceptId.StartsWith("BIOVAR_", StringComparison.Ordinal) &&
                !e.CanonicalConceptId.StartsWith("SEROGROUP_", StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    /// 提取诊断中所有非推断、正向断言的 Tier 0 泛称微生物大类实体。
    /// </summary>
    public static List<ParsedEntity> GetGenericTaxonEntities(DiagnosisParseResult parse)
    {
        return parse.Entities
            .Where(e =>
                e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Source != "semantic-inference" &&
                e.Dimension is "Pathogen" or "PathogenSubtype" &&
                IsGenericTaxonTerm(e))
            .ToList();
    }

    /// <summary>
    /// 判断索引节点是否为纯泛称病原体大类节点（细菌/病毒/真菌/原虫），并返回其生物大类 TaxonClass。
    /// 排除专病分型节点（如「痢疾 → 细菌性 [A03.9]」）与逗号复合节点。
    /// </summary>
    public static string? ResolveGenericTaxonNodeClass(IndexNodeRuntime node)
    {
        // 「11051 感染」广义杂项兜底树下的泛称大类节点不参与具体病原体强行泛化承接，避免截胡全库专病倒排或误拉全身杂项词条
        if (node.ParentSourceId == 11051)
            return null;

        if (node.CleanNameZh is "细菌" or "细菌性")
        {
            if (node.ParentSourceId == 21647 || node.Codes.Any(c => c.Category3Prefix == "A03"))
                return null;
            return "Bacteria";
        }

        if (node.CleanNameZh is "病毒" or "病毒性")
            return "Virus";

        if (node.CleanNameZh is "真菌" or "真菌性" or "霉菌" or "霉菌性")
            return "Fungus";

        if (node.CleanNameZh is "原虫" or "原虫性" or "寄生虫" or "寄生虫性")
            return "Parasite";

        return null;
    }

    /// <summary>
    /// 判断索引节点是否为可用作病原体「特指 NEC」归类的目标节点。
    /// 明确排除「特指的临床表现」「特指部位」「特指的原因」等非病原体维度。
    /// </summary>
    public static bool IsPathogenSpecifiedNecNode(IndexNodeRuntime node)
        => node.HasNec && SpecifiedNecNodeNames.Contains(node.CleanNameZh);

    /// <summary>
    /// 判断「特指 NEC」节点在当前局部索引树语境下是否确属病原体分支（防止骨折/部位/临床表现等非感染树误入）。
    /// </summary>
    public static bool IsPathogenContextSpecifiedNecNode(
        IndexNodeRuntime node,
        IndexNodeRuntime? parentNode,
        IReadOnlyList<PathNodeStep> chain,
        IcdKnowledgeSnapshot snapshot)
    {
        // 「11051 感染」广义根不参与 UnlistedPathogenSpecifiedNec 归类
        if (chain.Count > 0 && chain[0].SourceId == 11051)
            return false;

        if (ExplicitPathogenCueNodeNames.Contains(node.CleanNameZh))
            return true;

        if (parentNode is not null)
        {
            if (ResolveGenericTaxonNodeClass(parentNode) is not null)
                return true;

            if (parentNode.CleanNameZh.Contains("细菌", StringComparison.Ordinal) ||
                parentNode.CleanNameZh.Contains("病毒", StringComparison.Ordinal) ||
                parentNode.CleanNameZh.Contains("真菌", StringComparison.Ordinal) ||
                parentNode.CleanNameZh.Contains("原虫", StringComparison.Ordinal) ||
                parentNode.CleanNameZh is "化脓性" or "脓毒性" or "生脓性" or "纤维蛋白脓性")
            {
                return true;
            }

            if (parentNode.CleanNameZh is "由于" or "传染性" or "特指的" or "新生儿")
            {
                var pathogenSiblingCount = snapshot.GetChildren(parentNode.SourceId).Count(sib =>
                    sib.SourceId != node.SourceId &&
                    (ResolveGenericTaxonNodeClass(sib) is not null ||
                     snapshot.GetSemanticTags(sib.SourceId).Any(t => t.TagCategory == "TaxonClass") ||
                     sib.CleanNameZh.EndsWith("菌", StringComparison.Ordinal) ||
                     sib.CleanNameZh.Contains("病毒", StringComparison.Ordinal) ||
                     sib.CleanNameZh.Contains("真菌", StringComparison.Ordinal) ||
                     sib.CleanNameZh.Contains("支原体", StringComparison.Ordinal) ||
                     sib.CleanNameZh.Contains("衣原体", StringComparison.Ordinal) ||
                     sib.CleanNameZh.Contains("立克次体", StringComparison.Ordinal) ||
                     sib.CleanNameZh.Contains("螺旋体", StringComparison.Ordinal)));
                if (pathogenSiblingCount >= 2)
                    return true;
            }
        }

        // 若该节点下挂泛称病原体大类子节点（如 9132 肺炎 → 9307 特指的 NEC → 9310 细菌 NEC / 9308 病毒 NEC）
        return snapshot.GetChildren(node.SourceId).Any(ch => ResolveGenericTaxonNodeClass(ch) is not null);
    }

    /// <summary>
    /// 解析「特指 NEC」节点及其父节点所限定的生物大类 TaxonClass（无大类限定时返回 null）。
    /// </summary>
    public static string? ResolveSpecifiedNecRequiredTaxon(IndexNodeRuntime node, IndexNodeRuntime? parentNode)
    {
        var self = ResolveTaxonFromText(node.CleanNameZh);
        if (self is not null)
            return self;

        if (parentNode is null)
            return null;

        return ResolveGenericTaxonNodeClass(parentNode) ?? ResolveTaxonFromText(parentNode.CleanNameZh);
    }

    private static string? ResolveTaxonFromText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        if (text.Contains("细菌", StringComparison.Ordinal))
            return "Bacteria";
        if (text.Contains("病毒", StringComparison.Ordinal))
            return "Virus";
        if (text.Contains("真菌", StringComparison.Ordinal) || text.Contains("霉菌", StringComparison.Ordinal))
            return "Fungus";
        if (text.Contains("原虫", StringComparison.Ordinal) || text.Contains("寄生虫", StringComparison.Ordinal))
            return "Parasite";

        return null;
    }

    /// <summary>
    /// 判定当前路径祖先链中是否已经有「非泛称、非 NEC 占位」的节点专属消费了具体病原体。
    /// 若返回 true（如「鼠伤寒沙门菌感染」命中了 11537 沙门菌，「布氏杆菌性葡萄膜炎」命中了布氏杆菌病），
    /// 说明病原体已被专属定位，绝不允许再借「特指的 NEC」推向 .8。
    /// </summary>
    public static bool HasSpecificPathogenMatchedInAncestors(
        IReadOnlyList<PathNodeStep> chain,
        IReadOnlyList<ParsedEntity> specificPathogens,
        IcdKnowledgeSnapshot snapshot)
    {
        if (specificPathogens.Count == 0 || chain.Count == 0)
            return false;

        foreach (var step in chain)
        {
            if (!snapshot.NodesBySourceId.TryGetValue(step.SourceId, out var rt))
                continue;

            if (rt.NodeType == IndexNodeType.RelationConnector)
                continue;
            if (ResolveGenericTaxonNodeClass(rt) is not null)
                continue;
            if (IsPathogenSpecifiedNecNode(rt) || rt.CleanNameZh is "特指的" or "特指")
                continue;
            // 「细菌性，新生儿」等“泛称大类+限定词”复合节点也不算具体菌种专属命中
            if (rt.CleanNameZh.StartsWith("细菌性，", StringComparison.Ordinal) ||
                rt.CleanNameZh.StartsWith("病毒性，", StringComparison.Ordinal) ||
                rt.CleanNameZh.StartsWith("真菌性，", StringComparison.Ordinal))
                continue;

            foreach (var sp in specificPathogens)
            {
                if (step.ConsumedTokens.Contains(sp.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
                    step.ConsumedTokens.Contains(sp.NormalizedValue, StringComparer.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (sp.NormalizedValue.Length >= 2 &&
                    rt.CleanNameZh.Contains(sp.NormalizedValue, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // 属级专病祖先节点匹配种级病原体（如 25732 念珠菌病 → 属名「念珠菌」被「热带白色念珠菌」EndsWith 包含）
                var nodeCore = rt.CleanNameZh.TrimEnd('病', '性', '的');
                if (nodeCore.Length >= 3 &&
                    ResolveGenericTaxonNodeClass(rt) is null &&
                    !nodeCore.Contains("革兰", StringComparison.Ordinal) &&
                    (nodeCore.EndsWith("菌", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("病毒", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("原虫", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("支原体", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("衣原体", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("螺旋体", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("立克次体", StringComparison.Ordinal) ||
                     nodeCore.EndsWith("阿米巴", StringComparison.Ordinal)) &&
                    sp.NormalizedValue.EndsWith(nodeCore, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 判断编码是否为泛化未特指上位码（.9 或部分无小数点上位大类码 A08.4 / A86 / B49 / B64）。
    /// </summary>
    public static bool IsGenericUnspecifiedUpperCode(string subcategoryCode)
        => subcategoryCode.EndsWith(".9", StringComparison.Ordinal) ||
           subcategoryCode is "A08.4" or "A86" or "B49" or "B64";
}
