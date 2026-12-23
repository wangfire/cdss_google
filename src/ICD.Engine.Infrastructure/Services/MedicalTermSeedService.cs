using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using ICD.Engine.Application.Models;
using ICD.Engine.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;

namespace ICD.Engine.Infrastructure.Services;

/// <summary>
/// 幂等种子词典初始化服务：当数据库中尚无激活 TERM_DICT 版本时，
/// 将 DefaultMedicalDictionarySeed 落库至 dbo.MedicalTerm 与 dbo.MedicalTermMapping。
/// </summary>
public static class MedicalTermSeedService
{
    public static async Task<(long Id, string VersionCode)> EnsureSeededAsync(SqlConnection conn, CancellationToken ct)
    {
        var existing = await conn.QuerySingleOrDefaultAsync<(long Id, string VersionCode)?>(
            "SELECT TOP 1 Id, VersionCode FROM dbo.IcdDatasetVersion WHERE DatasetType = 'TERM_DICT' AND IsActive = 1 ORDER BY Id DESC;");
        if (existing is not null)
        {
            if (string.Equals(existing.Value.VersionCode, DefaultMedicalDictionarySeed.DefaultDictVersionCode, StringComparison.OrdinalIgnoreCase))
            {
                await SyncMissingSeedTermsAsync(conn, existing.Value.Id, ct);
            }
            return existing.Value;
        }

        var versionByCode = await conn.QuerySingleOrDefaultAsync<(long Id, string VersionCode)?>(
            "SELECT TOP 1 Id, VersionCode FROM dbo.IcdDatasetVersion WHERE DatasetType = 'TERM_DICT' AND VersionCode = @Ver;",
            new { Ver = DefaultMedicalDictionarySeed.DefaultDictVersionCode });

        var now = DateTime.UtcNow;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            DefaultMedicalDictionarySeed.DefaultDictVersionCode + ":" + DefaultMedicalDictionarySeed.Terms.Count)));

        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            long dictVerId;
            if (versionByCode is not null)
            {
                dictVerId = versionByCode.Value.Id;
                await conn.ExecuteAsync(
                    "UPDATE dbo.IcdDatasetVersion SET IsActive = 1, ActivatedAt = @Now WHERE Id = @Id;",
                    new { Id = dictVerId, Now = now }, tx);
            }
            else
            {
                var termCount = DefaultMedicalDictionarySeed.Terms.Count;
                dictVerId = await conn.ExecuteScalarAsync<long>(
                    @"INSERT INTO dbo.IcdDatasetVersion
                      (DatasetType, VersionCode, SourceFileName, SheetName, FileHashSha256, RecordCount, ImportStatus, IsActive, ImportedBy, ImportedAt, ActivatedAt, Notes)
                      OUTPUT INSERTED.Id
                      VALUES
                      ('TERM_DICT', @Ver, 'DefaultMedicalDictionarySeed.cs', 'BuiltinSeed', @Hash, @Cnt, 'Completed', 1, 'SystemSeed', @Now, @Now, N'Phase 1 通用医学词典与关系映射基础版本');",
                    new
                    {
                        Ver = DefaultMedicalDictionarySeed.DefaultDictVersionCode,
                        Hash = hash,
                        Cnt = termCount,
                        Now = now
                    }, tx);
            }

            var existingTerms = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.MedicalTerm WHERE DictVersionId = @VerId;",
                new { VerId = dictVerId }, tx);
            if (existingTerms == 0)
            {
                var termTable = BuildMedicalTermTable(dictVerId, now);
                await SqlBulkHelper.BulkInsertAsync(conn, (SqlTransaction)tx, "dbo.MedicalTerm", termTable, ct);
            }

            var existingMappings = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.MedicalTermMapping WHERE DictVersionId = @VerId;",
                new { VerId = dictVerId }, tx);
            if (existingMappings == 0)
            {
                var mappingTable = BuildMedicalTermMappingTable(dictVerId);
                await SqlBulkHelper.BulkInsertAsync(conn, (SqlTransaction)tx, "dbo.MedicalTermMapping", mappingTable, ct);
            }

            await tx.CommitAsync(ct);
            return (dictVerId, DefaultMedicalDictionarySeed.DefaultDictVersionCode);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static DataTable BuildMedicalTermTable(long dictVersionId, DateTime effectiveFrom)
    {
        var dt = new DataTable();
        dt.Columns.Add("DictVersionId", typeof(long));
        dt.Columns.Add("CanonicalConceptId", typeof(string));
        dt.Columns.Add("CanonicalName", typeof(string));
        dt.Columns.Add("SurfaceText", typeof(string));
        dt.Columns.Add("TermCategory", typeof(string));
        dt.Columns.Add("SurfaceType", typeof(string));
        dt.Columns.Add("ContextConstraint", typeof(string));
        dt.Columns.Add("Priority", typeof(int));
        dt.Columns.Add("ReviewStatus", typeof(string));
        dt.Columns.Add("EffectiveFrom", typeof(DateTime));
        dt.Columns.Add("EffectiveTo", typeof(DateTime));

        foreach (var t in DefaultMedicalDictionarySeed.Terms)
        {
            dt.Rows.Add(
                dictVersionId,
                t.CanonicalConceptId,
                t.NormalizedValue,
                t.SurfaceText,
                t.Dimension,
                t.SurfaceType,
                (object?)t.TaxonClass ?? DBNull.Value,
                t.Priority,
                "Approved",
                effectiveFrom,
                DBNull.Value);
        }
        return dt;
    }

    private static DataTable BuildMedicalTermMappingTable(long dictVersionId)
    {
        var dt = new DataTable();
        dt.Columns.Add("DictVersionId", typeof(long));
        dt.Columns.Add("CanonicalConceptId", typeof(string));
        dt.Columns.Add("MappingType", typeof(string));
        dt.Columns.Add("TargetIndexText", typeof(string));
        dt.Columns.Add("TargetSourceId", typeof(int));
        dt.Columns.Add("ConfidenceWeight", typeof(decimal));
        dt.Columns.Add("ReviewStatus", typeof(string));

        foreach (var (sourceTerm, targets) in DefaultMedicalDictionarySeed.DefaultIndexSynonyms)
        {
            foreach (var target in targets)
            {
                dt.Rows.Add(dictVersionId, "SYN", "IndexSynonym",
                    DefaultMedicalDictionarySeed.SerializePair(sourceTerm, target), DBNull.Value, 1.000m, "Approved");
            }
        }

        foreach (var alias in DefaultMedicalDictionarySeed.DefaultLeadTermAliases)
        {
            var conceptKey = string.IsNullOrWhiteSpace(alias.ContextConstraint)
                ? alias.SourceKey
                : $"{alias.SourceKey}@@{alias.ContextConstraint}";
            if (conceptKey.Length > 80) conceptKey = conceptKey[..80];
            dt.Rows.Add(dictVersionId, conceptKey, "LeadTermAlias", alias.TargetIndexText, DBNull.Value, alias.ConfidenceWeight, "Approved");
        }

        foreach (var rule in DefaultMedicalDictionarySeed.DefaultCompoundExpansions)
        {
            var json = DefaultMedicalDictionarySeed.SerializeCompoundRule(rule);
            dt.Rows.Add(dictVersionId, "CMP", "CompoundExpand", json, DBNull.Value, rule.ConfidenceWeight, "Approved");
        }

        foreach (var cond in DefaultMedicalDictionarySeed.DefaultConditionalNodes)
        {
            dt.Rows.Add(dictVersionId, cond.SourceKey, "ConditionalNode", cond.TargetNodeName, DBNull.Value, 1.000m, "Approved");
        }

        foreach (var (stem, target) in DefaultMedicalDictionarySeed.DefaultPathogenStemAliases)
        {
            dt.Rows.Add(dictVersionId, "STEM", "PathogenStemAlias",
                DefaultMedicalDictionarySeed.SerializePair(stem, target), DBNull.Value, 1.000m, "Approved");
        }

        return dt;
    }

    private static async Task SyncMissingSeedTermsAsync(SqlConnection conn, long dictVersionId, CancellationToken ct)
    {
        var existingPairs = (await conn.QueryAsync<(string CanonicalConceptId, string SurfaceText)>(
            "SELECT CanonicalConceptId, SurfaceText FROM dbo.MedicalTerm WHERE DictVersionId = @VerId;",
            new { VerId = dictVersionId }))
            .ToHashSet();

        var expectedTermPairs = DefaultMedicalDictionarySeed.Terms
            .Select(t => (t.CanonicalConceptId, t.SurfaceText))
            .ToHashSet();

        var missing = DefaultMedicalDictionarySeed.Terms
            .Where(t => !existingPairs.Contains((t.CanonicalConceptId, t.SurfaceText)))
            .ToList();

        var obsoleteTerms = existingPairs
            .Where(p => !expectedTermPairs.Contains(p))
            .ToList();

        var expectedMappingTable = BuildMedicalTermMappingTable(dictVersionId);
        var existingMappings = (await conn.QueryAsync<(string CanonicalConceptId, string MappingType, string TargetIndexText)>(
            "SELECT CanonicalConceptId, MappingType, TargetIndexText FROM dbo.MedicalTermMapping WHERE DictVersionId = @VerId;",
            new { VerId = dictVersionId }))
            .ToList();

        var expectedKeySet = new HashSet<(string, string, string)>();
        var missingMappings = expectedMappingTable.Clone();
        var existingMapSet = existingMappings.ToHashSet();

        foreach (DataRow row in expectedMappingTable.Rows)
        {
            var k = ((string)row["CanonicalConceptId"], (string)row["MappingType"], (string)row["TargetIndexText"]);
            expectedKeySet.Add(k);
            if (!existingMapSet.Contains(k))
            {
                missingMappings.ImportRow(row);
            }
        }

        // 同步清理 Built-in 默认版本中已废止的旧 IndexSynonym / CompoundExpand（例如撤销泛属名误映射）
        var obsoleteMappings = existingMappings
            .Where(m => m.MappingType is "IndexSynonym" or "CompoundExpand" && !expectedKeySet.Contains(m))
            .ToList();

        if (missing.Count == 0 && obsoleteTerms.Count == 0 && missingMappings.Rows.Count == 0 && obsoleteMappings.Count == 0)
            return;

        var now = DateTime.UtcNow;
        var dt = new DataTable();
        dt.Columns.Add("DictVersionId", typeof(long));
        dt.Columns.Add("CanonicalConceptId", typeof(string));
        dt.Columns.Add("CanonicalName", typeof(string));
        dt.Columns.Add("SurfaceText", typeof(string));
        dt.Columns.Add("TermCategory", typeof(string));
        dt.Columns.Add("SurfaceType", typeof(string));
        dt.Columns.Add("ContextConstraint", typeof(string));
        dt.Columns.Add("Priority", typeof(int));
        dt.Columns.Add("ReviewStatus", typeof(string));
        dt.Columns.Add("EffectiveFrom", typeof(DateTime));
        dt.Columns.Add("EffectiveTo", typeof(DateTime));

        foreach (var t in missing)
        {
            dt.Rows.Add(
                dictVersionId, t.CanonicalConceptId, t.NormalizedValue, t.SurfaceText,
                t.Dimension, t.SurfaceType, (object?)t.TaxonClass ?? DBNull.Value,
                t.Priority, "Approved", now, DBNull.Value);
        }

        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            if (dt.Rows.Count > 0)
                await SqlBulkHelper.BulkInsertAsync(conn, (SqlTransaction)tx, "dbo.MedicalTerm", dt, ct);
            foreach (var obTerm in obsoleteTerms)
            {
                await conn.ExecuteAsync(
                    @"DELETE FROM dbo.MedicalTerm
                      WHERE DictVersionId = @VerId AND CanonicalConceptId = @Cid AND SurfaceText = @Surf;",
                    new { VerId = dictVersionId, Cid = obTerm.CanonicalConceptId, Surf = obTerm.SurfaceText }, tx);
            }
            if (missingMappings.Rows.Count > 0)
                await SqlBulkHelper.BulkInsertAsync(conn, (SqlTransaction)tx, "dbo.MedicalTermMapping", missingMappings, ct);
            foreach (var ob in obsoleteMappings)
            {
                await conn.ExecuteAsync(
                    @"DELETE FROM dbo.MedicalTermMapping
                      WHERE DictVersionId = @VerId AND CanonicalConceptId = @Cid AND MappingType = @MType AND TargetIndexText = @Target;",
                    new { VerId = dictVersionId, Cid = ob.CanonicalConceptId, MType = ob.MappingType, Target = ob.TargetIndexText }, tx);
            }
            await conn.ExecuteAsync(
                "UPDATE dbo.IcdDatasetVersion SET RecordCount = (SELECT COUNT(*) FROM dbo.MedicalTerm WHERE DictVersionId = @VerId) WHERE Id = @VerId;",
                new { VerId = dictVersionId }, tx);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }
}
