using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Matching;

namespace ICD.Engine.Api.Models;

/// <summary>CM3 手术记录解析请求（支持长文本，保留原始换行与精确 UTF-16 坐标）。</summary>
public sealed record Cm3MatchApiRequest(
    string RecordText,
    string? RecordId = null,
    bool AllowAiAssist = true);

/// <summary>CM3 手术记录解析响应（附带执行耗时与模式信息）。</summary>
public sealed record Cm3MatchApiResponse(
    Cm3DualEngineRunResult Result,
    bool RequestedAiAssist,
    bool AiConfiguredEnabled,
    string? AiModel,
    long ElapsedMs,
    int RecordCharLength);

/// <summary>CM3 引擎与知识快照状态摘要。</summary>
public sealed record Cm3StatusResponse(
    bool SnapshotAvailable,
    string? UnavailableReason,
    string? VersionId,
    string? FileName,
    string? SheetName,
    string? Sha256,
    int NodeCount,
    int RootCount,
    int DirectiveCount,
    int TermCount,
    string TerminologyRegistryVersion,
    int TerminologyEntryCount,
    bool AiConfiguredEnabled,
    string AiEndpoint,
    string AiModel,
    bool AllowExternalEndpoint,
    bool? OllamaReachable,
    string? OllamaProbeMessage,
    string SnapshotSource = "File",
    bool PersistenceConfigured = false);

/// <summary>CM3 持久化版本列表响应。</summary>
public sealed record Cm3VersionsResponse(
    bool PersistenceConfigured,
    string SnapshotSource,
    string? ActiveVersionId,
    IReadOnlyList<Cm3VersionInfo> Versions);

/// <summary>CM3 快照热切换 / 回退 / 重载结果响应。</summary>
public sealed record Cm3SnapshotSwitchResponse(
    bool Switched,
    string Message,
    string SnapshotSource,
    string? ActiveVersionId,
    string? ActiveSha256,
    int NodeCount,
    int DirectiveCount);

/// <summary>CM3 索引树关键词搜索条目。</summary>
public sealed record Cm3IndexSearchItem(
    int NodeId,
    int ExcelRow,
    int ParentId,
    int Level,
    string PathSegment,
    string OriginalPath,
    string RawEnglish,
    string CodeText,
    string CodeExpressionType,
    bool CodeApproved,
    int DirectiveCount,
    IReadOnlyList<string> QualityFlags);

/// <summary>CM3 索引节点树详情响应。</summary>
public sealed record Cm3IndexNodeDetailResponse(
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
    string CodeExpressionType,
    bool CodeApproved,
    bool HasColumnConflict,
    bool IsColumnIncomplete,
    IReadOnlyList<string> CodeTokens,
    IReadOnlyList<string> QualityFlags,
    IReadOnlyList<Cm3IndexBreadcrumb> Ancestors,
    IReadOnlyList<Cm3IndexDirectiveItem> Directives,
    IReadOnlyList<Cm3IndexSearchItem> Children);

public sealed record Cm3IndexBreadcrumb(
    int NodeId,
    int ExcelRow,
    int Level,
    string PathSegment,
    string CodeText);

public sealed record Cm3IndexDirectiveItem(
    int EdgeSeq,
    string Type,
    string Column,
    string RawText);
