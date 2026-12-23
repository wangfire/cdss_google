using System.Collections.Frozen;
using System.Collections.Immutable;
using ICD.Engine.Application.Models;

namespace ICD.Engine.Matching;

internal static class IndexMatchSynonymHelper
{
    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<string>>> DefaultSynonyms =
        new(DefaultMedicalDictionarySeed.GetDefaultIndexSynonyms);

    public static IReadOnlyList<string> ExpandForIndexSearch(string term, IcdKnowledgeSnapshot? snapshot = null)
    {
        if (string.IsNullOrWhiteSpace(term))
            return Array.Empty<string>();

        if (snapshot is not null &&
            snapshot.IndexSynonymsByTerm.Count > 0 &&
            snapshot.IndexSynonymsByTerm.TryGetValue(term, out var dbMapped) &&
            !dbMapped.IsDefaultOrEmpty)
        {
            return dbMapped;
        }

        if (DefaultSynonyms.Value.TryGetValue(term, out var defMapped) && !defMapped.IsDefaultOrEmpty)
            return defMapped;

        return new[] { term };
    }

    public static bool TryGetExpandedSynonyms(string term, IcdKnowledgeSnapshot? snapshot, out ImmutableArray<string> synonyms)
    {
        if (!string.IsNullOrWhiteSpace(term))
        {
            if (snapshot is not null &&
                snapshot.IndexSynonymsByTerm.Count > 0 &&
                snapshot.IndexSynonymsByTerm.TryGetValue(term, out var dbMapped) &&
                !dbMapped.IsDefaultOrEmpty)
            {
                synonyms = dbMapped;
                return true;
            }

            if (DefaultSynonyms.Value.TryGetValue(term, out var defMapped) && !defMapped.IsDefaultOrEmpty)
            {
                synonyms = defMapped;
                return true;
            }
        }

        synonyms = ImmutableArray<string>.Empty;
        return false;
    }
}
