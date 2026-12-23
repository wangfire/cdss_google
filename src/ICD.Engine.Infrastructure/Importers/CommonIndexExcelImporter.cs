using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using ExcelDataReader;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Domain.Entities;
using ICD.Engine.Infrastructure.Parsing;
using ICD.Engine.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Importers;

public sealed class CommonIndexExcelImporter : ICommonIndexImporter
{
    private readonly string _connectionString;

    public CommonIndexExcelImporter(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task<ImportSummaryDto> ImportAsync(
        string excelFilePath,
        string versionCode,
        string importedBy,
        string? coldStartDraftOutputPath,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!File.Exists(excelFilePath))
            throw new FileNotFoundException($"Excel file not found: {excelFilePath}", excelFilePath);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var fileHash = ComputeSha256(excelFilePath);

        // 1. 流式读取 Excel 原始行
        var rawRows = new List<(int SourceId, string OrigZh, string? OrigEn, string RawIdxZh, string? Code, int Level, int ParentId, string FullPath, byte LeadStatus)>(52000);
        await using (var fs = File.OpenRead(excelFilePath))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var foundSheet = false;
            do
            {
                if (string.Equals(reader.Name, "ICD索引整理", StringComparison.OrdinalIgnoreCase) || reader.ResultsCount == 1)
                {
                    foundSheet = true;
                    var isHeader = true;
                    while (reader.Read())
                    {
                        if (isHeader)
                        {
                            isHeader = false;
                            continue;
                        }

                        var sidObj = reader.GetValue(0);
                        if (sidObj is null) continue;
                        var sid = Convert.ToInt32(sidObj);
                        var origZh = reader.GetValue(1)?.ToString()?.Trim() ?? string.Empty;
                        var origEn = reader.GetValue(2)?.ToString()?.Trim();
                        var rawIdxZh = reader.GetValue(3)?.ToString()?.Trim() ?? string.Empty;
                        var code = reader.GetValue(4)?.ToString()?.Trim();
                        var level = reader.GetValue(5) is null ? 0 : Convert.ToInt32(reader.GetValue(5));
                        var pid = reader.GetValue(6) is null ? 0 : Convert.ToInt32(reader.GetValue(6));
                        var fullPath = reader.GetValue(7)?.ToString()?.Trim() ?? string.Empty;
                        var leadStatus = reader.GetValue(8) is null ? (byte)0 : Convert.ToByte(reader.GetValue(8));

                        rawRows.Add((sid, origZh, origEn, rawIdxZh, string.IsNullOrWhiteSpace(code) ? null : code, level, pid, fullPath, leadStatus));
                    }
                    break;
                }
            } while (reader.NextResult());

            if (!foundSheet)
                throw new InvalidOperationException("Worksheet 'ICD索引整理' not found.");
        }

        // 检查 SourceId 唯一性（离线硬门禁 #1）
        var seenIds = new HashSet<int>(rawRows.Count);
        var dupIds = new List<int>();
        var parentIdSet = new HashSet<int>(rawRows.Count);
        foreach (var r in rawRows)
        {
            if (!seenIds.Add(r.SourceId)) dupIds.Add(r.SourceId);
            if (r.ParentId != 0) parentIdSet.Add(r.ParentId);
        }
        if (dupIds.Count > 0)
            throw new InvalidOperationException($"Duplicate SourceId detected in Excel: {string.Join(",", dupIds.Take(10))}");

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            // 若存在同 VersionCode 的旧记录先清除（支持重复幂等导入测试）
            var existingId = await conn.ExecuteScalarAsync<long?>(
                "SELECT Id FROM dbo.IcdDatasetVersion WHERE DatasetType = 'COMMON_INDEX' AND VersionCode = @VersionCode",
                new { VersionCode = versionCode }, tx);

            if (existingId.HasValue)
            {
                await CleanupExistingVersionAsync(conn, tx, existingId.Value, ct);
            }

            var datasetVersionId = await conn.ExecuteScalarAsync<long>(@"
                INSERT INTO dbo.IcdDatasetVersion
                    (DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256, RecordCount, ImportStatus, IsActive, ImportedBy)
                OUTPUT INSERTED.Id
                VALUES
                    ('COMMON_INDEX', @VersionCode, @SourceFileName, N'ICD索引整理', @Hash, @Count, 'Importing', 0, @ImportedBy);",
                new
                {
                    VersionCode = versionCode,
                    SourceFileName = Path.GetFileName(excelFilePath),
                    Hash = fileHash,
                    Count = rawRows.Count,
                    ImportedBy = importedBy
                }, tx);

