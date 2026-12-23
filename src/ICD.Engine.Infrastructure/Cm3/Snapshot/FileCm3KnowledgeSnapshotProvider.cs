using System.Collections.Frozen;
using System.Collections.Immutable;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Infrastructure.Cm3.Snapshot;

/// <summary>
/// 文件级不可变 CM3 知识快照提供者：复用已验证的 Cm3IndexWorkbookLoader，
/// 将其适配为跨层只读 Cm3KnowledgeSnapshot（不写数据库，不修改旧加载器）。
/// </summary>
public sealed class FileCm3KnowledgeSnapshotProvider : ICm3KnowledgeSnapshotProvider
{
    private readonly Cm3KnowledgeSnapshot _snapshot;

    public FileCm3KnowledgeSnapshotProvider(string workbookPath)
    {
        if (string.IsNullOrWhiteSpace(workbookPath))
            throw new ArgumentException("CM3 索引工作簿路径不能为空。", nameof(workbookPath));

        var loaded = Cm3IndexWorkbookLoader.Load(workbookPath);
        if (!loaded.Report.StructurallyValid || loaded.Snapshot is null)
            throw new InvalidOperationException(
                $"CM3 索引工作簿结构校验未通过（结构错误数：{loaded.Report.Issues.Count(i => i.Severity == Cm3IssueSeverity.StructureError)}），拒绝构建快照。");

        _snapshot = Adapt(loaded.Snapshot, loaded.Report);
    }

    public FileCm3KnowledgeSnapshotProvider(Cm3IndexSnapshot sourceSnapshot, Cm3IndexReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(sourceSnapshot);
        _snapshot = Adapt(sourceSnapshot, report);
    }

    public Cm3KnowledgeSnapshot GetActiveSnapshot() => _snapshot;

    public static Cm3KnowledgeSnapshot Adapt(Cm3IndexSnapshot source, Cm3IndexReport? report = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        var version = new Cm3KnowledgeVersion(
            VersionId: $"CM3_INDEX:file:{source.Source.Sha256[..Math.Min(12, source.Source.Sha256.Length)]}",
            DatasetType: "CM3_INDEX",
            FileName: source.Source.FileName,
            Sha256: source.Source.Sha256,
            ByteLength: source.Source.ByteLength,
            SheetName: source.Source.SheetName);

        var ambiguousNodeIds = source.ReviewIssuesByNode
            .Where(kv => kv.Value.Any(i => i.Kind == Cm3IssueKind.AmbiguousPathCodes))
            .Select(kv => kv.Key)
            .ToFrozenSet();

        var nodesBuilder = new Dictionary<int, Cm3KnowledgeNode>(source.NodesById.Count);
        foreach (var (nodeId, node) in source.NodesById)
        {
            var issues = source.ReviewIssuesByNode.TryGetValue(nodeId, out var nodeIssues)
                ? nodeIssues
                : ImmutableArray<Cm3IndexIssue>.Empty;

            var qualityFlags = issues
                .Select(i => i.Kind.ToString())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToImmutableArray();

            var codeExpr = BuildCodeExpression(node, issues);
            var directives = node.Directives
                .Select((d, idx) => new Cm3KnowledgeDirective(
                    EdgeSeq: idx + 1,
                    Type: MapDirectiveType(d.Kind),
                    Column: d.Column,
                    RawText: d.RawText))
                .ToImmutableArray();

            nodesBuilder.Add(nodeId, new Cm3KnowledgeNode(
                NodeId: node.NodeId,
                ExcelRow: node.ExcelRow,
                ParentId: node.ParentId,
                Level: node.Level,
                RawChinese: node.RawChinese,
                RawEnglish: node.RawEnglish,
                IndexName: node.IndexName,
                PathSegment: node.PathSegment,
                OriginalPath: node.OriginalPath,
                CodeText: node.CodeText,
                LeadTermStatus: node.LeadTermStatus,
                CodeExpression: codeExpr,
                Directives: directives,
                QualityFlags: qualityFlags));
        }

        var termsBuilder = new Dictionary<string, ImmutableArray<Cm3KnowledgeTermHit>>(
            source.Terms.Count, StringComparer.Ordinal);
        foreach (var (term, hits) in source.Terms)
        {
            termsBuilder.Add(term, hits.Select(h => new Cm3KnowledgeTermHit(h.NodeId, h.RootId, h.AncestorPath)).ToImmutableArray());
        }

        return new Cm3KnowledgeSnapshot(
            version: version,
            nodesById: nodesBuilder.ToFrozenDictionary(),
            rootIds: source.RootIds,
            childrenByParentId: source.ChildrenByParentId,
            ancestorPathsByNode: source.AncestorPathsByNode,
            terms: termsBuilder.ToFrozenDictionary(StringComparer.Ordinal),
            ambiguousPathNodeIds: ambiguousNodeIds);
    }

