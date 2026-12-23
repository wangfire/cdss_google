using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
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

public sealed class ClinicalV2ExcelImporter : IClinicalV2Importer
{
    private readonly string _connectionString;

    public ClinicalV2ExcelImporter(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task<ImportSummaryDto> ImportAsync(
        string excelFilePath,
        string versionCode,
        string importedBy,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!File.Exists(excelFilePath))
            throw new FileNotFoundException($"Excel file not found: {excelFilePath}", excelFilePath);

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string fileHash;
        using (var sha = SHA256.Create())
        await using (var s = File.OpenRead(excelFilePath))
            fileHash = Convert.ToHexString(await sha.ComputeHashAsync(s, ct)).ToLowerInvariant();

        var records = new List<IcdClinicalCode>(36000);
        await using (var fs = File.OpenRead(excelFilePath))
        using (var reader = ExcelReaderFactory.CreateReader(fs))
        {
            var isHeader = true;
            while (reader.Read())
            {
                if (isHeader)
                {
                    isHeader = false;
                    continue;
                }

                var chapterObj = reader.GetValue(0);
                if (chapterObj is null) continue;
                var chapterNo = Convert.ToInt32(chapterObj);
                var chapterName = reader.GetValue(1)?.ToString()?.Trim() ?? string.Empty;
                var classCode = reader.GetValue(2)?.ToString()?.Trim() ?? string.Empty;
                var fullDiagCode = reader.GetValue(3)?.ToString()?.Trim() ?? string.Empty;
                var diseaseName = reader.GetValue(4)?.ToString()?.Trim() ?? string.Empty;
                var codeLen = reader.GetValue(5) is null ? fullDiagCode.Length : Convert.ToInt32(reader.GetValue(5));
                var nodeLevel = reader.GetValue(6)?.ToString()?.Trim() ?? "编码";

                var (primary, secondary, isDaggerStar, cat3, subcat) = IndexCodeSplitter.ParseClinicalCode(fullDiagCode);
                var extractedTokens = ColdStartDraftExporter.ExtractClinicalModifiers(diseaseName);

                records.Add(new IcdClinicalCode
                {
                    ChapterNo = chapterNo,
                    ChapterName = chapterName,
                    ClassificationCode = classCode,
                    FullDiagnosisCode = fullDiagCode,
                    PrimaryCode = primary,
                    SecondaryCode = secondary,
                    IsDaggerStar = isDaggerStar,
                    Category3Prefix = cat3,
                    SubcategoryPrefix = subcat,
                    DiseaseName = diseaseName,
                    CleanDiseaseName = diseaseName.Replace("（", "(").Replace("）", ")").Replace("，", ",").Trim(),
                    CodeLength = codeLen,
                    NodeLevel = nodeLevel,
                    IsCategoryHeader = string.Equals(nodeLevel, "类目", StringComparison.Ordinal),
                    ExtractedTokensJson = extractedTokens.Count == 0 ? null : JsonSerializer.Serialize(extractedTokens, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
                });
            }
        }

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            var existingId = await conn.ExecuteScalarAsync<long?>(
                "SELECT Id FROM dbo.IcdDatasetVersion WHERE DatasetType = 'CLINICAL_V2' AND VersionCode = @VersionCode",
                new { VersionCode = versionCode }, tx);

            if (existingId.HasValue)
            {
                await conn.ExecuteAsync("DELETE FROM dbo.IcdClinicalCode WHERE DatasetVersionId = @Id; DELETE FROM dbo.IcdDatasetVersion WHERE Id = @Id;",
                    new { Id = existingId.Value }, tx);
            }

            var datasetVersionId = await conn.ExecuteScalarAsync<long>(@"
                INSERT INTO dbo.IcdDatasetVersion
                    (DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256, RecordCount, ImportStatus, IsActive, ImportedBy)
                OUTPUT INSERTED.Id
                VALUES
                    ('CLINICAL_V2', @VersionCode, @SourceFileName, N'ICD-10临床版2.0', @Hash, @Count, 'Validated', 0, @ImportedBy);",
                new
                {
                    VersionCode = versionCode,
                    SourceFileName = Path.GetFileName(excelFilePath),
                    Hash = fileHash,
                    Count = records.Count,
                    ImportedBy = importedBy
                }, tx);

            foreach (var r in records) r.DatasetVersionId = datasetVersionId;

            await SqlBulkHelper.BulkInsertAsync(conn, tx, "dbo.IcdClinicalCode", BuildClinicalTable(records), ct);
            await tx.CommitAsync(ct);
            sw.Stop();

            return new ImportSummaryDto(
                datasetVersionId,
                "CLINICAL_V2",
                versionCode,
                Path.GetFileName(excelFilePath),
                fileHash,
                records.Count,
                0, 0, 0, 0, 0, 0, 0, 0, 0,
                null,
                sw.Elapsed);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static DataTable BuildClinicalTable(List<IcdClinicalCode> items)
    {
        var dt = new DataTable();
        dt.Columns.Add("DatasetVersionId", typeof(long));
        dt.Columns.Add("ChapterNo", typeof(int));
        dt.Columns.Add("ChapterName", typeof(string));
        dt.Columns.Add("ClassificationCode", typeof(string));
        dt.Columns.Add("FullDiagnosisCode", typeof(string));
        dt.Columns.Add("PrimaryCode", typeof(string));
        dt.Columns.Add("SecondaryCode", typeof(string));
        dt.Columns.Add("IsDaggerStar", typeof(bool));
        dt.Columns.Add("Category3Prefix", typeof(string));
        dt.Columns.Add("SubcategoryPrefix", typeof(string));
        dt.Columns.Add("DiseaseName", typeof(string));
        dt.Columns.Add("CleanDiseaseName", typeof(string));
        dt.Columns.Add("CodeLength", typeof(int));
        dt.Columns.Add("NodeLevel", typeof(string));
        dt.Columns.Add("IsCategoryHeader", typeof(bool));
        dt.Columns.Add("ExtractedTokensJson", typeof(string));

        foreach (var r in items)
        {
            dt.Rows.Add(
                r.DatasetVersionId, r.ChapterNo, r.ChapterName, r.ClassificationCode,
                r.FullDiagnosisCode, r.PrimaryCode, (object?)r.SecondaryCode ?? DBNull.Value,
                r.IsDaggerStar, r.Category3Prefix, r.SubcategoryPrefix,
                r.DiseaseName, r.CleanDiseaseName, r.CodeLength, r.NodeLevel,
                r.IsCategoryHeader, (object?)r.ExtractedTokensJson ?? DBNull.Value);
        }
        return dt;
    }
}
