using System.Text;
using FluentAssertions;
using ICD.Engine.Api.Controllers;
using ICD.Engine.Api.Models;
using ICD.Engine.Api.Services;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Matching;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Infrastructure.Cm3.Terminology;
using ICD.Engine.Matching.Cm3;
using ICD.Engine.Parsing.Cm3.EvidenceGrounding;
using ICD.Engine.Parsing.Cm3.FactAssembly;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ICD.Engine.UnitTests;

public sealed class Cm3V2ApiControllerTests
{
    private static readonly Lazy<ApiCm3KnowledgeSnapshotProvider> SharedProvider = new(() =>
    {
        var path = ApiCm3KnowledgeSnapshotProvider.ResolveWorkbookPath(
            "knowledge/CM3手术索引表.xlsx",
            Directory.GetCurrentDirectory());
        path.Should().NotBeNull("测试环境应能定位 knowledge/CM3手术索引表.xlsx");
        return new ApiCm3KnowledgeSnapshotProvider(path!, Directory.GetCurrentDirectory());
    });

    private static (Cm3Controller Controller, CapturingLogger<Cm3Controller> Logger) CreateController()
    {
        var provider = SharedProvider.Value;
        var cm3Options = new Cm3Options
        {
            Ai = new Cm3AiOptions { Enabled = false }
        };
        var aliasStore = Cm3TerminologyAliasStore.CreateFromEmbeddedV1();
        var matcher = new Cm3IndexMatcher(Options.Create(cm3Options), aliasStore);
        var extractor = new Cm3OperationFactExtractor(new NullCm3SemanticAssistService(), new Cm3EvidenceGrounder(), cm3Options);
        var orchestrator = new Cm3DualEngineOrchestrator(provider, extractor, matcher, new NullCm3SemanticAssistService());
        var logger = new CapturingLogger<Cm3Controller>();

        var controller = new Cm3Controller(
            provider,
            orchestrator,
            aliasStore,
            Options.Create(cm3Options),
            logger);

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };

