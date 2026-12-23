using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Matching.Cm3.ReferralGraph;

namespace ICD.Engine.Matching.Cm3.CodeExpression;

/// <summary>节点编码表达式评估结论。</summary>
public sealed record Cm3NodeCodeAssessment(
    bool HasCodeExpression,
    string CodeExpression,
    Cm3CodeExpressionType ExpressionType,
    bool IsApprovedForExactMatch,
    IReadOnlyList<string> ReviewReasons);

/// <summary>
/// 特殊编码表达式与数据质量保护器（V1.0 §6.5）：
/// - 原始文本表达式整体保留，绝不按 ICD-10 字母/三位类目截断；
/// - 组合表达式（如 43.7[45.51][45.91]）作为原子整体输出，不拆为互斥候选；
/// - 范围码、原文/码列冲突、同路径异码、非法语法、亚目指引、列不完整均禁止判为 ExactMatch。
/// </summary>
public static class Cm3CodeExpressionEvaluator
{
    public static Cm3NodeCodeAssessment Evaluate(
        Cm3KnowledgeNode node,
        Cm3KnowledgeSnapshot snapshot,
        Cm3ReferralGraph referralGraph)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(referralGraph);

        var expr = node.CodeExpression;
        var reasons = new List<string>();

        // 优先保留完整组合/范围原文表达式（避免 E 列截断或为空时丢失有序组合表达）
        string displayExpression;
        if (expr.ExpressionType == Cm3CodeExpressionType.Combination)
        {
            displayExpression = !string.IsNullOrWhiteSpace(expr.ChineseExpression)
                ? expr.ChineseExpression
                : !string.IsNullOrWhiteSpace(expr.EnglishExpression)
                    ? expr.EnglishExpression
                    : expr.RawCodeColumn;
        }
        else if (expr.ExpressionType == Cm3CodeExpressionType.Range)
        {
            displayExpression = !string.IsNullOrWhiteSpace(expr.ChineseExpression)
                ? expr.ChineseExpression
                : !string.IsNullOrWhiteSpace(expr.EnglishExpression)
                    ? expr.EnglishExpression
                    : expr.RawCodeColumn;
        }
        else if (!string.IsNullOrWhiteSpace(expr.RawCodeColumn))
        {
            displayExpression = expr.RawCodeColumn.Trim();
        }
        else if (expr.ExpressionType == Cm3CodeExpressionType.PendingReview &&
                 (!string.IsNullOrWhiteSpace(expr.ChineseExpression) || !string.IsNullOrWhiteSpace(expr.EnglishExpression)))
        {
            // E 列为空但原文含数字表达：若该节点同时是 See/SeeAlso 指引，数字可能是指引目标而非本节点赋码
            var hasReferral = referralGraph.GetEdges(node.NodeId).Length > 0;
            if (hasReferral)
                return new Cm3NodeCodeAssessment(false, string.Empty, Cm3CodeExpressionType.Empty, false, Array.Empty<string>());

            displayExpression = !string.IsNullOrWhiteSpace(expr.ChineseExpression)
                ? expr.ChineseExpression
                : expr.EnglishExpression;
        }
        else
        {
            return new Cm3NodeCodeAssessment(false, string.Empty, Cm3CodeExpressionType.Empty, false, Array.Empty<string>());
        }

        if (string.IsNullOrWhiteSpace(displayExpression))
            return new Cm3NodeCodeAssessment(false, string.Empty, Cm3CodeExpressionType.Empty, false, Array.Empty<string>());

        var approved = expr.IsApproved;

        if (expr.ExpressionType == Cm3CodeExpressionType.Range)
        {
            approved = false;
            reasons.Add("CodeRangeUnapproved:范围编码表达式禁止自动确定单码");
        }
        else if (expr.ExpressionType == Cm3CodeExpressionType.Combination)
        {
            // 组合表达式保留原子整体输出；未人工核准时禁止直接 ExactMatch
            approved = false;
            reasons.Add("CodeCombinationAtomic:组合编码表达式作为原子整体保留，需复核确认");
        }
        else if (expr.ExpressionType == Cm3CodeExpressionType.Conflict || expr.HasColumnConflict)
        {
            approved = false;
            reasons.Add("CodeConflict:原文与编码列不一致，禁止静默选码");
        }
        else if (expr.ExpressionType == Cm3CodeExpressionType.InvalidSyntax)
        {
            approved = false;
            reasons.Add("InvalidCodeSyntax:非标准单码语法，需人工复核");
        }
        else if (expr.ExpressionType == Cm3CodeExpressionType.PendingReview)
        {
            approved = false;
            reasons.Add("CodePendingReview:编码列存在来源未确认或缺失异常，需复核");
        }

        if (expr.IsColumnIncomplete)
        {
            approved = false;
            reasons.Add("CodeColumnIncomplete:E 列仅保留单码而原文含范围/组合表达");
        }

        if (snapshot.AmbiguousPathNodeIds.Contains(node.NodeId))
        {
            approved = false;
            reasons.Add("AmbiguousPathCodes:存在同中文路径不同编码节点，需结合英文描述与原文复核");
        }

        if (referralGraph.HasSubcategoryDirective(node.NodeId))
        {
            approved = false;
            reasons.Add("SubcategoryReviewRequired:索引指示查阅亚目/分类表，首版不自动补全亚目细码");
        }

        return new Cm3NodeCodeAssessment(
            HasCodeExpression: true,
            CodeExpression: displayExpression,
            ExpressionType: expr.ExpressionType,
            IsApprovedForExactMatch: approved,
            ReviewReasons: reasons);
    }
}
