using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ICD.Engine.Api.Models;
using ICD.Engine.Api.Services;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Matching;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ICD.Engine.Api.Controllers;

/// <summary>
/// CM3 手术事实抽取与索引推理双引擎 API（与 ICD-10 诊断 API 物理隔离，零病历原文日志、零数据库写入）。
/// </summary>
[ApiController]
[Route("api/v1/cm3")]
public sealed class Cm3Controller : ControllerBase
{
    private const int MaxRecordCharLength = 200_000;

    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HttpClient OllamaProbeHttpClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(1500)
    };

    private readonly ApiCm3KnowledgeSnapshotProvider _snapshotProvider;
    private readonly Cm3DualEngineOrchestrator _orchestrator;
    private readonly ICm3TerminologyAliasStore _terminologyStore;
    private readonly Cm3Options _options;
    private readonly ILogger<Cm3Controller> _logger;
    private readonly ICm3KnowledgeStore? _knowledgeStore;

    public Cm3Controller(
        ApiCm3KnowledgeSnapshotProvider snapshotProvider,
        Cm3DualEngineOrchestrator orchestrator,
        ICm3TerminologyAliasStore terminologyStore,
        IOptions<Cm3Options> options,
        ILogger<Cm3Controller> logger,
        ICm3KnowledgeStore? knowledgeStore = null)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _terminologyStore = terminologyStore ?? throw new ArgumentNullException(nameof(terminologyStore));
        _options = options?.Value ?? new Cm3Options();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _knowledgeStore = knowledgeStore;
    }

    [HttpGet("status")]
    public async Task<ActionResult<Cm3StatusResponse>> GetStatus(CancellationToken ct)
    {
        var (ollamaReachable, ollamaMsg) = await ProbeLocalOllamaAsync(_options.Ai, ct);

        if (!_snapshotProvider.IsAvailable)
        {
            return Ok(new Cm3StatusResponse(
                SnapshotAvailable: false,
                UnavailableReason: _snapshotProvider.UnavailableReason,
                VersionId: null,
                FileName: null,
                SheetName: null,
                Sha256: null,
                NodeCount: 0,
                RootCount: 0,
                DirectiveCount: 0,
                TermCount: 0,
                TerminologyRegistryVersion: _terminologyStore.RegistryVersion,
                TerminologyEntryCount: _terminologyStore.Entries.Count,
                AiConfiguredEnabled: _options.Ai.Enabled,
                AiEndpoint: _options.Ai.Endpoint,
                AiModel: _options.Ai.Model,
                AllowExternalEndpoint: _options.Ai.AllowExternalEndpoint,
                OllamaReachable: ollamaReachable,
                OllamaProbeMessage: ollamaMsg,
                SnapshotSource: _snapshotProvider.SnapshotSource,
                PersistenceConfigured: _snapshotProvider.PersistenceConfigured));
        }

        var snapshot = _snapshotProvider.GetActiveSnapshot();
        var directiveCount = _snapshotProvider.NormalizedDirectiveCount;

        return Ok(new Cm3StatusResponse(
            SnapshotAvailable: true,
            UnavailableReason: null,
            VersionId: snapshot.Version.VersionId,
            FileName: snapshot.Version.FileName,
            SheetName: snapshot.Version.SheetName,
            Sha256: snapshot.Version.Sha256,
            NodeCount: snapshot.NodesById.Count,
            RootCount: snapshot.RootIds.Length,
            DirectiveCount: directiveCount,
            TermCount: snapshot.Terms.Count,
            TerminologyRegistryVersion: _terminologyStore.RegistryVersion,
            TerminologyEntryCount: _terminologyStore.Entries.Count,
            AiConfiguredEnabled: _options.Ai.Enabled,
            AiEndpoint: _options.Ai.Endpoint,
            AiModel: _options.Ai.Model,
            AllowExternalEndpoint: _options.Ai.AllowExternalEndpoint,
            OllamaReachable: ollamaReachable,
            OllamaProbeMessage: ollamaMsg,
            SnapshotSource: _snapshotProvider.SnapshotSource,
            PersistenceConfigured: _snapshotProvider.PersistenceConfigured));
    }

    [HttpGet("versions")]
    public async Task<ActionResult<Cm3VersionsResponse>> ListVersions(CancellationToken ct)
    {
        var activeVerId = _snapshotProvider.IsAvailable
            ? _snapshotProvider.GetActiveSnapshot().Version.VersionId
            : null;

        if (_knowledgeStore is null)
        {
            return Ok(new Cm3VersionsResponse(
                PersistenceConfigured: false,
                SnapshotSource: _snapshotProvider.SnapshotSource,
                ActiveVersionId: activeVerId,
                Versions: Array.Empty<Cm3VersionInfo>()));
        }

        var versions = await _knowledgeStore.ListVersionsAsync(ct);
        return Ok(new Cm3VersionsResponse(
            PersistenceConfigured: true,
            SnapshotSource: _snapshotProvider.SnapshotSource,
            ActiveVersionId: activeVerId,
            Versions: versions));
    }

    [HttpPost("snapshot/reload")]
    public async Task<ActionResult<Cm3SnapshotSwitchResponse>> ReloadSnapshot(CancellationToken ct)
    {
        if (!_snapshotProvider.PersistenceConfigured)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, BuildSwitchResponse(false, "未配置 CM3 数据库持久化存储。"));

        var (switched, msg) = await _snapshotProvider.ReloadActiveFromStoreAsync(ct);
        _logger.LogInformation("CM3 snapshot reload: switched={Switched}, source={Source}", switched, _snapshotProvider.SnapshotSource);
        return switched
            ? Ok(BuildSwitchResponse(true, msg))
            : StatusCode(StatusCodes.Status409Conflict, BuildSwitchResponse(false, msg));
    }

    [HttpPost("versions/{versionId:long}/activate")]
    public async Task<ActionResult<Cm3SnapshotSwitchResponse>> ActivateVersion(long versionId, CancellationToken ct)
    {
        var (switched, statusCode, msg) = await _snapshotProvider.SwitchToVersionAsync(versionId, isRollback: false, ct);
        _logger.LogInformation("CM3 version activate: targetId={VersionId}, switched={Switched}, statusCode={StatusCode}", versionId, switched, statusCode);
        return StatusCode(statusCode, BuildSwitchResponse(switched, msg));
    }

    [HttpPost("versions/{versionId:long}/rollback")]
    public async Task<ActionResult<Cm3SnapshotSwitchResponse>> RollbackVersion(long versionId, CancellationToken ct)
    {
        var (switched, statusCode, msg) = await _snapshotProvider.SwitchToVersionAsync(versionId, isRollback: true, ct);
        _logger.LogInformation("CM3 version rollback: targetId={VersionId}, switched={Switched}, statusCode={StatusCode}", versionId, switched, statusCode);
        return StatusCode(statusCode, BuildSwitchResponse(switched, msg));
    }

    private Cm3SnapshotSwitchResponse BuildSwitchResponse(bool switched, string message)
    {
        if (!_snapshotProvider.IsAvailable)
            return new Cm3SnapshotSwitchResponse(switched, message, _snapshotProvider.SnapshotSource, null, null, 0, 0);

        var snap = _snapshotProvider.GetActiveSnapshot();
        return new Cm3SnapshotSwitchResponse(
            Switched: switched,
            Message: message,
            SnapshotSource: _snapshotProvider.SnapshotSource,
            ActiveVersionId: snap.Version.VersionId,
            ActiveSha256: snap.Version.Sha256,
            NodeCount: snap.NodesById.Count,
            DirectiveCount: _snapshotProvider.NormalizedDirectiveCount);
    }

    [HttpPost("match")]
    public async Task<ActionResult<Cm3MatchApiResponse>> Match([FromBody] Cm3MatchApiRequest? request, CancellationToken ct)
    {
        var validationError = ValidateMatchRequest(request);
        if (validationError is not null)
            return validationError;

        if (!_snapshotProvider.IsAvailable)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = _snapshotProvider.UnavailableReason ?? "CM3 知识快照未就绪。" });

        var sw = Stopwatch.StartNew();
        // 严禁 Trim 或规范化 RecordText，保持与客户端逐字符一致的 UTF-16 坐标
        var runResult = await _orchestrator.RunAsync(
            new Cm3ExtractionRequest(
                RecordText: request!.RecordText,
                RecordId: request.RecordId,
                AllowAiAssist: request.AllowAiAssist),
            ct);
        sw.Stop();

        // 严格遵守隐私红线：日志仅记录结构化计数指标，严禁输出任何病历原文或模型内容
        _logger.LogInformation(
            "CM3 match completed: chars={Chars} allowAi={AllowAi} sessions={Sessions} facts={Facts} aiDegraded={AiDegraded} elapsedMs={ElapsedMs}",
            request.RecordText.Length,
            request.AllowAiAssist,
            runResult.Extraction.Sessions.Count,
            runResult.Extraction.Facts.Count,
            runResult.AiDegraded,
            sw.ElapsedMilliseconds);

        return Ok(new Cm3MatchApiResponse(
            Result: runResult,
            RequestedAiAssist: request.AllowAiAssist,
            AiConfiguredEnabled: _options.Ai.Enabled,
            AiModel: _options.Ai.Enabled ? _options.Ai.Model : null,
            ElapsedMs: sw.ElapsedMilliseconds,
            RecordCharLength: request.RecordText.Length));
    }

    [HttpPost("match/stream")]
    public async Task MatchStream([FromBody] Cm3MatchApiRequest? request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RecordText))
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { error = "手术记录原文不能为空。" }, ct);
            return;
        }

        if (request.RecordText.Length > MaxRecordCharLength)
        {
            Response.StatusCode = StatusCodes.Status400BadRequest;
            await Response.WriteAsJsonAsync(new { error = $"手术记录长度超出单次上限（{MaxRecordCharLength} 字符）。" }, ct);
            return;
        }

        if (!_snapshotProvider.IsAvailable)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new { error = _snapshotProvider.UnavailableReason ?? "CM3 知识快照未就绪。" }, ct);
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        var sw = Stopwatch.StartNew();
        try
        {
            var runResult = await _orchestrator.RunAsync(
                new Cm3ExtractionRequest(
                    RecordText: request.RecordText,
                    RecordId: request.RecordId,
                    AllowAiAssist: request.AllowAiAssist),
                onProgress: async evt =>
                {
                    await WriteSseEventAsync("progress", evt, ct);
                },
                ct: ct);

            sw.Stop();
            _logger.LogInformation(
                "CM3 stream match completed: chars={Chars} allowAi={AllowAi} sessions={Sessions} facts={Facts} aiDegraded={AiDegraded} elapsedMs={ElapsedMs}",
                request.RecordText.Length,
                request.AllowAiAssist,
                runResult.Extraction.Sessions.Count,
                runResult.Extraction.Facts.Count,
                runResult.AiDegraded,
                sw.ElapsedMilliseconds);

            var payload = new Cm3MatchApiResponse(
                Result: runResult,
                RequestedAiAssist: request.AllowAiAssist,
                AiConfiguredEnabled: _options.Ai.Enabled,
                AiModel: _options.Ai.Enabled ? _options.Ai.Model : null,
                ElapsedMs: sw.ElapsedMilliseconds,
                RecordCharLength: request.RecordText.Length);

            await WriteSseEventAsync("completed", payload, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 客户端主动取消，不写入错误事件
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CM3 stream match failed: errorType={ErrorType}", ex.GetType().Name);
            await WriteSseEventAsync("error", new { error = $"双引擎解析执行异常：{ex.GetType().Name}" }, CancellationToken.None);
        }
    }

    [HttpGet("index/search")]
    public ActionResult<IReadOnlyList<Cm3IndexSearchItem>> SearchIndex(
        [FromQuery] string? q,
        [FromQuery] int limit = 30)
    {
        if (!_snapshotProvider.IsAvailable)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = _snapshotProvider.UnavailableReason ?? "CM3 知识快照未就绪。" });

        if (string.IsNullOrWhiteSpace(q))
            return Ok(Array.Empty<Cm3IndexSearchItem>());

        var keyword = q.Trim();
        var take = Math.Clamp(limit, 1, 100);
        var snapshot = _snapshotProvider.GetActiveSnapshot();

        var scored = new List<(int Score, Cm3KnowledgeNode Node)>();
        foreach (var node in snapshot.NodesById.Values)
        {
            var score = ScoreNode(node, keyword);
            if (score > 0)
                scored.Add((score, node));
        }

        var items = scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Node.Level)
            .ThenBy(x => x.Node.ExcelRow)
            .Take(take)
            .Select(x => ToSearchItem(x.Node))
            .ToArray();

        return Ok(items);
    }

    [HttpGet("index/nodes/{nodeId:int}")]
    public ActionResult<Cm3IndexNodeDetailResponse> GetNodeDetail(int nodeId)
    {
        if (!_snapshotProvider.IsAvailable)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { error = _snapshotProvider.UnavailableReason ?? "CM3 知识快照未就绪。" });

        var snapshot = _snapshotProvider.GetActiveSnapshot();
        if (!snapshot.NodesById.TryGetValue(nodeId, out var node))
            return NotFound(new { error = $"未找到 CM3 索引节点 NodeId={nodeId}。" });

        var ancestorIds = snapshot.GetAncestorPath(nodeId);
        var ancestors = new List<Cm3IndexBreadcrumb>(ancestorIds.Length);
        foreach (var aid in ancestorIds)
        {
            if (snapshot.NodesById.TryGetValue(aid, out var aNode))
            {
                ancestors.Add(new Cm3IndexBreadcrumb(
                    aNode.NodeId, aNode.ExcelRow, aNode.Level, aNode.PathSegment, aNode.CodeText));
            }
        }

        var childIds = snapshot.GetChildren(nodeId);
        var children = new List<Cm3IndexSearchItem>(childIds.Length);
        foreach (var cid in childIds)
        {
            if (snapshot.NodesById.TryGetValue(cid, out var cNode))
                children.Add(ToSearchItem(cNode));
        }

        var directives = node.Directives
            .Select(d => new Cm3IndexDirectiveItem(d.EdgeSeq, d.Type.ToString(), d.Column, d.RawText))
            .ToArray();

        return Ok(new Cm3IndexNodeDetailResponse(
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
            CodeExpressionType: node.CodeExpression.ExpressionType.ToString(),
            CodeApproved: node.CodeExpression.IsApproved,
            HasColumnConflict: node.CodeExpression.HasColumnConflict,
            IsColumnIncomplete: node.CodeExpression.IsColumnIncomplete,
            CodeTokens: node.CodeExpression.CodeTokens,
            QualityFlags: node.QualityFlags,
            Ancestors: ancestors,
            Directives: directives,
            Children: children));
    }

    private ActionResult? ValidateMatchRequest(Cm3MatchApiRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.RecordText))
            return BadRequest(new { error = "手术记录原文不能为空。" });

        if (request.RecordText.Length > MaxRecordCharLength)
            return BadRequest(new { error = $"手术记录长度超出单次上限（{MaxRecordCharLength} 字符）。" });

        return null;
    }

    private async Task WriteSseEventAsync(string eventName, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, SseJsonOptions);
        await Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", ct);
        await Response.Body.FlushAsync(ct);
    }

    private static int ScoreNode(Cm3KnowledgeNode node, string keyword)
    {
        if (string.Equals(node.CodeText, keyword, StringComparison.OrdinalIgnoreCase))
            return 120;
        if (node.CodeExpression.CodeTokens.Any(t => string.Equals(t, keyword, StringComparison.OrdinalIgnoreCase)))
            return 115;
        if (string.Equals(node.PathSegment, keyword, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(node.IndexName, keyword, StringComparison.OrdinalIgnoreCase))
            return 110;
        if (node.PathSegment.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            return 90;
        if (node.CodeText.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
            return 85;
        if (node.PathSegment.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            return 70;
        if (node.OriginalPath.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            return 55;
        if (node.RawEnglish.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            return 45;
        return 0;
    }

    private static Cm3IndexSearchItem ToSearchItem(Cm3KnowledgeNode node) => new(
        NodeId: node.NodeId,
        ExcelRow: node.ExcelRow,
        ParentId: node.ParentId,
        Level: node.Level,
        PathSegment: node.PathSegment,
        OriginalPath: node.OriginalPath,
        RawEnglish: node.RawEnglish,
        CodeText: node.CodeText,
        CodeExpressionType: node.CodeExpression.ExpressionType.ToString(),
        CodeApproved: node.CodeExpression.IsApproved,
        DirectiveCount: node.Directives.Length,
        QualityFlags: node.QualityFlags);

    private static async Task<(bool? Reachable, string Message)> ProbeLocalOllamaAsync(Cm3AiOptions ai, CancellationToken ct)
    {
        if (!ai.Enabled)
            return (null, "配置未启用 AI 协同");

        if (!Uri.TryCreate(ai.Endpoint.Trim().TrimEnd('/'), UriKind.Absolute, out var uri))
            return (false, "端点地址格式无效");

        // 仅探测本机或内网地址，防止外部出网
        var host = uri.Host;
        var isLocal = string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.StartsWith("192.168.", StringComparison.Ordinal)
            || host.StartsWith("10.", StringComparison.Ordinal);

        if (!ai.AllowExternalEndpoint && !isLocal)
            return (false, "非本机/内网地址已被隐私策略拦截");

        var rootUrl = $"{uri.Scheme}://{uri.Authority}/api/tags";
        try
        {
            using var resp = await OllamaProbeHttpClient.GetAsync(rootUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, $"服务返回 HTTP {(int)resp.StatusCode}");

            var body = await resp.Content.ReadAsStringAsync(ct);
            var hasTargetModel = body.Contains(ai.Model, StringComparison.OrdinalIgnoreCase);
            return hasTargetModel
                ? (true, $"在线 · 已就绪 {ai.Model}")
                : (true, $"在线 · 未在 /api/tags 中发现 {ai.Model}");
        }
        catch (Exception)
        {
            return (false, "本机模型服务未响应（将自动优雅降级为确定性模式）");
        }
    }
}
