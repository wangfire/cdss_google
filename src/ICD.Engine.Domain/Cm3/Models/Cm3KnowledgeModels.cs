using System.Collections.Frozen;
using System.Collections.Immutable;

namespace ICD.Engine.Domain.Cm3.Models;

/// <summary>CM3 知识快照版本元数据。</summary>
public sealed record Cm3KnowledgeVersion(
    string VersionId,
    string DatasetType,
    string FileName,
    string Sha256,
    long ByteLength,
    string SheetName);

/// <summary>节点上的原始编码表达式及质量属性。</summary>
public sealed record Cm3KnowledgeCodeExpression(
    Cm3CodeExpressionType ExpressionType,
    string RawCodeColumn,
    string ChineseExpression,
    string EnglishExpression,
    ImmutableArray<string> CodeTokens,
    bool IsApproved,
    bool HasColumnConflict,
    bool IsColumnIncomplete);

/// <summary>节点上提取出的原始指引记录。</summary>
public sealed record Cm3KnowledgeDirective(
    int EdgeSeq,
    Cm3DirectiveType Type,
    string Column,
    string RawText);

/// <summary>CM3 索引树不可变节点模型（跨层只读）。</summary>
public sealed record Cm3KnowledgeNode(
    int NodeId,
    int ExcelRow,
    int ParentId,
    int Level,
    string RawChinese,
    string RawEnglish,
    string IndexName,
    string PathSegment,
    string OriginalPath,
    string CodeText,
    string LeadTermStatus,
    Cm3KnowledgeCodeExpression CodeExpression,
    ImmutableArray<Cm3KnowledgeDirective> Directives,
    ImmutableArray<string> QualityFlags);

/// <summary>词项倒排命中的真实节点与祖先链。</summary>
public sealed record Cm3KnowledgeTermHit(
    int NodeId,
    int RootId,
    ImmutableArray<int> AncestorPath);

/// <summary>跨层不可变 CM3 索引知识快照；单次请求全程绑定同一快照实例。</summary>
public sealed class Cm3KnowledgeSnapshot
{
    public Cm3KnowledgeVersion Version { get; }
    public FrozenDictionary<int, Cm3KnowledgeNode> NodesById { get; }
    public ImmutableArray<int> RootIds { get; }
    public FrozenDictionary<int, ImmutableArray<int>> ChildrenByParentId { get; }
    public FrozenDictionary<int, ImmutableArray<int>> AncestorPathsByNode { get; }
    public FrozenDictionary<string, ImmutableArray<Cm3KnowledgeTermHit>> Terms { get; }
    public FrozenDictionary<int, ImmutableArray<Cm3KnowledgeDirective>> DirectivesByNode { get; }
    public FrozenSet<int> AmbiguousPathNodeIds { get; }

    public Cm3KnowledgeSnapshot(
        Cm3KnowledgeVersion version,
        FrozenDictionary<int, Cm3KnowledgeNode> nodesById,
        ImmutableArray<int> rootIds,
        FrozenDictionary<int, ImmutableArray<int>> childrenByParentId,
        FrozenDictionary<int, ImmutableArray<int>> ancestorPathsByNode,
        FrozenDictionary<string, ImmutableArray<Cm3KnowledgeTermHit>> terms,
        FrozenSet<int> ambiguousPathNodeIds)
    {
        Version = version ?? throw new ArgumentNullException(nameof(version));
        NodesById = nodesById ?? throw new ArgumentNullException(nameof(nodesById));
        RootIds = rootIds;
        ChildrenByParentId = childrenByParentId ?? throw new ArgumentNullException(nameof(childrenByParentId));
        AncestorPathsByNode = ancestorPathsByNode ?? throw new ArgumentNullException(nameof(ancestorPathsByNode));
        Terms = terms ?? throw new ArgumentNullException(nameof(terms));
        AmbiguousPathNodeIds = ambiguousPathNodeIds ?? throw new ArgumentNullException(nameof(ambiguousPathNodeIds));
        DirectivesByNode = nodesById.Values
            .Where(node => !node.Directives.IsEmpty)
            .ToFrozenDictionary(node => node.NodeId, node => node.Directives);
    }

    public ImmutableArray<Cm3KnowledgeTermHit> LookupTerm(string term) =>
        string.IsNullOrWhiteSpace(term) ? [] :
        Terms.TryGetValue(term.Trim(), out var hits) ? hits : [];

    public ImmutableArray<int> GetChildren(int parentNodeId) =>
        ChildrenByParentId.TryGetValue(parentNodeId, out var children) ? children : [];

    public ImmutableArray<int> GetAncestorPath(int nodeId) =>
        AncestorPathsByNode.TryGetValue(nodeId, out var path) ? path : [];
}
