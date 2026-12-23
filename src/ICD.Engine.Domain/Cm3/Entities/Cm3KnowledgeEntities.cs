namespace ICD.Engine.Domain.Cm3.Entities;

/// <summary>CM3 索引树节点持久化实体（物理独立表 dbo.Cm3IndexNode）。</summary>
public sealed class Cm3IndexNodeEntity
{
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int ParentSourceId { get; set; }
    public int Level { get; set; }
    public int ExcelRow { get; set; }
    public string RawChinese { get; set; } = string.Empty;
    public string RawEnglish { get; set; } = string.Empty;
    public string IndexName { get; set; } = string.Empty;
    public string PathSegment { get; set; } = string.Empty;
    public string OriginalPath { get; set; } = string.Empty;
    public string CodeText { get; set; } = string.Empty;
    public string LeadTermStatus { get; set; } = string.Empty;
    public string QualityFlagsJson { get; set; } = "[]";
    public string DataQualityStatus { get; set; } = "Normal";
}

/// <summary>CM3 索引树祖先闭包持久化实体（物理独立表 dbo.Cm3IndexClosure）。</summary>
public sealed class Cm3IndexClosureEntity
{
    public long DatasetVersionId { get; set; }
    public int DescendantSourceId { get; set; }
    public int AncestorSourceId { get; set; }
    public int Depth { get; set; }
}

/// <summary>CM3 原始编码表达式持久化实体（物理独立表 dbo.Cm3IndexCodeExpression）。</summary>
public sealed class Cm3IndexCodeExpressionEntity
{
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int ExpressionSeq { get; set; }
    public string ExpressionType { get; set; } = string.Empty;
    public string RawCodeColumn { get; set; } = string.Empty;
    public string ChineseExpression { get; set; } = string.Empty;
    public string EnglishExpression { get; set; } = string.Empty;
    public string CodeTokensJson { get; set; } = "[]";
    public bool IsApproved { get; set; }
    public bool HasColumnConflict { get; set; }
    public bool IsColumnIncomplete { get; set; }
    public string ReviewStatus { get; set; } = "Auto";
}

/// <summary>CM3 索引指引与转引边持久化实体（物理独立表 dbo.Cm3IndexDirective）。</summary>
public sealed class Cm3IndexDirectiveEntity
{
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int EdgeSeq { get; set; }
    public string DirectiveType { get; set; } = string.Empty;
    public string SourceColumn { get; set; } = string.Empty;
    public string RawDirectiveText { get; set; } = string.Empty;
    public string TargetText { get; set; } = string.Empty;
    public string ParseStatus { get; set; } = "Unresolved";
    public int? TargetSourceId { get; set; }
    public string CandidateTargetIdsJson { get; set; } = "[]";
}

/// <summary>CM3 质检发现持久化实体（物理独立表 dbo.Cm3IndexQualityIssue）。</summary>
public sealed class Cm3IndexQualityIssueEntity
{
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int IssueSeq { get; set; }
    public string IssueKind { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public int ExcelRow { get; set; }
    public string SourceColumn { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string EvidenceText { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = "Open";
}