    private static Cm3KnowledgeCodeExpression BuildCodeExpression(Cm3IndexNode node, ImmutableArray<Cm3IndexIssue> issues)
    {
        var hasConflict = issues.Any(i => i.Kind == Cm3IssueKind.CodeConflict);
        var hasRange = issues.Any(i => i.Kind == Cm3IssueKind.CodeRange);
        var hasCombination = issues.Any(i => i.Kind == Cm3IssueKind.CodeCombination);
        var hasInvalidSyntax = issues.Any(i => i.Kind == Cm3IssueKind.InvalidCodeSyntax);
        var hasColumnIncomplete = issues.Any(i => i.Kind == Cm3IssueKind.CodeColumnIncomplete);
        var hasMissingFromColumn = issues.Any(i => i.Kind == Cm3IssueKind.CodeMissingFromColumn);
        var hasSourceUnconfirmed = issues.Any(i => i.Kind == Cm3IssueKind.CodeSourceUnconfirmed);
        var hasNumericCell = issues.Any(i => i.Kind == Cm3IssueKind.NumericCodeCell);

        var code = node.Code;
        Cm3CodeExpressionType exprType;
        if (hasConflict)
            exprType = Cm3CodeExpressionType.Conflict;
        else if (hasRange)
            exprType = Cm3CodeExpressionType.Range;
        else if (hasCombination)
            exprType = Cm3CodeExpressionType.Combination;
        else if (hasInvalidSyntax)
            exprType = Cm3CodeExpressionType.InvalidSyntax;
        else if (code.Column.Form == Cm3CodeForm.Empty)
            exprType = hasMissingFromColumn ? Cm3CodeExpressionType.PendingReview : Cm3CodeExpressionType.Empty;
        else if (hasSourceUnconfirmed || hasNumericCell || hasColumnIncomplete)
            exprType = Cm3CodeExpressionType.PendingReview;
        else if (code.Column.Form == Cm3CodeForm.Single)
            exprType = Cm3CodeExpressionType.SingleCode;
        else
            exprType = Cm3CodeExpressionType.PendingReview;

        // 严格保护：仅干净的单码且无冲突/范围/非法/列不完整/来源未确认时才视为已核准。
        var isApproved = exprType == Cm3CodeExpressionType.SingleCode
                         && !hasConflict && !hasRange && !hasCombination
                         && !hasInvalidSyntax && !hasColumnIncomplete && !hasSourceUnconfirmed && !hasNumericCell;

        var tokens = !code.Column.Tokens.IsEmpty
            ? code.Column.Tokens
            : !code.Chinese.Tokens.IsEmpty
                ? code.Chinese.Tokens
                : code.English.Tokens;

        return new Cm3KnowledgeCodeExpression(
            ExpressionType: exprType,
            RawCodeColumn: node.CodeText,
            ChineseExpression: code.Chinese.Expression,
            EnglishExpression: code.English.Expression,
            CodeTokens: tokens,
            IsApproved: isApproved,
            HasColumnConflict: hasConflict,
            IsColumnIncomplete: hasColumnIncomplete);
    }

    private static Cm3DirectiveType MapDirectiveType(Cm3DirectiveKind kind) => kind switch
    {
        Cm3DirectiveKind.See => Cm3DirectiveType.See,
        Cm3DirectiveKind.SeeAlso => Cm3DirectiveType.SeeAlso,
        Cm3DirectiveKind.OmitCode => Cm3DirectiveType.OmitCode,
        Cm3DirectiveKind.CodeAlso => Cm3DirectiveType.CodeAlso,
        Cm3DirectiveKind.Subcategory => Cm3DirectiveType.Subcategory,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知 CM3 指引类型。")
    };
}
