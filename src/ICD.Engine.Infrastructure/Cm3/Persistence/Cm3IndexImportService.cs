using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Cm3.Persistence;

/// <summary>
/// CM3 独立知识库持久化存储与版本治理服务（V1.0 §9.2–§9.3 / M3）：
/// - 物理写入 5 张独立 dbo.Cm3Index* 表，版本头复用 dbo.IcdDatasetVersion（DatasetType = 'CM3_INDEX'）；
/// - 同 DatasetType + VersionCode + SHA-256 且已 Validated/Active/Archived 时幂等复用；
/// - 同 VersionCode 但不同 SHA-256 严格拒绝覆盖；
/// - 源文件存在结构错误时 fail-closed，零数据库写入；
/// - 激活与回退严格限定 DatasetType = 'CM3_INDEX'，绝不触碰任何 ICD-10 诊断版本或诊断表。
/// </summary>
public sealed class Cm3IndexImportService : ICm3KnowledgeStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _connectionString;

    public Cm3IndexImportService(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public Cm3IndexImportService(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("数据库连接字符串不能为空。", nameof(connectionString));
        _connectionString = connectionString;
    }

    public async Task<Cm3ImportSummary> ImportWorkbookAsync(
        string workbookPath,
        string versionCode,
        string importedBy,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workbookPath))
            throw new ArgumentException("CM3 工作簿路径不能为空。", nameof(workbookPath));
        if (string.IsNullOrWhiteSpace(versionCode))
            throw new ArgumentException("版本号不能为空。", nameof(versionCode));
        if (!File.Exists(workbookPath))
            throw new FileNotFoundException("找不到指定的 CM3 工作簿文件。", workbookPath);

        var sw = Stopwatch.StartNew();
        var trimmedVersion = versionCode.Trim();
        var actor = string.IsNullOrWhiteSpace(importedBy) ? "Cm3ImportCli" : importedBy.Trim();

        // 1. 离线全量解析与结构校验（fail-closed：结构不合法绝不开启任何数据库事务）
        var loaded = Cm3IndexWorkbookLoader.Load(workbookPath);
        if (!loaded.Report.StructurallyValid || loaded.Snapshot is null)
        {
            var errCount = loaded.Report.Issues.Count(i => i.Severity == Cm3IssueSeverity.StructureError);
            throw new InvalidDataException($"CM3 索引工作簿结构校验未通过（结构错误数：{errCount}），已中止导入（fail-closed）。");
        }

        var snapshot = FileCm3KnowledgeSnapshotProvider.Adapt(loaded.Snapshot, loaded.Report);
        var sha256 = loaded.Snapshot.Source.Sha256;

        // 2. 预构建 5 张物理表批量写入数据
        var nodesTable = BuildNodesTable(0, snapshot);
        var closureTable = BuildClosureTable(0, snapshot);
        var codeExprTable = BuildCodeExpressionTable(0, snapshot);
        var directivesTable = BuildDirectivesTable(0, snapshot);
        var issuesTable = BuildQualityIssuesTable(0, loaded.Report);

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        // 3. 检查版本幂等与异 SHA 防覆盖
        var existing = await conn.QuerySingleOrDefaultAsync<Cm3VersionInfo>(@"
            SELECT Id, DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256,
                   RecordCount, ImportStatus, IsActive, ImportedBy, ImportedAt, ActivatedAt
            FROM dbo.IcdDatasetVersion
            WHERE DatasetType = @DatasetType AND VersionCode = @VersionCode;",
            new { DatasetType = ICm3KnowledgeStore.Cm3DatasetType, VersionCode = trimmedVersion });

        if (existing is not null)
        {
            if (!string.Equals(existing.FileHashSha256, sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"CM3 版本 '{trimmedVersion}' 已存在且 SHA-256 不一致（已存={existing.FileHashSha256}，本次={sha256}），拒绝覆盖。");
            }

            if (existing.ImportStatus is "Validated" or "Active" or "Archived")
            {
                var dbCounts = await GetPersistedCountsAsync(conn, null, existing.Id);
                if (dbCounts.Nodes != snapshot.NodesById.Count || dbCounts.Closures != closureTable.Rows.Count)
                {
                    throw new InvalidOperationException(
                        $"CM3 已存版本 Id={existing.Id} 的落库行数与源文件对账不符（DB Nodes={dbCounts.Nodes}, File={snapshot.NodesById.Count}）。");
                }

                sw.Stop();
                return new Cm3ImportSummary(
                    DatasetVersionId: existing.Id,
                    VersionCode: existing.VersionCode,
                    Sha256: existing.FileHashSha256,
                    IdempotentReused: true,
                    NodeCount: dbCounts.Nodes,
                    RootCount: snapshot.RootIds.Length,
                    ClosureCount: dbCounts.Closures,
                    CodeExpressionCount: dbCounts.CodeExpressions,
                    DirectiveCount: dbCounts.Directives,
                    QualityIssueCount: dbCounts.QualityIssues,
                    ImportStatus: existing.ImportStatus,
                    IsActive: existing.IsActive,
                    Elapsed: sw.Elapsed);
            }

            throw new InvalidOperationException(
                $"CM3 版本 '{trimmedVersion}' 当前处于异常状态 '{existing.ImportStatus}'，拒绝覆盖，请先人工核查或使用新版本号。");
        }

        // 4. 开启单一事务写入版本头与 5 张物理独立表
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var versionId = await conn.ExecuteScalarAsync<long>(@"
                INSERT INTO dbo.IcdDatasetVersion
                    (DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256, RecordCount, ImportStatus, IsActive, ImportedBy, Notes)
                VALUES
                    (@DatasetType, @VersionCode, @SourceFileName, @SheetName, @Sha256, @RecordCount, 'Importing', 0, @ImportedBy, @Notes);
                SELECT CAST(SCOPE_IDENTITY() AS BIGINT);",
                new
                {
                    DatasetType = ICm3KnowledgeStore.Cm3DatasetType,
                    VersionCode = trimmedVersion,
                    SourceFileName = loaded.Snapshot.Source.FileName,
                    SheetName = loaded.Snapshot.Source.SheetName,
                    Sha256 = sha256,
                    RecordCount = snapshot.NodesById.Count,
                    ImportedBy = actor,
                    Notes = $"CM3 M3 import: nodes={snapshot.NodesById.Count}, roots={snapshot.RootIds.Length}, closures={closureTable.Rows.Count}, issues={issuesTable.Rows.Count}"
                }, tx);

            StampVersionId(nodesTable, versionId);
            StampVersionId(closureTable, versionId);
            StampVersionId(codeExprTable, versionId);
            StampVersionId(directivesTable, versionId);
            StampVersionId(issuesTable, versionId);

            await BulkInsertAsync(conn, tx, "dbo.Cm3IndexNode", nodesTable, ct);
            await BulkInsertAsync(conn, tx, "dbo.Cm3IndexClosure", closureTable, ct);
            await BulkInsertAsync(conn, tx, "dbo.Cm3IndexCodeExpression", codeExprTable, ct);
            await BulkInsertAsync(conn, tx, "dbo.Cm3IndexDirective", directivesTable, ct);
            await BulkInsertAsync(conn, tx, "dbo.Cm3IndexQualityIssue", issuesTable, ct);

            // 5. 事务内全量对账校验
            var persisted = await GetPersistedCountsAsync(conn, tx, versionId);
            if (persisted.Nodes != nodesTable.Rows.Count ||
                persisted.Closures != closureTable.Rows.Count ||
                persisted.CodeExpressions != codeExprTable.Rows.Count ||
                persisted.Directives != directivesTable.Rows.Count ||
                persisted.QualityIssues != issuesTable.Rows.Count)
            {
                throw new InvalidOperationException("CM3 落库事务内计数对账不一致，已强制回滚。");
            }

            await conn.ExecuteAsync(
                "UPDATE dbo.IcdDatasetVersion SET ImportStatus = 'Validated' WHERE Id = @Id;",
                new { Id = versionId }, tx);

            await tx.CommitAsync(ct);
            sw.Stop();

            return new Cm3ImportSummary(
                DatasetVersionId: versionId,
                VersionCode: trimmedVersion,
                Sha256: sha256,
                IdempotentReused: false,
                NodeCount: persisted.Nodes,
                RootCount: snapshot.RootIds.Length,
                ClosureCount: persisted.Closures,
                CodeExpressionCount: persisted.CodeExpressions,
                DirectiveCount: persisted.Directives,
                QualityIssueCount: persisted.QualityIssues,
                ImportStatus: "Validated",
                IsActive: false,
                Elapsed: sw.Elapsed);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public Task<Cm3VersionInfo> ActivateVersionAsync(long datasetVersionId, CancellationToken ct = default)
        => SwitchActiveVersionCoreAsync(datasetVersionId, isRollback: false, ct);

    public Task<Cm3VersionInfo> RollbackToVersionAsync(long targetVersionId, CancellationToken ct = default)
        => SwitchActiveVersionCoreAsync(targetVersionId, isRollback: true, ct);

    public async Task<IReadOnlyList<Cm3VersionInfo>> ListVersionsAsync(CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        var rows = await conn.QueryAsync<Cm3VersionInfo>(@"
            SELECT Id, DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256,
                   RecordCount, ImportStatus, IsActive, ImportedBy, ImportedAt, ActivatedAt
            FROM dbo.IcdDatasetVersion
            WHERE DatasetType = @DatasetType
            ORDER BY Id DESC;",
            new { DatasetType = ICm3KnowledgeStore.Cm3DatasetType });
        return rows.ToArray();
    }

    public async Task<Cm3KnowledgeSnapshot?> LoadActiveSnapshotAsync(CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        var activeId = await conn.ExecuteScalarAsync<long?>(@"
            SELECT TOP 1 Id FROM dbo.IcdDatasetVersion
            WHERE DatasetType = @DatasetType AND IsActive = 1
            ORDER BY Id DESC;",
            new { DatasetType = ICm3KnowledgeStore.Cm3DatasetType });

        if (!activeId.HasValue) return null;
        return await LoadSnapshotCoreAsync(conn, activeId.Value, ct);
    }

    public async Task<Cm3KnowledgeSnapshot?> LoadSnapshotByVersionIdAsync(long datasetVersionId, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        return await LoadSnapshotCoreAsync(conn, datasetVersionId, ct);
    }

    private async Task<Cm3VersionInfo> SwitchActiveVersionCoreAsync(long targetVersionId, bool isRollback, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        // 回退或激活前，先完整从 DB 预加载并验证快照可用性（失败直接中止，不改动激活状态）
        var verifiedSnapshot = await LoadSnapshotCoreAsync(conn, targetVersionId, ct)
            ?? throw new KeyNotFoundException($"未找到 CM3 版本 Id={targetVersionId}。");
        if (verifiedSnapshot.NodesById.Count == 0)
            throw new InvalidOperationException($"CM3 版本 Id={targetVersionId} 无有效索引节点，拒绝激活。");

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var meta = await conn.QuerySingleOrDefaultAsync<Cm3VersionInfo>(@"
                SELECT Id, DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256,
                       RecordCount, ImportStatus, IsActive, ImportedBy, ImportedAt, ActivatedAt
                FROM dbo.IcdDatasetVersion
                WHERE Id = @Id;",
                new { Id = targetVersionId }, tx);

            if (meta is null)
                throw new KeyNotFoundException($"未找到数据集版本 Id={targetVersionId}。");

            if (!string.Equals(meta.DatasetType, ICm3KnowledgeStore.Cm3DatasetType, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"版本 Id={targetVersionId} 属于 '{meta.DatasetType}'，非 CM3_INDEX，禁止跨类型操作。", nameof(targetVersionId));

            if (meta.ImportStatus is not ("Validated" or "Active" or "Archived"))
                throw new InvalidOperationException($"CM3 版本 Id={targetVersionId} 状态为 '{meta.ImportStatus}'，不允许{(isRollback ? "回退" : "激活")}。");

            if (verifiedSnapshot.NodesById.Count != meta.RecordCount)
                throw new InvalidOperationException($"CM3 版本 Id={targetVersionId} 节点数对账异常（表={verifiedSnapshot.NodesById.Count}，头={meta.RecordCount}）。");

            // 仅归档当前 CM3_INDEX 激活版本，绝不触碰诊断版本
            await conn.ExecuteAsync(@"
                UPDATE dbo.IcdDatasetVersion
                SET IsActive = 0,
                    ImportStatus = CASE WHEN ImportStatus = 'Active' THEN 'Archived' ELSE ImportStatus END
                WHERE DatasetType = @DatasetType AND IsActive = 1 AND Id <> @TargetId;",
                new { DatasetType = ICm3KnowledgeStore.Cm3DatasetType, TargetId = targetVersionId }, tx);

            await conn.ExecuteAsync(@"
                UPDATE dbo.IcdDatasetVersion
                SET IsActive = 1,
                    ImportStatus = 'Active',
                    ActivatedAt = SYSUTCDATETIME()
                WHERE Id = @TargetId AND DatasetType = @DatasetType;",
                new { DatasetType = ICm3KnowledgeStore.Cm3DatasetType, TargetId = targetVersionId }, tx);

            var updated = await conn.QuerySingleAsync<Cm3VersionInfo>(@"
                SELECT Id, DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256,
                       RecordCount, ImportStatus, IsActive, ImportedBy, ImportedAt, ActivatedAt
                FROM dbo.IcdDatasetVersion
                WHERE Id = @Id;",
                new { Id = targetVersionId }, tx);

            await tx.CommitAsync(ct);
            return updated;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static async Task<Cm3KnowledgeSnapshot?> LoadSnapshotCoreAsync(SqlConnection conn, long versionId, CancellationToken ct)
    {
        var ver = await conn.QuerySingleOrDefaultAsync<Cm3VersionInfo>(@"
            SELECT Id, DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256,
                   RecordCount, ImportStatus, IsActive, ImportedBy, ImportedAt, ActivatedAt
            FROM dbo.IcdDatasetVersion
            WHERE Id = @Id;",
            new { Id = versionId });

        if (ver is null) return null;
        if (!string.Equals(ver.DatasetType, ICm3KnowledgeStore.Cm3DatasetType, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"DatasetVersionId={versionId} belongs to '{ver.DatasetType}', expected 'CM3_INDEX'.", nameof(versionId));

        var nodeRows = (await conn.QueryAsync<NodeRow>(new CommandDefinition(@"
            SELECT SourceId, ParentSourceId, [Level], ExcelRow, RawChinese, RawEnglish, IndexName,
                   PathSegment, OriginalPath, CodeText, LeadTermStatus, QualityFlagsJson
            FROM dbo.Cm3IndexNode
            WHERE DatasetVersionId = @VerId
            ORDER BY ExcelRow, SourceId;", new { VerId = versionId }, cancellationToken: ct))).ToList();

        if (nodeRows.Count == 0) return null;

        var codeRows = (await conn.QueryAsync<CodeExprRow>(new CommandDefinition(@"
            SELECT SourceId, ExpressionSeq, ExpressionType, RawCodeColumn, ChineseExpression, EnglishExpression,
                   CodeTokensJson, IsApproved, HasColumnConflict, IsColumnIncomplete
            FROM dbo.Cm3IndexCodeExpression
            WHERE DatasetVersionId = @VerId
            ORDER BY SourceId, ExpressionSeq;", new { VerId = versionId }, cancellationToken: ct))).ToList();

        var dirRows = (await conn.QueryAsync<DirectiveRow>(new CommandDefinition(@"
            SELECT SourceId, EdgeSeq, DirectiveType, SourceColumn, RawDirectiveText
            FROM dbo.Cm3IndexDirective
            WHERE DatasetVersionId = @VerId
            ORDER BY SourceId, EdgeSeq;", new { VerId = versionId }, cancellationToken: ct))).ToList();

        var closureRows = (await conn.QueryAsync<ClosureRow>(new CommandDefinition(@"
            SELECT DescendantSourceId, AncestorSourceId, Depth
            FROM dbo.Cm3IndexClosure
            WHERE DatasetVersionId = @VerId;", new { VerId = versionId }, cancellationToken: ct))).ToList();

        var codeByNode = codeRows
            .GroupBy(c => c.SourceId)
            .ToDictionary(g => g.Key, g => g.First());

        var dirsByNode = dirRows
            .GroupBy(d => d.SourceId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(x => x.EdgeSeq).Select(d => new Cm3KnowledgeDirective(
                    EdgeSeq: d.EdgeSeq,
                    Type: Enum.Parse<Cm3DirectiveType>(d.DirectiveType, ignoreCase: true),
                    Column: d.SourceColumn,
                    RawText: d.RawDirectiveText)).ToImmutableArray());

        var nodesById = new Dictionary<int, Cm3KnowledgeNode>(nodeRows.Count);
        var childrenMap = new Dictionary<int, List<int>>();
        var roots = new List<int>();
        var ambiguousIds = new HashSet<int>();

        foreach (var r in nodeRows)
        {
            var flags = DeserializeStringArray(r.QualityFlagsJson);
            if (flags.Any(f => string.Equals(f, nameof(Cm3IssueKind.AmbiguousPathCodes), StringComparison.Ordinal)))
                ambiguousIds.Add(r.SourceId);

            Cm3KnowledgeCodeExpression codeExpr;
            if (codeByNode.TryGetValue(r.SourceId, out var cRow))
            {
                codeExpr = new Cm3KnowledgeCodeExpression(
                    ExpressionType: Enum.Parse<Cm3CodeExpressionType>(cRow.ExpressionType, ignoreCase: true),
                    RawCodeColumn: cRow.RawCodeColumn,
                    ChineseExpression: cRow.ChineseExpression,
                    EnglishExpression: cRow.EnglishExpression,
                    CodeTokens: DeserializeStringArray(cRow.CodeTokensJson),
                    IsApproved: cRow.IsApproved,
                    HasColumnConflict: cRow.HasColumnConflict,
                    IsColumnIncomplete: cRow.IsColumnIncomplete);
            }
            else
            {
                codeExpr = new Cm3KnowledgeCodeExpression(
                    Cm3CodeExpressionType.Empty, r.CodeText, string.Empty, string.Empty,
                    ImmutableArray<string>.Empty, false, false, false);
            }

            var dirs = dirsByNode.TryGetValue(r.SourceId, out var dArr)
                ? dArr
                : ImmutableArray<Cm3KnowledgeDirective>.Empty;

            nodesById[r.SourceId] = new Cm3KnowledgeNode(
                NodeId: r.SourceId,
                ExcelRow: r.ExcelRow,
                ParentId: r.ParentSourceId,
                Level: r.Level,
                RawChinese: r.RawChinese,
                RawEnglish: r.RawEnglish,
                IndexName: r.IndexName,
                PathSegment: r.PathSegment,
                OriginalPath: r.OriginalPath,
                CodeText: r.CodeText,
                LeadTermStatus: r.LeadTermStatus,
                CodeExpression: codeExpr,
                Directives: dirs,
                QualityFlags: flags);

            if (r.ParentSourceId == 0)
            {
                roots.Add(r.SourceId);
            }
            else
            {
                if (!childrenMap.TryGetValue(r.ParentSourceId, out var list))
                {
                    list = new List<int>();
                    childrenMap[r.ParentSourceId] = list;
                }
                list.Add(r.SourceId);
            }
        }

        // 重建祖先路径（按 Depth 降序，根在前、自身在后）
        var ancestorPaths = closureRows
            .GroupBy(c => c.DescendantSourceId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(x => x.Depth).Select(x => x.AncestorSourceId).ToImmutableArray());

        // 若某些节点闭包缺失兜底自建
        foreach (var id in nodesById.Keys)
        {
            if (!ancestorPaths.ContainsKey(id))
                ancestorPaths[id] = [id];
        }

        // 重建词项倒排索引（与文件级快照一致）
        var termsMap = new Dictionary<string, List<Cm3KnowledgeTermHit>>(StringComparer.Ordinal);
        foreach (var node in nodesById.Values)
        {
            var path = ancestorPaths[node.NodeId];
            var rootId = path.IsEmpty ? node.NodeId : path[0];
            var hit = new Cm3KnowledgeTermHit(node.NodeId, rootId, path);

            AddTermHit(termsMap, node.PathSegment, hit);
            AddTermHit(termsMap, node.IndexName, hit);
            if (!string.IsNullOrWhiteSpace(node.CodeText))
                AddTermHit(termsMap, node.CodeText, hit);
        }

        var knowledgeVersion = new Cm3KnowledgeVersion(
            VersionId: $"CM3_INDEX:db:{ver.Id}:{ver.VersionCode}",
            DatasetType: ICm3KnowledgeStore.Cm3DatasetType,
            FileName: ver.SourceFileName,
            Sha256: ver.FileHashSha256,
            ByteLength: 0,
            SheetName: ver.SheetName ?? string.Empty);

        return new Cm3KnowledgeSnapshot(
            version: knowledgeVersion,
            nodesById: nodesById.ToFrozenDictionary(),
            rootIds: roots.ToImmutableArray(),
            childrenByParentId: childrenMap.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray()),
            ancestorPathsByNode: ancestorPaths.ToFrozenDictionary(),
            terms: termsMap.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.Ordinal),
            ambiguousPathNodeIds: ambiguousIds.ToFrozenSet());
    }

    private static void AddTermHit(Dictionary<string, List<Cm3KnowledgeTermHit>> map, string? term, Cm3KnowledgeTermHit hit)
    {
        if (string.IsNullOrWhiteSpace(term)) return;
        var key = term.Trim();
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<Cm3KnowledgeTermHit>();
            map[key] = list;
        }
        if (list.All(existing => existing.NodeId != hit.NodeId))
            list.Add(hit);
    }

    private static ImmutableArray<string> DeserializeStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ImmutableArray<string>.Empty;
        try
        {
            var arr = JsonSerializer.Deserialize<string[]>(json);
            return arr is null ? ImmutableArray<string>.Empty : arr.ToImmutableArray();
        }
        catch (JsonException)
        {
            return ImmutableArray<string>.Empty;
        }
    }

    private static async Task<PersistedCounts> GetPersistedCountsAsync(SqlConnection conn, SqlTransaction? tx, long versionId)
    {
        var nodes = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Cm3IndexNode WHERE DatasetVersionId = @Id;", new { Id = versionId }, tx);
        var closures = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Cm3IndexClosure WHERE DatasetVersionId = @Id;", new { Id = versionId }, tx);
        var codes = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Cm3IndexCodeExpression WHERE DatasetVersionId = @Id;", new { Id = versionId }, tx);
        var dirs = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Cm3IndexDirective WHERE DatasetVersionId = @Id;", new { Id = versionId }, tx);
        var issues = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Cm3IndexQualityIssue WHERE DatasetVersionId = @Id;", new { Id = versionId }, tx);
        return new PersistedCounts(nodes, closures, codes, dirs, issues);
    }

    private static async Task BulkInsertAsync(SqlConnection conn, SqlTransaction tx, string destinationTable, DataTable table, CancellationToken ct)
    {
        if (table.Rows.Count == 0) return;
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.Default, tx)
        {
            DestinationTableName = destinationTable,
            BatchSize = 5000,
            BulkCopyTimeout = 120
        };
        foreach (DataColumn col in table.Columns)
            bulk.ColumnMappings.Add(col.ColumnName, col.ColumnName);

        await bulk.WriteToServerAsync(table, ct);
    }

    private static void StampVersionId(DataTable table, long versionId)
    {
        foreach (DataRow row in table.Rows)
            row["DatasetVersionId"] = versionId;
    }

    private static DataTable BuildNodesTable(long versionId, Cm3KnowledgeSnapshot snapshot)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("ParentSourceId", typeof(int));
        dt.Columns.Add("Level", typeof(int));
        dt.Columns.Add("ExcelRow", typeof(int));
        dt.Columns.Add("RawChinese", typeof(string));
        dt.Columns.Add("RawEnglish", typeof(string));
        dt.Columns.Add("IndexName", typeof(string));
        dt.Columns.Add("PathSegment", typeof(string));
        dt.Columns.Add("OriginalPath", typeof(string));
        dt.Columns.Add("CodeText", typeof(string));
        dt.Columns.Add("LeadTermStatus", typeof(string));
        dt.Columns.Add("QualityFlagsJson", typeof(string));
        dt.Columns.Add("DataQualityStatus", typeof(string));

        foreach (var n in snapshot.NodesById.Values.OrderBy(x => x.ExcelRow))
        {
            var flagsJson = JsonSerializer.Serialize(n.QualityFlags, JsonOpts);
            var status = n.QualityFlags.IsEmpty ? "Normal" : "ReviewRequired";
            dt.Rows.Add(
                versionId, n.NodeId, n.ParentId, n.Level, n.ExcelRow,
                Truncate(n.RawChinese, 1000), Truncate(n.RawEnglish, 1000),
                Truncate(n.IndexName, 500), Truncate(n.PathSegment, 500),
                Truncate(n.OriginalPath, 1500), Truncate(n.CodeText, 200),
                Truncate(n.LeadTermStatus, 50), Truncate(flagsJson, 1000), status);
        }
        return dt;
    }

    private static DataTable BuildClosureTable(long versionId, Cm3KnowledgeSnapshot snapshot)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("DescendantSourceId", typeof(int));
        dt.Columns.Add("AncestorSourceId", typeof(int));
        dt.Columns.Add("Depth", typeof(int));

        foreach (var (descendantId, ancestorPath) in snapshot.AncestorPathsByNode)
        {
            var len = ancestorPath.Length;
            for (var i = 0; i < len; i++)
            {
                var ancestorId = ancestorPath[i];
                var depth = len - 1 - i; // 自身 Depth=0，父节点 Depth=1，以此类推
                dt.Rows.Add(versionId, descendantId, ancestorId, depth);
            }
        }
        return dt;
    }

    private static DataTable BuildCodeExpressionTable(long versionId, Cm3KnowledgeSnapshot snapshot)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("ExpressionSeq", typeof(int));
        dt.Columns.Add("ExpressionType", typeof(string));
        dt.Columns.Add("RawCodeColumn", typeof(string));
        dt.Columns.Add("ChineseExpression", typeof(string));
        dt.Columns.Add("EnglishExpression", typeof(string));
        dt.Columns.Add("CodeTokensJson", typeof(string));
        dt.Columns.Add("IsApproved", typeof(bool));
        dt.Columns.Add("HasColumnConflict", typeof(bool));
        dt.Columns.Add("IsColumnIncomplete", typeof(bool));
        dt.Columns.Add("ReviewStatus", typeof(string));

        foreach (var n in snapshot.NodesById.Values.OrderBy(x => x.ExcelRow))
        {
            var ce = n.CodeExpression;
            if (ce.ExpressionType == Cm3CodeExpressionType.Empty &&
                string.IsNullOrWhiteSpace(ce.RawCodeColumn) &&
                string.IsNullOrWhiteSpace(ce.ChineseExpression) &&
                string.IsNullOrWhiteSpace(ce.EnglishExpression))
                continue;

            dt.Rows.Add(
                versionId, n.NodeId, 1, ce.ExpressionType.ToString(),
                Truncate(ce.RawCodeColumn, 200), Truncate(ce.ChineseExpression, 200),
                Truncate(ce.EnglishExpression, 200), Truncate(JsonSerializer.Serialize(ce.CodeTokens, JsonOpts), 500),
                ce.IsApproved, ce.HasColumnConflict, ce.IsColumnIncomplete,
                ce.IsApproved ? "Approved" : "PendingReview");
        }
        return dt;
    }

    private static DataTable BuildDirectivesTable(long versionId, Cm3KnowledgeSnapshot snapshot)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("EdgeSeq", typeof(int));
        dt.Columns.Add("DirectiveType", typeof(string));
        dt.Columns.Add("SourceColumn", typeof(string));
        dt.Columns.Add("RawDirectiveText", typeof(string));
        dt.Columns.Add("TargetText", typeof(string));
        dt.Columns.Add("ParseStatus", typeof(string));
        dt.Columns.Add("TargetSourceId", typeof(int));
        dt.Columns.Add("CandidateTargetIdsJson", typeof(string));

        foreach (var n in snapshot.NodesById.Values.OrderBy(x => x.ExcelRow))
        {
            foreach (var d in n.Directives)
            {
                dt.Rows.Add(
                    versionId, n.NodeId, d.EdgeSeq, d.Type.ToString(),
                    Truncate(d.Column, 30), Truncate(d.RawText, 1000),
                    string.Empty, "Unresolved", DBNull.Value, "[]");
            }
        }
        return dt;
    }

    private static DataTable BuildQualityIssuesTable(long versionId, Cm3IndexReport report)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("IssueSeq", typeof(int));
        dt.Columns.Add("IssueKind", typeof(string));
        dt.Columns.Add("Severity", typeof(string));
        dt.Columns.Add("ExcelRow", typeof(int));
        dt.Columns.Add("SourceColumn", typeof(string));
        dt.Columns.Add("Message", typeof(string));
        dt.Columns.Add("EvidenceText", typeof(string));
        dt.Columns.Add("ReviewStatus", typeof(string));

        var seqBySource = new Dictionary<int, int>();
        foreach (var issue in report.Issues)
        {
            var sourceId = issue.NodeId ?? 0;
            var seq = seqBySource.GetValueOrDefault(sourceId) + 1;
            seqBySource[sourceId] = seq;

            var evidence = string.Join(" | ",
                new[] { issue.CodeText, issue.ChineseExpression, issue.EnglishExpression }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));

            dt.Rows.Add(
                versionId, sourceId, seq, issue.Kind.ToString(), issue.Severity.ToString(),
                issue.ExcelRow ?? 0, Truncate(issue.Column, 30),
                Truncate(issue.Detail, 1000), Truncate(evidence, 1000), "Open");
        }
        return dt;
    }

    private static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private sealed record PersistedCounts(int Nodes, int Closures, int CodeExpressions, int Directives, int QualityIssues);

    private sealed class NodeRow
    {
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
    }

    private sealed class CodeExprRow
    {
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
    }

    private sealed class DirectiveRow
    {
        public int SourceId { get; set; }
        public int EdgeSeq { get; set; }
        public string DirectiveType { get; set; } = string.Empty;
        public string SourceColumn { get; set; } = string.Empty;
        public string RawDirectiveText { get; set; } = string.Empty;
    }

    private sealed class ClosureRow
    {
        public int DescendantSourceId { get; set; }
        public int AncestorSourceId { get; set; }
        public int Depth { get; set; }
    }
}
