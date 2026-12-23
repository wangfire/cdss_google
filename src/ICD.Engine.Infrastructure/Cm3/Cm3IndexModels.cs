using System.Collections.Frozen;
using System.Collections.Immutable;

namespace ICD.Engine.Infrastructure.Cm3;

public sealed record Cm3IndexSource(string FileName, string Sha256, long ByteLength, string SheetName);
public enum Cm3IssueSeverity { StructureError, Review }
public enum Cm3IssueKind
{
    MissingSheet, InvalidHeaders, EmptySheet, InvalidNodeId, InvalidLevel, InvalidParentId,
    DuplicateNodeId, MissingParent, ParentCycle, LevelMismatch, LevelMarkerMismatch, MissingName, PathMismatch,
    NumericCodeCell, InvalidCodeSyntax, CodeRange, CodeCombination, CodeConflict, CodeSourceUnconfirmed,
    CodeColumnIncomplete, CodeMissingFromColumn, IndexDirective, AmbiguousPathCodes
}
public enum Cm3CodeForm { Empty, Single, Range, Combination, Other }
public enum Cm3DirectiveKind { See, SeeAlso, OmitCode, CodeAlso, Subcategory }

public sealed record Cm3CodeLiteral(Cm3CodeForm Form, string Expression, ImmutableArray<string> Tokens);
public sealed record Cm3CodeEvidence(Cm3CodeLiteral Column, Cm3CodeLiteral Chinese, Cm3CodeLiteral English);
public sealed record Cm3IndexDirective(Cm3DirectiveKind Kind, string Column, string RawText);

public sealed record Cm3IndexIssue(Cm3IssueKind Kind, Cm3IssueSeverity Severity, int? ExcelRow, int? NodeId,
    string Column, string Detail, string? CodeText = null, string? ChineseExpression = null, string? EnglishExpression = null);

public sealed record Cm3IndexCounts(int Nodes, int Roots, int MaxDepth, int CodedNodes, int CodedParents,
    int PathsChecked, int ClosureLinks, int Terms, ImmutableSortedDictionary<int, int> Levels,
    ImmutableSortedDictionary<string, int> LeadTermStates);

public sealed record Cm3IndexReport(Cm3IndexSource Source, bool StructurallyValid, Cm3IndexCounts Counts,
    ImmutableSortedDictionary<string, int> IssueCounts, ImmutableArray<Cm3IndexIssue> Issues);

public sealed record Cm3IndexLoadResult(Cm3IndexReport Report, Cm3IndexSnapshot? Snapshot);

// B/C/D/E/H/I are stored as originally read. PathSegment removes only the F
// leading hierarchy marks from D, not meaningful punctuation or qualifiers.
public sealed record Cm3IndexNode(int NodeId, int ExcelRow, int ParentId, int Level, string RawChinese,
    string RawEnglish, string IndexName, string CodeText, string OriginalPath, string LeadTermStatus,
    string PathSegment, Cm3CodeEvidence Code, ImmutableArray<Cm3IndexDirective> Directives);

public sealed record Cm3TermHit(int NodeId, int RootId, ImmutableArray<int> AncestorPath);

// Offline, per-file snapshot. It cannot activate a dataset or confirm a procedure/code.
public sealed class Cm3IndexSnapshot
{
    public Cm3IndexSource Source { get; }
    public FrozenDictionary<int, Cm3IndexNode> NodesById { get; }
    public ImmutableArray<int> RootIds { get; }
    public FrozenDictionary<int, ImmutableArray<int>> ChildrenByParentId { get; }
    public FrozenDictionary<int, ImmutableArray<int>> AncestorPathsByNode { get; }
    public FrozenDictionary<string, ImmutableArray<Cm3TermHit>> Terms { get; }
    public FrozenDictionary<int, ImmutableArray<Cm3IndexDirective>> DirectivesByNode { get; }
    public FrozenDictionary<int, ImmutableArray<Cm3IndexIssue>> ReviewIssuesByNode { get; }

    internal Cm3IndexSnapshot(Cm3IndexSource source, FrozenDictionary<int, Cm3IndexNode> nodes,
        ImmutableArray<int> roots, FrozenDictionary<int, ImmutableArray<int>> children,
        FrozenDictionary<int, ImmutableArray<int>> paths, FrozenDictionary<string, ImmutableArray<Cm3TermHit>> terms,
        FrozenDictionary<int, ImmutableArray<Cm3IndexIssue>> reviewIssues)
    {
        Source = source;
        NodesById = nodes;
        RootIds = roots;
        ChildrenByParentId = children;
        AncestorPathsByNode = paths;
        Terms = terms;
        ReviewIssuesByNode = reviewIssues;
        DirectivesByNode = nodes.Values.Where(node => !node.Directives.IsEmpty)
            .ToFrozenDictionary(node => node.NodeId, node => node.Directives);
    }

    // Exact table term lookup returns an entry and its actual chain, never an operation
    // or a confirmed code. The next phase must supply evidence for parent conditions.
    public ImmutableArray<Cm3TermHit> LookupTerm(string term) =>
        Terms.TryGetValue(term.Trim(), out var hits) ? hits : [];
}