            // 2. 清洗节点与拆解编码
            var nodes = new List<IcdIndexNode>(rawRows.Count);
            var codes = new List<IcdIndexNodeCode>(rawRows.Count);

            foreach (var r in rawRows)
            {
                var isLeaf = !parentIdSet.Contains(r.SourceId);
                var cleaned = IndexTextCleaningParser.Parse(r.RawIdxZh, r.OrigEn, r.Code, r.Level, isLeaf);

                nodes.Add(new IcdIndexNode
                {
                    DatasetVersionId = datasetVersionId,
                    SourceId = r.SourceId,
                    ParentSourceId = r.ParentId,
                    Level = r.Level,
                    OriginalNameZh = r.OrigZh,
                    OriginalNameEn = r.OrigEn,
                    RawIndexNameZh = r.RawIdxZh,
                    CleanNameZh = cleaned.CleanNameZh,
                    CleanNameEn = cleaned.CleanNameEn,
                    NonEssentialModifiersJson = cleaned.NonEssentialModifiersJson,
                    BracketSynonymsJson = cleaned.BracketSynonymsJson,
                    RawCode = r.Code,
                    FullPathText = r.FullPath,
                    LeadTermStatus = r.LeadStatus,
                    NodeType = cleaned.NodeType,
                    RedirectType = cleaned.RedirectType,
                    RedirectTargetText = cleaned.RedirectTargetText,
                    HasNec = cleaned.HasNec,
                    HasNos = cleaned.HasNos,
                    IsLeaf = isLeaf,
                    DataQualityStatus = "Normal"
                });

                var splitCodes = IndexCodeSplitter.SplitIndexCodes(datasetVersionId, r.SourceId, r.Code);
                if (splitCodes.Count > 0)
                    codes.AddRange(splitCodes);
            }

            // 3. 构建树闭包、转引有向边、语义标签与 8 项离线质检
            var treeReport = IndexClosureBuilder.BuildAndValidate(datasetVersionId, nodes);
            var redirectEdges = RedirectGraphResolver.ResolveAll(datasetVersionId, nodes);
            var semanticTags = NodeSemanticTagAutoTagger.GenerateTags(datasetVersionId, nodes);
            var qualitySummary = KnowledgeQualityChecker.RunAllChecks(datasetVersionId, nodes, treeReport, redirectEdges, semanticTags);

