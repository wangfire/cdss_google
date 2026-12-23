using System.Collections.Frozen;
using System.Collections.Immutable;
using FluentAssertions;
using ICD.Engine.Api.Controllers;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.ImportCli.Cm3;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using ICD.Engine.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;

namespace ICD.Engine.UnitTests;

public sealed class Cm3M3PersistenceAndIsolationTests
{
    [Theory]
    [InlineData("CM3_INDEX", "COMMON_INDEX")]
    [InlineData("CM3_INDEX", "CLINICAL_V2")]
    [InlineData("CLINICAL_V2", "COMMON_INDEX")]
    [InlineData("COMMON_INDEX", "CLINICAL_V2")]
    public void E020_ValidateDatasetType_RejectsCrossTypeVersionId(string actual, string expected)
    {
        Action act = () => DatasetQueryService.ValidateDatasetType(99, actual, expected);
        act.Should().Throw<ArgumentException>()
            .WithMessage($"*{actual}*{expected}*");
    }

    [Theory]
    [InlineData("COMMON_INDEX", "COMMON_INDEX")]
    [InlineData("CLINICAL_V2", "CLINICAL_V2")]
    [InlineData(null, "COMMON_INDEX")]
    public void E020_ValidateDatasetType_AllowsMatchingOrNull(string? actual, string expected)
    {
        Action act = () => DatasetQueryService.ValidateDatasetType(1, actual, expected);
        act.Should().NotThrow();
    }