        return (controller, logger);
    }

    [Fact]
    public async Task Status_ShouldReportLoadedCm3SnapshotMetrics()
    {
        var (controller, _) = CreateController();
        var action = await controller.GetStatus(CancellationToken.None);

        var ok = action.Result.Should().BeOfType<OkObjectResult>().Subject;
        var status = ok.Value.Should().BeOfType<Cm3StatusResponse>().Subject;

        status.SnapshotAvailable.Should().BeTrue();
        status.NodeCount.Should().Be(19671);
        status.RootCount.Should().Be(2855);
        status.DirectiveCount.Should().Be(1828);
        status.Sha256.Should().Be("2c3e4b68f5fa4674bba0b11f2bc6437b17d32a444e137165393e5d372b1a85d3");
    }

    [Fact]
    public async Task Match_ShouldPreserveNewlines_ValidateUtf16Spans_AndNeverLogRecordText()
    {
        var (controller, logger) = CreateController();
        const string secretSentinel = "UNIQUE_PATIENT_SENTINEL_9981";
        var recordText = $"手术名称：腹腔镜下胆囊切除术\n备注：{secretSentinel}\n手术经过：术中因粘连改行开腹胆囊部分切除术，另行肝楔形活检术。";

        var action = await controller.Match(
            new Cm3MatchApiRequest(recordText, "TEST-01", AllowAiAssist: false),
            CancellationToken.None);

        var ok = action.Result.Should().BeOfType<OkObjectResult>().Subject;
        var resp = ok.Value.Should().BeOfType<Cm3MatchApiResponse>().Subject;

        resp.RecordCharLength.Should().Be(recordText.Length);
        resp.Result.Extraction.Sessions.Should().HaveCount(1);
        resp.Result.Extraction.Facts.Should().NotBeEmpty();

        foreach (var ev in resp.Result.Extraction.Evidences.Where(e => e.Start.HasValue && e.Length.HasValue))
        {
            var slice = recordText.Substring(ev.Start!.Value, ev.Length!.Value);
            slice.Should().Be(ev.Quote, "API 必须保留原始换行且不 Trim，保证 UTF-16 坐标与前端原文严格对齐");
        }

        // 隐私红线：日志绝不包含任何病历原文片段
        logger.Messages.Should().NotBeEmpty();
        logger.Messages.Should().NotContain(m => m.Contains(secretSentinel, StringComparison.Ordinal));
        logger.Messages.Should().NotContain(m => m.Contains("胆囊", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Match_EmptyRecordText_ShouldReturnBadRequest()
    {
        var (controller, _) = CreateController();
        var action = await controller.Match(new Cm3MatchApiRequest("   \n  "), CancellationToken.None);
        action.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task MatchStream_ShouldEmitProgressAndCompletedSseEvents()
    {
        var (controller, _) = CreateController();
        using var mem = new MemoryStream();
        controller.HttpContext.Response.Body = mem;

        const string recordText = "手术名称：腹腔镜下胆囊部分切除术\n手术经过：全麻下行腹腔镜下胆囊部分切除术。";
        await controller.MatchStream(
            new Cm3MatchApiRequest(recordText, "STREAM-01", AllowAiAssist: false),
            CancellationToken.None);

        controller.HttpContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        controller.HttpContext.Response.ContentType.Should().StartWith("text/event-stream");

        var sseBody = Encoding.UTF8.GetString(mem.ToArray());
        sseBody.Should().Contain("event: progress");
        sseBody.Should().Contain("\"stage\":\"extracting_facts\"");
        sseBody.Should().Contain("\"stage\":\"facts_extracted\"");
        sseBody.Should().Contain("event: completed");
        sseBody.Should().Contain("\"knowledgeVersionId\"");
    }

    [Fact]
    public void IndexSearchAndNodeDetail_ShouldReturnRealAncestorsAndNotFoundForInvalidNode()
    {
        var (controller, _) = CreateController();

        var searchAction = controller.SearchIndex("51.24", 10);
        var searchOk = searchAction.Result.Should().BeOfType<OkObjectResult>().Subject;
        var items = searchOk.Value.Should().BeAssignableTo<IReadOnlyList<Cm3IndexSearchItem>>().Subject;
        items.Should().NotBeEmpty();
        var target = items.First(i => i.CodeText == "51.24");

        var detailAction = controller.GetNodeDetail(target.NodeId);
        var detailOk = detailAction.Result.Should().BeOfType<OkObjectResult>().Subject;
        var detail = detailOk.Value.Should().BeOfType<Cm3IndexNodeDetailResponse>().Subject;
        detail.NodeId.Should().Be(target.NodeId);
        detail.CodeText.Should().Be("51.24");
        detail.Ancestors.Should().NotBeEmpty();
        detail.Ancestors[^1].NodeId.Should().Be(target.NodeId);

        var notFound = controller.GetNodeDetail(999_999_999);
        notFound.Result.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task SnapshotHotSwitch_SupportsActivateRollback_AndRejectsCrossTypeOrCorruptSafely()
    {
        var realSnap = SharedProvider.Value.GetActiveSnapshot();
        var v1Snap = new ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot(
            realSnap.Version with { VersionId = "CM3_INDEX:db:101:v1" },
            realSnap.NodesById, realSnap.RootIds, realSnap.ChildrenByParentId,
            realSnap.AncestorPathsByNode, realSnap.Terms, realSnap.AmbiguousPathNodeIds);
        var v2Snap = new ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot(
            realSnap.Version with { VersionId = "CM3_INDEX:db:102:v2" },
            realSnap.NodesById, realSnap.RootIds, realSnap.ChildrenByParentId,
            realSnap.AncestorPathsByNode, realSnap.Terms, realSnap.AmbiguousPathNodeIds);

        var store = new StubHotSwitchStore(v1Snap, v2Snap);
        var provider = new ApiCm3KnowledgeSnapshotProvider(v1Snap, store);
        var cm3Options = new Cm3Options { Ai = new Cm3AiOptions { Enabled = false } };
        var aliasStore = Cm3TerminologyAliasStore.CreateFromEmbeddedV1();
        var matcher = new Cm3IndexMatcher(Options.Create(cm3Options), aliasStore);
        var extractor = new Cm3OperationFactExtractor(new NullCm3SemanticAssistService(), new Cm3EvidenceGrounder(), cm3Options);
        var orchestrator = new Cm3DualEngineOrchestrator(provider, extractor, matcher, new NullCm3SemanticAssistService());

        var controller = new Cm3Controller(provider, orchestrator, aliasStore, Options.Create(cm3Options), new CapturingLogger<Cm3Controller>(), store)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        // 1. 列出版本
        var listAct = await controller.ListVersions(CancellationToken.None);
        var listObj = listAct.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<Cm3VersionsResponse>().Subject;
        listObj.PersistenceConfigured.Should().BeTrue();
        listObj.Versions.Should().HaveCount(2);

        // 2. 传入跨类型诊断版本 ID -> 400 BadRequest 且保留 v1 旧快照
        var crossTypeAct = await controller.ActivateVersion(12, CancellationToken.None);
        var crossTypeRes = crossTypeAct.Result.Should().BeOfType<ObjectResult>().Subject;
        crossTypeRes.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:101:v1");

        // 3. 不存在版本 ID -> 404 NotFound 且保留 v1 旧快照
        var notFoundAct = await controller.ActivateVersion(999, CancellationToken.None);
        notFoundAct.Result.Should().BeOfType<ObjectResult>().Subject.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:101:v1");

        // 4. 正常热切换到 v2
        var actV2 = await controller.ActivateVersion(102, CancellationToken.None);
        var v2Res = actV2.Result.Should().BeOfType<ObjectResult>().Subject;
        v2Res.StatusCode.Should().Be(StatusCodes.Status200OK);
        var v2Body = v2Res.Value.Should().BeOfType<Cm3SnapshotSwitchResponse>().Subject;
        v2Body.Switched.Should().BeTrue();
        v2Body.ActiveVersionId.Should().Be("CM3_INDEX:db:102:v2");
        v2Body.DirectiveCount.Should().Be(1828);

        // 5. 一键回退到 v1
        var rbV1 = await controller.RollbackVersion(101, CancellationToken.None);
        var rbRes = rbV1.Result.Should().BeOfType<ObjectResult>().Subject;
        rbRes.StatusCode.Should().Be(StatusCodes.Status200OK);
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:101:v1");
    }

    private sealed class StubHotSwitchStore(
        ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot v1,
        ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot v2) : ICm3KnowledgeStore
    {
        private long _activeId = 101;

        public Task<Cm3ImportSummary> ImportWorkbookAsync(string workbookPath, string versionCode, string importedBy, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<Cm3VersionInfo> ActivateVersionAsync(long datasetVersionId, CancellationToken ct = default)
        {
            _activeId = datasetVersionId;
            return Task.FromResult(MakeInfo(datasetVersionId));
        }

        public Task<Cm3VersionInfo> RollbackToVersionAsync(long targetVersionId, CancellationToken ct = default)
        {
            _activeId = targetVersionId;
            return Task.FromResult(MakeInfo(targetVersionId));
        }

        public Task<IReadOnlyList<Cm3VersionInfo>> ListVersionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Cm3VersionInfo>>([MakeInfo(101), MakeInfo(102)]);

        public Task<ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot?> LoadSnapshotByVersionIdAsync(long datasetVersionId, CancellationToken ct = default)
        {
            if (datasetVersionId == 12)
                throw new ArgumentException("DatasetVersionId=12 belongs to 'COMMON_INDEX', expected 'CM3_INDEX'.");
            return Task.FromResult<ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot?>(datasetVersionId switch
            {
                101 => v1,
                102 => v2,
                _ => null
            });
        }

        public Task<ICD.Engine.Domain.Cm3.Models.Cm3KnowledgeSnapshot?> LoadActiveSnapshotAsync(CancellationToken ct = default)
            => LoadSnapshotByVersionIdAsync(_activeId, ct);

        private Cm3VersionInfo MakeInfo(long id) => new(
            id, "CM3_INDEX", id == 101 ? "CM3-v1" : "CM3-v2", "CM3.xlsx", "索引中英对照",
            v1.Version.Sha256, v1.NodesById.Count, id == _activeId ? "Active" : "Archived",
            id == _activeId, "test", DateTime.UtcNow, id == _activeId ? DateTime.UtcNow : null);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