            // 4. 批量入库 (SqlBulkCopy)
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNode", BuildNodeTable(nodes), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNodeCode", BuildNodeCodeTable(codes), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNodeClosure", BuildClosureTable(treeReport.Closures), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexRedirectEdge", BuildRedirectEdgeTable(redirectEdges), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNodeSemanticTag", BuildSemanticTagTable(semanticTags), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IndexDataQualityIssue", BuildQualityIssueTable(qualitySummary.Issues), ct);

            var finalStatus = (qualitySummary.CycleCount > 0 || qualitySummary.OrphanCount > 0) ? "Failed" : "Validated";
            await conn.ExecuteAsync(
                "UPDATE dbo.IcdDatasetVersion SET ImportStatus = @Status, Notes = @Notes WHERE Id = @Id;",
                new
                {
                    Status = finalStatus,
                    Notes = $"EmptyLeaf={qualitySummary.EmptyLeafCount}, SuspectCrossTaxon={qualitySummary.SuspectCrossTaxonCount}, RedirectUnresolved={qualitySummary.RedirectUnresolvedCount}, RedirectAmbiguous={qualitySummary.RedirectAmbiguousCount}, TagConflicts={qualitySummary.SemanticTagConflictCount}",
                    Id = datasetVersionId
                }, tx);

            await tx.CommitAsync(ct);

            // 5. 导出冷启动词典草稿（步骤 7）
            if (!string.IsNullOrWhiteSpace(coldStartDraftOutputPath))
            {
                var bundle = ColdStartDraftExporter.BuildFromCommonIndex(versionCode, nodes);
                ColdStartDraftExporter.WriteToFile(coldStartDraftOutputPath, bundle);
            }

            sw.Stop();
            return new ImportSummaryDto(
                datasetVersionId,
                "COMMON_INDEX",
                versionCode,
                Path.GetFileName(excelFilePath),
                fileHash,
                nodes.Count,
                codes.Count,
                treeReport.Closures.Count,
                redirectEdges.Count,
                redirectEdges.Count(e => e.ResolutionStatus == "Resolved"),
                redirectEdges.Count(e => e.ResolutionStatus == "ExternalTable"),
                redirectEdges.Count(e => e.ResolutionStatus == "Ambiguous"),
                redirectEdges.Count(e => e.ResolutionStatus == "Unresolved"),
                semanticTags.Count,
                qualitySummary.Issues.Count,
                coldStartDraftOutputPath,
                sw.Elapsed);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    internal static async Task CleanupExistingVersionAsync(SqlConnection conn, SqlTransaction tx, long versionId, CancellationToken ct)
    {
        const string sql = @"
            DELETE FROM dbo.IndexDataQualityIssue WHERE DatasetVersionId = @Id;
            DELETE FROM dbo.IcdIndexNodeSemanticTag WHERE DatasetVersionId = @Id;
            DELETE FROM dbo.IcdIndexRedirectEdge WHERE DatasetVersionId = @Id;
            DELETE FROM dbo.IcdIndexNodeClosure WHERE DatasetVersionId = @Id;
            DELETE FROM dbo.IcdIndexNodeCode WHERE DatasetVersionId = @Id;
            DELETE FROM dbo.IcdIndexNode WHERE DatasetVersionId = @Id;
            DELETE FROM dbo.IcdDatasetVersion WHERE Id = @Id;";
        await conn.ExecuteAsync(new CommandDefinition(sql, new { Id = versionId }, tx, cancellationToken: ct));
    }

    internal static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    internal static DataTable BuildNodeTable(List<IcdIndexNode> nodes)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("ParentSourceId", typeof(int));
        dt.Columns.Add("Level", typeof(int));
        dt.Columns.Add("OriginalNameZh", typeof(string));
        dt.Columns.Add("OriginalNameEn", typeof(string));
        dt.Columns.Add("RawIndexNameZh", typeof(string));
        dt.Columns.Add("CleanNameZh", typeof(string));
        dt.Columns.Add("CleanNameEn", typeof(string));
        dt.Columns.Add("NonEssentialModifiersJson", typeof(string));
        dt.Columns.Add("BracketSynonymsJson", typeof(string));
        dt.Columns.Add("RawCode", typeof(string));
        dt.Columns.Add("FullPathText", typeof(string));
        dt.Columns.Add("LeadTermStatus", typeof(byte));
        dt.Columns.Add("NodeType", typeof(byte));
        dt.Columns.Add("RedirectType", typeof(byte));
        dt.Columns.Add("RedirectTargetText", typeof(string));
        dt.Columns.Add("HasNec", typeof(bool));
        dt.Columns.Add("HasNos", typeof(bool));
        dt.Columns.Add("IsLeaf", typeof(bool));
        dt.Columns.Add("DataQualityStatus", typeof(string));

        foreach (var n in nodes)
        {
            dt.Rows.Add(
                n.DatasetVersionId, n.SourceId, n.ParentSourceId, n.Level,
                n.OriginalNameZh, (object?)n.OriginalNameEn ?? DBNull.Value,
                n.RawIndexNameZh, n.CleanNameZh, (object?)n.CleanNameEn ?? DBNull.Value,
                (object?)n.NonEssentialModifiersJson ?? DBNull.Value,
                (object?)n.BracketSynonymsJson ?? DBNull.Value,
                (object?)n.RawCode ?? DBNull.Value, n.FullPathText, n.LeadTermStatus,
                (byte)n.NodeType, (byte)n.RedirectType,
                (object?)n.RedirectTargetText ?? DBNull.Value,
                n.HasNec, n.HasNos, n.IsLeaf, n.DataQualityStatus);
        }
        return dt;
    }

    internal static DataTable BuildNodeCodeTable(List<IcdIndexNodeCode> codes)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("GroupNo", typeof(int));
        dt.Columns.Add("RawGroupCode", typeof(string));
        dt.Columns.Add("CodeForm", typeof(byte));
        dt.Columns.Add("PrimaryCode", typeof(string));
        dt.Columns.Add("SecondaryCode", typeof(string));
        dt.Columns.Add("Category3Prefix", typeof(string));
        dt.Columns.Add("SubcategoryPrefix", typeof(string));
        dt.Columns.Add("IsIncomplete", typeof(bool));

        foreach (var c in codes)
        {
            dt.Rows.Add(
                c.DatasetVersionId, c.SourceId, c.GroupNo, c.RawGroupCode,
                (byte)c.CodeForm, c.PrimaryCode, (object?)c.SecondaryCode ?? DBNull.Value,
                c.Category3Prefix, c.SubcategoryPrefix, c.IsIncomplete);
        }
        return dt;
    }

    internal static DataTable BuildClosureTable(IReadOnlyList<IcdIndexNodeClosure> closures)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("AncestorSourceId", typeof(int));
        dt.Columns.Add("DescendantSourceId", typeof(int));
        dt.Columns.Add("Depth", typeof(int));

        foreach (var c in closures)
            dt.Rows.Add(c.DatasetVersionId, c.AncestorSourceId, c.DescendantSourceId, c.Depth);
        return dt;
    }

    internal static DataTable BuildRedirectEdgeTable(IReadOnlyList<IcdIndexRedirectEdge> edges)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("EdgeSeq", typeof(int));
        dt.Columns.Add("RedirectType", typeof(byte));
        dt.Columns.Add("RawTargetText", typeof(string));
        dt.Columns.Add("TargetPathTokensJson", typeof(string));
        dt.Columns.Add("TargetKind", typeof(string));
        dt.Columns.Add("TargetSourceId", typeof(int));
        dt.Columns.Add("TargetExternalTable", typeof(string));
        dt.Columns.Add("ResolutionStatus", typeof(string));
        dt.Columns.Add("CandidateTargetIdsJson", typeof(string));
        dt.Columns.Add("ReviewStatus", typeof(string));

        foreach (var e in edges)
        {
            dt.Rows.Add(
                e.DatasetVersionId, e.SourceId, e.EdgeSeq, (byte)e.RedirectType,
                e.RawTargetText, e.TargetPathTokensJson, e.TargetKind,
                (object?)e.TargetSourceId ?? DBNull.Value,
                (object?)e.TargetExternalTable ?? DBNull.Value,
                e.ResolutionStatus,
                (object?)e.CandidateTargetIdsJson ?? DBNull.Value,
                e.ReviewStatus);
        }
        return dt;
    }

    internal static DataTable BuildSemanticTagTable(IReadOnlyList<IcdIndexNodeSemanticTag> tags)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("TagCategory", typeof(string));
        dt.Columns.Add("TagValue", typeof(string));
        dt.Columns.Add("TriggerSource", typeof(string));
        dt.Columns.Add("EvidenceText", typeof(string));
        dt.Columns.Add("Confidence", typeof(decimal));
        dt.Columns.Add("ReviewStatus", typeof(string));

        foreach (var t in tags)
        {
            dt.Rows.Add(t.DatasetVersionId, t.SourceId, t.TagCategory, t.TagValue,
                t.TriggerSource, t.EvidenceText, t.Confidence, t.ReviewStatus);
        }
        return dt;
    }

    internal static DataTable BuildQualityIssueTable(IReadOnlyList<IndexDataQualityIssue> issues)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("SourceId", typeof(int));
        dt.Columns.Add("ParentSourceId", typeof(int));
        dt.Columns.Add("IssueType", typeof(string));
        dt.Columns.Add("Severity", typeof(string));
        dt.Columns.Add("Description", typeof(string));
        dt.Columns.Add("EvidenceJson", typeof(string));
        dt.Columns.Add("ResolutionStatus", typeof(string));

        foreach (var i in issues)
        {
            dt.Rows.Add(
                i.DatasetVersionId, i.SourceId, (object?)i.ParentSourceId ?? DBNull.Value,
                i.IssueType, i.Severity, i.Description,
                (object?)i.EvidenceJson ?? DBNull.Value, i.ResolutionStatus);
        }
        return dt;
    }
}