    [Fact]
    public async Task E020_DiagnosticControllers_ReturnBadRequest_WhenCm3VersionIdPassed()
    {
        var rejectingQuery = new CrossTypeRejectingDatasetQueryService();
        var datasetsCtrl = new DatasetsController(rejectingQuery);

        var pathRes = await datasetsCtrl.GetNodePath(10, datasetVersionId: 777, CancellationToken.None);
        pathRes.Result.Should().BeOfType<BadRequestObjectResult>();

        var childrenRes = await datasetsCtrl.GetChildren(10, datasetVersionId: 777, CancellationToken.None);
        childrenRes.Result.Should().BeOfType<BadRequestObjectResult>();

        var searchRes = await datasetsCtrl.Search("胆囊", 10, datasetVersionId: 777, CancellationToken.None);
        searchRes.Result.Should().BeOfType<BadRequestObjectResult>();

        var clinRes = await datasetsCtrl.GetClinicalBySubcat("K80.0", datasetVersionId: 777, CancellationToken.None);
        clinRes.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task ManagedSnapshotProvider_PreservesOldSnapshotOnFailure_AndSupportsAtomicRollbackUnderConcurrency()
    {
        var snapV1 = CreateSyntheticSnapshot("CM3_INDEX:db:1:v1", "sha-v1", 1001, "胆囊切除术");
        var snapV2 = CreateSyntheticSnapshot("CM3_INDEX:db:2:v2", "sha-v2", 2001, "活组织检查");
        var emptyCorruptSnap = new Cm3KnowledgeSnapshot(
            new Cm3KnowledgeVersion("CM3_INDEX:db:3:corrupt", "CM3_INDEX", "bad.xlsx", "sha-bad", 0, "s"),
            FrozenDictionary<int, Cm3KnowledgeNode>.Empty,
            ImmutableArray<int>.Empty,
            FrozenDictionary<int, ImmutableArray<int>>.Empty,
            FrozenDictionary<int, ImmutableArray<int>>.Empty,
            FrozenDictionary<string, ImmutableArray<Cm3KnowledgeTermHit>>.Empty,
            FrozenSet<int>.Empty);

        var store = new InMemoryCm3Store(
            new Dictionary<long, Cm3KnowledgeSnapshot> { [1] = snapV1, [2] = snapV2, [3] = emptyCorruptSnap },
            activeVersionId: 1);

        var provider = new ManagedCm3KnowledgeSnapshotProvider(store, snapV1);
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:1:v1");

        // 1. 切换到损坏（0节点）版本必须失败并保留旧快照 V1
        var badSwitch = await provider.TrySwitchToVersionAsync(3);
        badSwitch.Switched.Should().BeFalse();
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:1:v1");

        // 2. 存储抛异常时必须失败保旧
        store.ThrowOnLoad = true;
        var errReload = await provider.TryReloadActiveAsync();
        errReload.Switched.Should().BeFalse();
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:1:v1");
        store.ThrowOnLoad = false;

        // 3. 并发读 + 高频原子切换 V1 <-> V2 + 一键回退
        using var cts = new CancellationTokenSource();
        var readerTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var snap = provider.GetActiveSnapshot();
                if (snap.Version.VersionId == "CM3_INDEX:db:1:v1")
                    snap.NodesById.ContainsKey(1001).Should().BeTrue();
                else if (snap.Version.VersionId == "CM3_INDEX:db:2:v2")
                    snap.NodesById.ContainsKey(2001).Should().BeTrue();
                else
                    throw new InvalidOperationException("观测到非法版本快照！");
            }
        })).ToArray();

        for (var i = 0; i < 25; i++)
        {
            var toV2 = await provider.TrySwitchToVersionAsync(2, isRollback: false);
            toV2.Switched.Should().BeTrue();
            var backV1 = await provider.TrySwitchToVersionAsync(1, isRollback: true);
            backV1.Switched.Should().BeTrue();
        }

        cts.Cancel();
        await Task.WhenAll(readerTasks);
        provider.GetActiveSnapshot().Version.VersionId.Should().Be("CM3_INDEX:db:1:v1");
        store.RollbackCalls.Should().Be(25);
    }

    [Fact]
    public void DdlMigration032_DefinesAllFiveIndependentCm3Tables_WithoutTouchingDiagnosticTables()
    {
        var repoRoot = FindRepoRoot();
        var ddlPath = Path.Combine(repoRoot, "db", "migrations", "032_Cm3IndependentTables.sql");
        File.Exists(ddlPath).Should().BeTrue();

        var sql = File.ReadAllText(ddlPath);
        sql.Should().Contain("dbo.Cm3IndexNode");
        sql.Should().Contain("dbo.Cm3IndexClosure");
        sql.Should().Contain("dbo.Cm3IndexCodeExpression");
        sql.Should().Contain("dbo.Cm3IndexDirective");
        sql.Should().Contain("dbo.Cm3IndexQualityIssue");
        sql.Should().NotContain("ALTER TABLE dbo.IcdIndexNode");
        sql.Should().NotContain("DROP TABLE");
    }

    [Fact]
    public void Cm3PersistenceCli_InvalidArgs_ReturnsExitCode2WithoutDefaultImport()
    {
        Cm3PersistenceCommand.CanHandle(["--cm3-import-index"]).Should().BeTrue();
        Cm3PersistenceCommand.CanHandle(["--cm3-activate-index"]).Should().BeTrue();
        Cm3PersistenceCommand.CanHandle(["--cm3-rollback-index"]).Should().BeTrue();
        Cm3PersistenceCommand.CanHandle(["--cm3-list-versions"]).Should().BeTrue();

        using var outW = new StringWriter();
        using var errW = new StringWriter();
        var code = Cm3PersistenceCommand.Run(["--cm3-import-index"], outW, errW);
        code.Should().Be(2);
    }

    private static string FindRepoRoot()
    {
        foreach (var seed in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(seed);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "ICD.MultiPathEngine.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("未找到仓库根目录。");
    }

    private static Cm3KnowledgeSnapshot CreateSyntheticSnapshot(string versionId, string sha, int rootId, string term)
    {
        var node = new Cm3KnowledgeNode(
            NodeId: rootId,
            ExcelRow: 2,
            ParentId: 0,
            Level: 0,
            RawChinese: term,
            RawEnglish: "Procedure",
            IndexName: term,
            PathSegment: term,
            OriginalPath: term,
            CodeText: "51.22",
            LeadTermStatus: "Lead",
            CodeExpression: new Cm3KnowledgeCodeExpression(
                Cm3CodeExpressionType.SingleCode, "51.22", "51.22", "51.22", ["51.22"], true, false, false),
            Directives: ImmutableArray<Cm3KnowledgeDirective>.Empty,
            QualityFlags: ImmutableArray<string>.Empty);

        return new Cm3KnowledgeSnapshot(
            new Cm3KnowledgeVersion(versionId, "CM3_INDEX", "cm3.xlsx", sha, 1024, "索引中英对照"),
            new Dictionary<int, Cm3KnowledgeNode> { [rootId] = node }.ToFrozenDictionary(),
            [rootId],
            FrozenDictionary<int, ImmutableArray<int>>.Empty,
            new Dictionary<int, ImmutableArray<int>> { [rootId] = [rootId] }.ToFrozenDictionary(),
            new Dictionary<string, ImmutableArray<Cm3KnowledgeTermHit>>(StringComparer.Ordinal)
            {
                [term] = [new Cm3KnowledgeTermHit(rootId, rootId, [rootId])]
            }.ToFrozenDictionary(StringComparer.Ordinal),
            FrozenSet<int>.Empty);
    }

    private sealed class CrossTypeRejectingDatasetQueryService : IDatasetQueryService
    {
        public Task<ActiveDatasetsStatusDto> GetActiveStatusAsync(CancellationToken ct)
            => Task.FromResult(new ActiveDatasetsStatusDto(null, null, 0, null, null, 0, "2.1.0"));

        public Task<DatasetQualityReportDto?> GetQualityReportAsync(long datasetVersionId, CancellationToken ct)
        {
            DatasetQueryService.ValidateDatasetType(datasetVersionId, "CM3_INDEX", "COMMON_INDEX");
            return Task.FromResult<DatasetQualityReportDto?>(null);
        }

        public Task<IndexNodePathDto?> GetNodePathAsync(int sourceId, long? datasetVersionId, CancellationToken ct)
        {
            if (datasetVersionId.HasValue)
                DatasetQueryService.ValidateDatasetType(datasetVersionId.Value, "CM3_INDEX", "COMMON_INDEX");
            return Task.FromResult<IndexNodePathDto?>(null);
        }

        public Task<IReadOnlyList<IndexNodeSummaryDto>> GetChildrenAsync(int sourceId, long? datasetVersionId, CancellationToken ct)
        {
            if (datasetVersionId.HasValue)
                DatasetQueryService.ValidateDatasetType(datasetVersionId.Value, "CM3_INDEX", "COMMON_INDEX");
            return Task.FromResult<IReadOnlyList<IndexNodeSummaryDto>>(Array.Empty<IndexNodeSummaryDto>());
        }

        public Task<IReadOnlyList<IndexNodeSummaryDto>> SearchNodesAsync(string keyword, int limit, long? datasetVersionId, CancellationToken ct)
        {
            if (datasetVersionId.HasValue)
                DatasetQueryService.ValidateDatasetType(datasetVersionId.Value, "CM3_INDEX", "COMMON_INDEX");
            return Task.FromResult<IReadOnlyList<IndexNodeSummaryDto>>(Array.Empty<IndexNodeSummaryDto>());
        }

        public Task<IReadOnlyList<ClinicalCodeDto>> GetClinicalBySubcategoryAsync(string subcategoryPrefix, long? datasetVersionId, CancellationToken ct)
        {
            if (datasetVersionId.HasValue)
                DatasetQueryService.ValidateDatasetType(datasetVersionId.Value, "CM3_INDEX", "CLINICAL_V2");
            return Task.FromResult<IReadOnlyList<ClinicalCodeDto>>(Array.Empty<ClinicalCodeDto>());
        }
    }

    private sealed class InMemoryCm3Store(Dictionary<long, Cm3KnowledgeSnapshot> snapshots, long activeVersionId) : ICm3KnowledgeStore
    {
        private long _activeId = activeVersionId;
        public bool ThrowOnLoad { get; set; }
        public int RollbackCalls { get; private set; }

        public Task<Cm3ImportSummary> ImportWorkbookAsync(string workbookPath, string versionCode, string importedBy, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<Cm3VersionInfo> ActivateVersionAsync(long datasetVersionId, CancellationToken ct = default)
        {
            _activeId = datasetVersionId;
            return Task.FromResult(MakeInfo(datasetVersionId, true));
        }

        public Task<Cm3VersionInfo> RollbackToVersionAsync(long targetVersionId, CancellationToken ct = default)
        {
            RollbackCalls++;
            _activeId = targetVersionId;
            return Task.FromResult(MakeInfo(targetVersionId, true));
        }

        public Task<IReadOnlyList<Cm3VersionInfo>> ListVersionsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<Cm3VersionInfo>>(snapshots.Keys.Select(id => MakeInfo(id, id == _activeId)).ToArray());

        public Task<Cm3KnowledgeSnapshot?> LoadSnapshotByVersionIdAsync(long datasetVersionId, CancellationToken ct = default)
        {
            if (ThrowOnLoad) throw new InvalidOperationException("Simulated DB timeout");
            return Task.FromResult(snapshots.TryGetValue(datasetVersionId, out var snap) ? snap : null);
        }

        public Task<Cm3KnowledgeSnapshot?> LoadActiveSnapshotAsync(CancellationToken ct = default)
            => LoadSnapshotByVersionIdAsync(_activeId, ct);

        private Cm3VersionInfo MakeInfo(long id, bool active)
        {
            var snap = snapshots[id];
            return new Cm3VersionInfo(id, "CM3_INDEX", snap.Version.VersionId, snap.Version.FileName,
                snap.Version.SheetName, snap.Version.Sha256, snap.NodesById.Count,
                active ? "Active" : "Archived", active, "test", DateTime.UtcNow, active ? DateTime.UtcNow : null);
        }
    }
}
