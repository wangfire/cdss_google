using ICD.Engine.Application.Models;

namespace ICD.Engine.Parsing;

public sealed record LexiconEntry(
    string SurfaceText,
    string Dimension,
    string NormalizedValue,
    string CanonicalConceptId,
    int Priority = 100,
    string? TaxonClass = null);

/// <summary>
/// 医学词典兼容性门面（种子数据统一收口在 DefaultMedicalDictionarySeed 并自动同步至 dbo.MedicalTerm）。
/// </summary>
public static class MedicalLexicon
{
    public static IReadOnlyList<LexiconEntry> Entries { get; } = DefaultMedicalDictionarySeed.Terms
        .Where(t => t.SurfaceType != "LatinName")
        .Select(t => new LexiconEntry(t.SurfaceText, t.Dimension, t.NormalizedValue, t.CanonicalConceptId, t.Priority, t.TaxonClass))
        .ToList();

    public static IReadOnlyList<string> ExpandSynonyms(string normalizedTerm, IcdKnowledgeSnapshot? snapshot = null)
    {
        if (snapshot is not null && snapshot.IndexSynonymsByTerm.TryGetValue(normalizedTerm, out var dbSyns) && !dbSyns.IsDefaultOrEmpty)
            return dbSyns;

        return DefaultMedicalDictionarySeed.DefaultIndexSynonyms.TryGetValue(normalizedTerm, out var defSyns)
            ? defSyns
            : new[] { normalizedTerm };
    }

    public static string NormalizePathogenStem(string stem, IcdKnowledgeSnapshot? snapshot = null)
    {
        if (snapshot is not null && snapshot.PathogenStemAliases.TryGetValue(stem, out var mapped))
            return mapped;

        return DefaultMedicalDictionarySeed.DefaultPathogenStemAliases.TryGetValue(stem, out var defMapped)
            ? defMapped
            : stem;
    }
}
