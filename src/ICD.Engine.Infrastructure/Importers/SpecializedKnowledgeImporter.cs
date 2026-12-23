using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using ExcelDataReader;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Entities;
using ICD.Engine.Infrastructure.Parsing;
using ICD.Engine.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Importers;

/// <summary>
/// Phase 2 专业知识表统一导入器（幂等建表 + 5 套专业知识入库并激活）。
/// </summary>
public sealed partial class SpecializedKnowledgeImporter : ISpecializedKnowledgeImporter
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _connectionString;

    public SpecializedKnowledgeImporter(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task EnsureSchemaAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string ddl = @"
IF OBJECT_ID(N'dbo.IcdNeoplasmEntry', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdNeoplasmEntry (
        Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId BIGINT NOT NULL,
        RowSeq INT NOT NULL,
        ParentRowSeq INT NOT NULL,
        [Level] INT NOT NULL,
        RawSiteNameZh NVARCHAR(500) NOT NULL,
        CleanSiteNameZh NVARCHAR(300) NOT NULL,
        SiteNameEn NVARCHAR(500) NULL,
        FullSitePath NVARCHAR(1000) NOT NULL,
        AliasesJson NVARCHAR(MAX) NULL,
        RedirectTargetText NVARCHAR(300) NULL,
        MalignantPrimaryCode NVARCHAR(32) NULL,
        MalignantSecondaryCode NVARCHAR(32) NULL,
        InSituCode NVARCHAR(32) NULL,
        BenignCode NVARCHAR(32) NULL,
        UncertainCode NVARCHAR(32) NULL
    );
    CREATE INDEX IX_IcdNeoplasmEntry_Version ON dbo.IcdNeoplasmEntry (DatasetVersionId, RowSeq);
END;

IF OBJECT_ID(N'dbo.IcdMorphologyTerm', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdMorphologyTerm (
        Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId BIGINT NOT NULL,
        MorphologyCode NVARCHAR(32) NOT NULL,
        BehaviorDigit NVARCHAR(8) NOT NULL,
        TermNameZh NVARCHAR(300) NOT NULL,
        CleanTermNameZh NVARCHAR(300) NOT NULL
    );
    CREATE INDEX IX_IcdMorphologyTerm_Version ON dbo.IcdMorphologyTerm (DatasetVersionId);
END;

IF OBJECT_ID(N'dbo.IcdDrugChemicalEntry', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdDrugChemicalEntry (
        Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId BIGINT NOT NULL,
        RowSeq INT NOT NULL,
        ParentRowSeq INT NOT NULL,
        [Level] INT NOT NULL,
        RawNameZh NVARCHAR(500) NOT NULL,
        CleanNameZh NVARCHAR(300) NOT NULL,
        AliasesJson NVARCHAR(MAX) NULL,
        NameEn NVARCHAR(500) NULL,
        FullPathText NVARCHAR(1000) NOT NULL,
        PoisoningCode NVARCHAR(32) NULL,
        AccidentalCode NVARCHAR(32) NULL,
        SelfHarmCode NVARCHAR(32) NULL,
        UndeterminedCode NVARCHAR(32) NULL,
        AdverseEffectCode NVARCHAR(32) NULL
    );
    CREATE INDEX IX_IcdDrugChemicalEntry_Version ON dbo.IcdDrugChemicalEntry (DatasetVersionId, RowSeq);
END;

IF OBJECT_ID(N'dbo.IcdAbortionEntry', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdAbortionEntry (
        Id BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId BIGINT NOT NULL,
        RowSeq INT NOT NULL,
        ParentRowSeq INT NOT NULL,
        [Level] INT NOT NULL,
        RawNameZh NVARCHAR(500) NOT NULL,
        CleanNameZh NVARCHAR(300) NOT NULL,
        NameEn NVARCHAR(500) NULL,
        FullPathText NVARCHAR(1000) NOT NULL,
        AliasesJson NVARCHAR(MAX) NULL,
        CompleteSuffix NVARCHAR(16) NULL,
        IncompleteSuffix NVARCHAR(16) NULL,
        SubsequentO08Suffix NVARCHAR(16) NULL
    );
    CREATE INDEX IX_IcdAbortionEntry_Version ON dbo.IcdAbortionEntry (DatasetVersionId, RowSeq);
END;";
        await conn.ExecuteAsync(new CommandDefinition(ddl, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ImportSummaryDto>> ImportAllPhase2Async(string knowledgeDirectory, string importedBy, CancellationToken ct)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        await EnsureSchemaAsync(ct);

        var summaries = new List<ImportSummaryDto>
        {
            await ImportNeoplasmAsync(Path.Combine(knowledgeDirectory, "肿瘤索引表.xlsx"), "NEO-V2.0", importedBy, ct),
            await ImportMorphologyAsync(Path.Combine(knowledgeDirectory, "肿瘤形态学字典表.xlsx"), "MORPH-V2.0", importedBy, ct),
            await ImportDrugChemicalAsync(Path.Combine(knowledgeDirectory, "药物和化学制剂表.xlsx"), "DRUG-V2.0", importedBy, ct),
            await ImportAbortionAsync(Path.Combine(knowledgeDirectory, "流产索引表.xlsx"), "ABORT-V2.0", importedBy, ct),
            await ImportExternalCauseTreeAsync(Path.Combine(knowledgeDirectory, "损伤的外部原因索引.xlsx"), "EXT-CAUSE-V2.0", importedBy, ct)
        };
        return summaries;
    }

    private async Task<ImportSummaryDto> ImportNeoplasmAsync(string filePath, string versionCode, string importedBy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        EnsureFile(filePath);
        var fileHash = CommonIndexExcelImporter.ComputeSha256(filePath);

        var entries = new List<IcdNeoplasmEntry>(1600);
        var stack = new Stack<(int RowSeq, int Level, string CleanName)>();

        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var rowIdx = 0;
            var rowSeq = 0;
            while (reader.Read())
            {
                rowIdx++;
                if (rowIdx <= 2) continue;

                var rawZh = reader.GetValue(0)?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(rawZh)) continue;

                rowSeq++;
                var (level, stripped) = StripLeadingDashes(rawZh);
                var siteEn = TrimOrNull(reader.GetValue(1)?.ToString());
                var redirect = ExtractRedirectTarget(stripped, out var beforeRedirect);
                var cleanSite = CleanSpecializedSiteName(beforeRedirect);
                var aliases = ExtractAliasesAndVariants(beforeRedirect, cleanSite);

                while (stack.Count > 0 && stack.Peek().Level >= level)
                    stack.Pop();

                var parentSeq = stack.Count > 0 ? stack.Peek().RowSeq : 0;
                var fullPath = stack.Count > 0
                    ? string.Join("$", stack.Reverse().Select(s => s.CleanName).Append(cleanSite))
                    : cleanSite;

                stack.Push((rowSeq, level, cleanSite));

                entries.Add(new IcdNeoplasmEntry
                {
                    RowSeq = rowSeq,
                    ParentRowSeq = parentSeq,
                    Level = level,
                    RawSiteNameZh = rawZh,
                    CleanSiteNameZh = cleanSite,
                    SiteNameEn = siteEn,
                    FullSitePath = fullPath,
                    AliasesJson = aliases.Count == 0 ? null : JsonSerializer.Serialize(aliases, JsonOpts),
                    RedirectTargetText = redirect,
                    MalignantPrimaryCode = CleanSpecializedCode(reader.GetValue(2)?.ToString()),
                    MalignantSecondaryCode = CleanSpecializedCode(reader.GetValue(3)?.ToString()),
                    InSituCode = CleanSpecializedCode(reader.GetValue(4)?.ToString()),
                    BenignCode = CleanSpecializedCode(reader.GetValue(5)?.ToString()),
                    UncertainCode = CleanSpecializedCode(reader.GetValue(6)?.ToString())
                });
            }
        }

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            const string dsType = "NEOPLASM_INDEX";
            await CleanupSimpleDatasetAsync(conn, tx, dsType, versionCode, "dbo.IcdNeoplasmEntry", ct);
            var verId = await InsertAndActivateVersionAsync(conn, tx, dsType, versionCode, Path.GetFileName(filePath), "Sheet1", fileHash, entries.Count, importedBy);
            foreach (var e in entries) e.DatasetVersionId = verId;
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdNeoplasmEntry", BuildNeoplasmTable(entries), ct);
            await tx.CommitAsync(ct);
            sw.Stop();
            return BuildSummary(verId, dsType, versionCode, filePath, fileHash, entries.Count, sw.Elapsed);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    private async Task<ImportSummaryDto> ImportMorphologyAsync(string filePath, string versionCode, string importedBy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        EnsureFile(filePath);
        var fileHash = CommonIndexExcelImporter.ComputeSha256(filePath);

        var terms = new List<IcdMorphologyTerm>(1500);
        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var rowIdx = 0;
            while (reader.Read())
            {
                rowIdx++;
                if (rowIdx == 1) continue;

                var code = reader.GetValue(0)?.ToString()?.Trim();
                var name = reader.GetValue(1)?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name)) continue;

                var slashIdx = code.IndexOf('/');
                var behavior = slashIdx >= 0 && slashIdx + 1 < code.Length ? code[(slashIdx + 1)..].Trim() : "";
                if (behavior.Length > 1) behavior = behavior[..1];

                var cleanName = CleanSpecializedSiteName(name);
                terms.Add(new IcdMorphologyTerm
                {
                    MorphologyCode = code,
                    BehaviorDigit = behavior,
                    TermNameZh = name,
                    CleanTermNameZh = cleanName
                });
            }
        }

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            const string dsType = "MORPHOLOGY_DICT";
            await CleanupSimpleDatasetAsync(conn, tx, dsType, versionCode, "dbo.IcdMorphologyTerm", ct);
            var verId = await InsertAndActivateVersionAsync(conn, tx, dsType, versionCode, Path.GetFileName(filePath), "Sheet1", fileHash, terms.Count, importedBy);
            foreach (var t in terms) t.DatasetVersionId = verId;
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdMorphologyTerm", BuildMorphologyTable(terms), ct);
            await tx.CommitAsync(ct);
            sw.Stop();
            return BuildSummary(verId, dsType, versionCode, filePath, fileHash, terms.Count, sw.Elapsed);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    private async Task<ImportSummaryDto> ImportDrugChemicalAsync(string filePath, string versionCode, string importedBy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        EnsureFile(filePath);
        var fileHash = CommonIndexExcelImporter.ComputeSha256(filePath);

        var entries = new List<IcdDrugChemicalEntry>(5700);
        var stack = new Stack<(int RowSeq, int Level, string CleanName)>();

        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var rowIdx = 0;
            var rowSeq = 0;
            while (reader.Read())
            {
                rowIdx++;
                if (rowIdx <= 2) continue;

                var rawZh = reader.GetValue(0)?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(rawZh)) continue;

                rowSeq++;
                var (level, stripped) = StripLeadingDashes(rawZh);
                var nameEn = TrimOrNull(reader.GetValue(1)?.ToString());

                // 拆分 "1605(农药) – 现译名 对硫磷"
                var aliases = new List<string>();
                var currentTranslation = ExtractCurrentTranslation(stripped, out var primaryPart);
                if (!string.IsNullOrWhiteSpace(currentTranslation))
                {
                    var cleanCur = CleanSpecializedSiteName(currentTranslation);
                    AddUnique(aliases, cleanCur);
                    AddRangeUnique(aliases, ExtractAliasesAndVariants(currentTranslation, cleanCur));
                }

                var redirect = ExtractRedirectTarget(primaryPart, out var beforeRedirect);
                if (!string.IsNullOrWhiteSpace(redirect))
                    AddUnique(aliases, CleanSpecializedSiteName(redirect));

                var cleanName = CleanSpecializedSiteName(beforeRedirect);
                AddRangeUnique(aliases, ExtractAliasesAndVariants(beforeRedirect, cleanName));

                while (stack.Count > 0 && stack.Peek().Level >= level)
                    stack.Pop();

                var parentSeq = stack.Count > 0 ? stack.Peek().RowSeq : 0;
                var fullPath = stack.Count > 0
                    ? string.Join("$", stack.Reverse().Select(s => s.CleanName).Append(cleanName))
                    : cleanName;

                stack.Push((rowSeq, level, cleanName));

                entries.Add(new IcdDrugChemicalEntry
                {
                    RowSeq = rowSeq,
                    ParentRowSeq = parentSeq,
                    Level = level,
                    RawNameZh = rawZh,
                    CleanNameZh = cleanName,
                    AliasesJson = aliases.Count == 0 ? null : JsonSerializer.Serialize(aliases, JsonOpts),
                    NameEn = nameEn,
                    FullPathText = fullPath,
                    PoisoningCode = CleanSpecializedCode(reader.GetValue(2)?.ToString()),
                    AccidentalCode = CleanSpecializedCode(reader.GetValue(3)?.ToString()),
                    SelfHarmCode = CleanSpecializedCode(reader.GetValue(4)?.ToString()),
                    UndeterminedCode = CleanSpecializedCode(reader.GetValue(5)?.ToString()),
                    AdverseEffectCode = CleanSpecializedCode(reader.GetValue(6)?.ToString())
                });
            }
        }

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            const string dsType = "DRUG_TABLE";
            await CleanupSimpleDatasetAsync(conn, tx, dsType, versionCode, "dbo.IcdDrugChemicalEntry", ct);
            var verId = await InsertAndActivateVersionAsync(conn, tx, dsType, versionCode, Path.GetFileName(filePath), "Sheet1", fileHash, entries.Count, importedBy);
            foreach (var e in entries) e.DatasetVersionId = verId;
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdDrugChemicalEntry", BuildDrugTable(entries), ct);
            await tx.CommitAsync(ct);
            sw.Stop();
            return BuildSummary(verId, dsType, versionCode, filePath, fileHash, entries.Count, sw.Elapsed);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    private async Task<ImportSummaryDto> ImportAbortionAsync(string filePath, string versionCode, string importedBy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        EnsureFile(filePath);
        var fileHash = CommonIndexExcelImporter.ComputeSha256(filePath);

        var entries = new List<IcdAbortionEntry>(80);
        var stack = new Stack<(int RowSeq, int Level, string CleanName)>();

        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var rowIdx = 0;
            var rowSeq = 0;
            while (reader.Read())
            {
                rowIdx++;
                if (rowIdx <= 2) continue;

                var rawZh = reader.GetValue(0)?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(rawZh)) continue;

                rowSeq++;
                var (level, stripped) = StripLeadingDashes(rawZh);
                var nameEn = TrimOrNull(reader.GetValue(1)?.ToString());
                var cleanName = CleanSpecializedSiteName(stripped);
                var aliases = ExtractAliasesAndVariants(stripped, cleanName);

                while (stack.Count > 0 && stack.Peek().Level >= level)
                    stack.Pop();

                var parentSeq = stack.Count > 0 ? stack.Peek().RowSeq : 0;
                var fullPath = stack.Count > 0
                    ? string.Join("$", stack.Reverse().Select(s => s.CleanName).Append(cleanName))
                    : cleanName;

                stack.Push((rowSeq, level, cleanName));

                entries.Add(new IcdAbortionEntry
                {
                    RowSeq = rowSeq,
                    ParentRowSeq = parentSeq,
                    Level = level,
                    RawNameZh = rawZh,
                    CleanNameZh = cleanName,
                    NameEn = nameEn,
                    FullPathText = fullPath,
                    AliasesJson = aliases.Count == 0 ? null : JsonSerializer.Serialize(aliases, JsonOpts),
                    CompleteSuffix = TrimOrNull(reader.GetValue(2)?.ToString()),
                    IncompleteSuffix = TrimOrNull(reader.GetValue(3)?.ToString()),
                    SubsequentO08Suffix = TrimOrNull(reader.GetValue(4)?.ToString())
                });
            }
        }

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            const string dsType = "ABORTION_INDEX";
            await CleanupSimpleDatasetAsync(conn, tx, dsType, versionCode, "dbo.IcdAbortionEntry", ct);
            var verId = await InsertAndActivateVersionAsync(conn, tx, dsType, versionCode, Path.GetFileName(filePath), "Sheet1", fileHash, entries.Count, importedBy);
            foreach (var e in entries) e.DatasetVersionId = verId;
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdAbortionEntry", BuildAbortionTable(entries), ct);
            await tx.CommitAsync(ct);
            sw.Stop();
            return BuildSummary(verId, dsType, versionCode, filePath, fileHash, entries.Count, sw.Elapsed);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    /// <summary>
    /// 损伤的外部原因索引.xlsx（8 列：序号 | 索引名称 | 索引编码 | 索引级别 | 父节点 | 完整索引名称 | 索引原始名称 | 索引原始英文名称）
    /// 直接写入 dbo.IcdIndexNode 等既有树表，DatasetType='EXTERNAL_CAUSE_INDEX'。
    /// </summary>
    private async Task<ImportSummaryDto> ImportExternalCauseTreeAsync(string filePath, string versionCode, string importedBy, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        EnsureFile(filePath);
        var fileHash = CommonIndexExcelImporter.ComputeSha256(filePath);

        var rawRows = new List<(int SourceId, string RawIdxZh, string? Code, int Level, int ParentId, string FullPath, string OrigZh, string? OrigEn)>(3000);
        await using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var isHeader = true;
            while (reader.Read())
            {
                if (isHeader) { isHeader = false; continue; }

                var sidObj = reader.GetValue(0);
                if (sidObj is null || string.IsNullOrWhiteSpace(sidObj.ToString())) continue;
                var sid = Convert.ToInt32(sidObj);
                var rawIdxZh = reader.GetValue(1)?.ToString()?.Trim() ?? string.Empty;
                var code = TrimOrNull(reader.GetValue(2)?.ToString());
                var level = reader.GetValue(3) is null || string.IsNullOrWhiteSpace(reader.GetValue(3)?.ToString())
                    ? 0
                    : Convert.ToInt32(reader.GetValue(3));
                var pidObj = reader.GetValue(4);
                var pid = pidObj is null || string.IsNullOrWhiteSpace(pidObj.ToString()) ? 0 : Convert.ToInt32(pidObj);
                var fullPath = reader.GetValue(5)?.ToString()?.Trim() ?? string.Empty;
                var origZh = reader.GetValue(6)?.ToString()?.Trim() ?? rawIdxZh;
                var origEn = TrimOrNull(reader.GetValue(7)?.ToString());

                rawRows.Add((sid, rawIdxZh, code, level, pid, fullPath, origZh, origEn));
            }
        }

        var parentIdSet = rawRows.Where(r => r.ParentId != 0).Select(r => r.ParentId).ToHashSet();

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            const string dsType = "EXTERNAL_CAUSE_INDEX";
            var existingIds = (await conn.QueryAsync<long>(
                "SELECT Id FROM dbo.IcdDatasetVersion WHERE DatasetType = @Type AND VersionCode = @Ver;",
                new { Type = dsType, Ver = versionCode }, tx)).ToList();
            foreach (var oldId in existingIds)
            {
                await CommonIndexExcelImporter.CleanupExistingVersionAsync(conn, tx, oldId, ct);
            }

            await conn.ExecuteAsync(
                "UPDATE dbo.IcdDatasetVersion SET IsActive = 0, ImportStatus = CASE WHEN ImportStatus='Active' THEN 'Archived' ELSE ImportStatus END WHERE DatasetType = @Type AND IsActive = 1;",
                new { Type = dsType }, tx);

            var datasetVersionId = await conn.ExecuteScalarAsync<long>(@"
                INSERT INTO dbo.IcdDatasetVersion
                    (DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256, RecordCount, ImportStatus, IsActive, ActivatedAt, ImportedBy)
                OUTPUT INSERTED.Id
                VALUES
                    (@Type, @VersionCode, @SourceFileName, N'Sheet1', @Hash, @Count, 'Active', 1, SYSUTCDATETIME(), @ImportedBy);",
                new
                {
                    Type = dsType,
                    VersionCode = versionCode,
                    SourceFileName = Path.GetFileName(filePath),
                    Hash = fileHash,
                    Count = rawRows.Count,
                    ImportedBy = importedBy
                }, tx);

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
                    LeadTermStatus = (byte)(r.Level == 0 ? 1 : 0),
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

            var treeReport = IndexClosureBuilder.BuildAndValidate(datasetVersionId, nodes);
            var redirectEdges = RedirectGraphResolver.ResolveAll(datasetVersionId, nodes);
            var semanticTags = NodeSemanticTagAutoTagger.GenerateTags(datasetVersionId, nodes);
            var qualitySummary = KnowledgeQualityChecker.RunAllChecks(datasetVersionId, nodes, treeReport, redirectEdges, semanticTags);

            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNode", CommonIndexExcelImporter.BuildNodeTable(nodes), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNodeCode", CommonIndexExcelImporter.BuildNodeCodeTable(codes), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNodeClosure", CommonIndexExcelImporter.BuildClosureTable(treeReport.Closures), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexRedirectEdge", CommonIndexExcelImporter.BuildRedirectEdgeTable(redirectEdges), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdIndexNodeSemanticTag", CommonIndexExcelImporter.BuildSemanticTagTable(semanticTags), ct);
            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IndexDataQualityIssue", CommonIndexExcelImporter.BuildQualityIssueTable(qualitySummary.Issues), ct);

            await tx.CommitAsync(ct);
            sw.Stop();

            return new ImportSummaryDto(
                datasetVersionId,
                dsType,
                versionCode,
                Path.GetFileName(filePath),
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
                null,
                sw.Elapsed);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static void EnsureFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Specialized knowledge Excel not found: {filePath}", filePath);
    }

    private static string? TrimOrNull(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static (int Level, string Stripped) StripLeadingDashes(string raw)
    {
        var idx = 0;
        var level = 0;
        while (idx < raw.Length)
        {
            var ch = raw[idx];
            if (ch is '－' or '-' or '–' or '—')
            {
                level++;
                idx++;
            }
            else if (char.IsWhiteSpace(ch) && level > 0)
            {
                idx++;
            }
            else
            {
                break;
            }
        }
        return (level, raw[idx..].Trim());
    }

    [GeneratedRegex(@"(?:[-－–—]\s*|[(（]\s*)(见|另见)\s+([^)）]+)[)）]?")]
    private static partial Regex RedirectRegex();

    private static string? ExtractRedirectTarget(string input, out string beforeRedirect)
    {
        var m = RedirectRegex().Match(input);
        if (!m.Success)
        {
            beforeRedirect = input;
            return null;
        }

        beforeRedirect = (input[..m.Index] + input[(m.Index + m.Length)..]).Trim();
        return m.Groups[2].Value.Trim();
    }

    [GeneratedRegex(@"[–\-－—]\s*现译名\s*(.+)$")]
    private static partial Regex CurrentTranslationRegex();

    private static string? ExtractCurrentTranslation(string input, out string primaryPart)
    {
        var m = CurrentTranslationRegex().Match(input);
        if (!m.Success)
        {
            primaryPart = input;
            return null;
        }
        primaryPart = input[..m.Index].Trim();
        return m.Groups[1].Value.Trim();
    }

    [GeneratedRegex(@"[（(]([^()（）]*)[)）]|\[([^\[\]]*)\]")]
    private static partial Regex BracketTokenRegex();

    private static string CleanSpecializedSiteName(string raw)
    {
        var text = BracketTokenRegex().Replace(raw, "");
        text = text.Replace("◇", " ")
                   .Replace("#", " ")
                   .Replace("NEC", " ")
                   .Replace("NOS", " ")
                   .Replace(")", " ")
                   .Replace("(", " ")
                   .Replace("（", " ")
                   .Replace("）", " ");
        text = Regex.Replace(text, @"\s+", "").Trim();
        return text.TrimEnd(',', '，', '-', '－', ' ');
    }

    private static List<string> ExtractAliasesAndVariants(string raw, string cleanBase)
    {
        var list = new List<string>();
        foreach (Match m in BracketTokenRegex().Matches(raw))
        {
            var inner = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
            if (string.IsNullOrWhiteSpace(inner)) continue;
            if (inner.StartsWith("见", StringComparison.Ordinal) || inner.StartsWith("另见", StringComparison.Ordinal))
                continue;
            foreach (var part in inner.Split(new[] { '、', '，', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                AddUnique(list, part);
                if (part.EndsWith("的", StringComparison.Ordinal) && part.Length >= 2)
                    AddUnique(list, part[..^1]);
            }
        }

        foreach (var v in IndexTermSplitter.BuildBracketExpandedVariants(raw, cleanBase))
            AddUnique(list, v);

        // 对如 "巴多林腺[前庭大腺]" 同时提取去括号前半段和方括号替换段
        var strippedSq = Regex.Replace(raw, @"\[[^\]]*\]", "").Replace("◇", "").Replace("#", "").Replace("NEC", "").Trim();
        var cleanedNoBracket = CleanSpecializedSiteName(strippedSq);
        AddUnique(list, cleanedNoBracket);

        return list;
    }

    private static string? CleanSpecializedCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        s = s.Replace("†", "").Replace("*", "").Trim();
        if (s.EndsWith(".-", StringComparison.Ordinal))
            s = s[..^2];
        else if (s.EndsWith("-", StringComparison.Ordinal))
            s = s[..^1];
        s = s.TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static void AddUnique(List<string> list, string? item)
    {
        if (string.IsNullOrWhiteSpace(item)) return;
        var t = item.Trim();
        if (!list.Contains(t, StringComparer.OrdinalIgnoreCase))
            list.Add(t);
    }

    private static void AddRangeUnique(List<string> list, IEnumerable<string> items)
    {
        foreach (var item in items) AddUnique(list, item);
    }

    private static async Task CleanupSimpleDatasetAsync(SqlConnection conn, SqlTransaction tx, string dsType, string versionCode, string tableName, CancellationToken ct)
    {
        var oldIds = (await conn.QueryAsync<long>(
            "SELECT Id FROM dbo.IcdDatasetVersion WHERE DatasetType = @Type AND VersionCode = @Ver;",
            new { Type = dsType, Ver = versionCode }, tx)).ToList();

        foreach (var id in oldIds)
        {
            await conn.ExecuteAsync(new CommandDefinition($"DELETE FROM {tableName} WHERE DatasetVersionId = @Id; DELETE FROM dbo.IcdDatasetVersion WHERE Id = @Id;", new { Id = id }, tx, cancellationToken: ct));
        }

        await conn.ExecuteAsync(
            "UPDATE dbo.IcdDatasetVersion SET IsActive = 0, ImportStatus = CASE WHEN ImportStatus='Active' THEN 'Archived' ELSE ImportStatus END WHERE DatasetType = @Type AND IsActive = 1;",
            new { Type = dsType }, tx);
    }

    private static Task<long> InsertAndActivateVersionAsync(
        SqlConnection conn, SqlTransaction tx, string dsType, string versionCode,
        string sourceFileName, string sheetName, string hash, int count, string importedBy)
    {
        return conn.ExecuteScalarAsync<long>(@"
            INSERT INTO dbo.IcdDatasetVersion
                (DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256, RecordCount, ImportStatus, IsActive, ActivatedAt, ImportedBy)
            OUTPUT INSERTED.Id
            VALUES
                (@Type, @VersionCode, @SourceFileName, @SheetName, @Hash, @Count, 'Active', 1, SYSUTCDATETIME(), @ImportedBy);",
            new
            {
                Type = dsType,
                VersionCode = versionCode,
                SourceFileName = sourceFileName,
                SheetName = sheetName,
                Hash = hash,
                Count = count,
                ImportedBy = importedBy
            }, tx);
    }

    private static ImportSummaryDto BuildSummary(long verId, string dsType, string verCode, string path, string hash, int count, TimeSpan elapsed)
        => new(verId, dsType, verCode, Path.GetFileName(path), hash, count, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, elapsed);

    private static DataTable BuildNeoplasmTable(List<IcdNeoplasmEntry> items)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("RowSeq", typeof(int));
        dt.Columns.Add("ParentRowSeq", typeof(int));
        dt.Columns.Add("Level", typeof(int));
        dt.Columns.Add("RawSiteNameZh", typeof(string));
        dt.Columns.Add("CleanSiteNameZh", typeof(string));
        dt.Columns.Add("SiteNameEn", typeof(string));
        dt.Columns.Add("FullSitePath", typeof(string));
        dt.Columns.Add("AliasesJson", typeof(string));
        dt.Columns.Add("RedirectTargetText", typeof(string));
        dt.Columns.Add("MalignantPrimaryCode", typeof(string));
        dt.Columns.Add("MalignantSecondaryCode", typeof(string));
        dt.Columns.Add("InSituCode", typeof(string));
        dt.Columns.Add("BenignCode", typeof(string));
        dt.Columns.Add("UncertainCode", typeof(string));
        foreach (var e in items)
        {
            dt.Rows.Add(
                e.DatasetVersionId, e.RowSeq, e.ParentRowSeq, e.Level,
                e.RawSiteNameZh, e.CleanSiteNameZh, (object?)e.SiteNameEn ?? DBNull.Value,
                e.FullSitePath, (object?)e.AliasesJson ?? DBNull.Value, (object?)e.RedirectTargetText ?? DBNull.Value,
                (object?)e.MalignantPrimaryCode ?? DBNull.Value, (object?)e.MalignantSecondaryCode ?? DBNull.Value,
                (object?)e.InSituCode ?? DBNull.Value, (object?)e.BenignCode ?? DBNull.Value,
                (object?)e.UncertainCode ?? DBNull.Value);
        }
        return dt;
    }

    private static DataTable BuildMorphologyTable(List<IcdMorphologyTerm> items)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("MorphologyCode", typeof(string));
        dt.Columns.Add("BehaviorDigit", typeof(string));
        dt.Columns.Add("TermNameZh", typeof(string));
        dt.Columns.Add("CleanTermNameZh", typeof(string));
        foreach (var m in items)
        {
            dt.Rows.Add(m.DatasetVersionId, m.MorphologyCode, m.BehaviorDigit, m.TermNameZh, m.CleanTermNameZh);
        }
        return dt;
    }

    private static DataTable BuildDrugTable(List<IcdDrugChemicalEntry> items)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("RowSeq", typeof(int));
        dt.Columns.Add("ParentRowSeq", typeof(int));
        dt.Columns.Add("Level", typeof(int));
        dt.Columns.Add("RawNameZh", typeof(string));
        dt.Columns.Add("CleanNameZh", typeof(string));
        dt.Columns.Add("AliasesJson", typeof(string));
        dt.Columns.Add("NameEn", typeof(string));
        dt.Columns.Add("FullPathText", typeof(string));
        dt.Columns.Add("PoisoningCode", typeof(string));
        dt.Columns.Add("AccidentalCode", typeof(string));
        dt.Columns.Add("SelfHarmCode", typeof(string));
        dt.Columns.Add("UndeterminedCode", typeof(string));
        dt.Columns.Add("AdverseEffectCode", typeof(string));
        foreach (var d in items)
        {
            dt.Rows.Add(
                d.DatasetVersionId, d.RowSeq, d.ParentRowSeq, d.Level,
                d.RawNameZh, d.CleanNameZh, (object?)d.AliasesJson ?? DBNull.Value,
                (object?)d.NameEn ?? DBNull.Value, d.FullPathText,
                (object?)d.PoisoningCode ?? DBNull.Value, (object?)d.AccidentalCode ?? DBNull.Value,
                (object?)d.SelfHarmCode ?? DBNull.Value, (object?)d.UndeterminedCode ?? DBNull.Value,
                (object?)d.AdverseEffectCode ?? DBNull.Value);
        }
        return dt;
    }

    private static DataTable BuildAbortionTable(List<IcdAbortionEntry> items)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("RowSeq", typeof(int));
        dt.Columns.Add("ParentRowSeq", typeof(int));
        dt.Columns.Add("Level", typeof(int));
        dt.Columns.Add("RawNameZh", typeof(string));
        dt.Columns.Add("CleanNameZh", typeof(string));
        dt.Columns.Add("NameEn", typeof(string));
        dt.Columns.Add("FullPathText", typeof(string));
        dt.Columns.Add("AliasesJson", typeof(string));
        dt.Columns.Add("CompleteSuffix", typeof(string));
        dt.Columns.Add("IncompleteSuffix", typeof(string));
        dt.Columns.Add("SubsequentO08Suffix", typeof(string));
        foreach (var a in items)
        {
            dt.Rows.Add(
                a.DatasetVersionId, a.RowSeq, a.ParentRowSeq, a.Level,
                a.RawNameZh, a.CleanNameZh, (object?)a.NameEn ?? DBNull.Value,
                a.FullPathText, (object?)a.AliasesJson ?? DBNull.Value,
                (object?)a.CompleteSuffix ?? DBNull.Value, (object?)a.IncompleteSuffix ?? DBNull.Value,
                (object?)a.SubsequentO08Suffix ?? DBNull.Value);
        }
        return dt;
    }
}
