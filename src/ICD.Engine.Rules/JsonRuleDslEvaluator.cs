using System.Text.Json;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Rules;

/// <summary>
/// V2.1 第 8.1 节 JSON DSL 条件表达式解释器（支持 all/any/not/hasCode/hasEntity/hasAssertion/hasRelation/missingSpecificDrug）。
/// </summary>
public static class JsonRuleDslEvaluator
{
    public static bool EvaluateCondition(
        string conditionJson,
        string currentSubcategoryCode,
        IReadOnlySet<string> allCandidateCodes,
        DiagnosisParseResult parseResult)
    {
        using var doc = JsonDocument.Parse(conditionJson);
        return EvalElement(doc.RootElement, currentSubcategoryCode, allCandidateCodes, parseResult);
    }

    private static bool EvalElement(
        JsonElement el,
        string currentCode,
        IReadOnlySet<string> allCodes,
        DiagnosisParseResult parse)
    {
        if (el.TryGetProperty("all", out var allArr))
        {
            foreach (var item in allArr.EnumerateArray())
            {
                if (!EvalElement(item, currentCode, allCodes, parse)) return false;
            }
            return true;
        }

        if (el.TryGetProperty("any", out var anyArr))
        {
            foreach (var item in anyArr.EnumerateArray())
            {
                if (EvalElement(item, currentCode, allCodes, parse)) return true;
            }
            return false;
        }

        if (el.TryGetProperty("not", out var notEl))
        {
            return !EvalElement(notEl, currentCode, allCodes, parse);
        }

        if (el.TryGetProperty("hasCode", out var codeEl))
        {
            var expected = codeEl.GetString() ?? string.Empty;
            return allCodes.Contains(expected);
        }

        if (el.TryGetProperty("hasEntity", out var entEl))
        {
            var dim = entEl.GetProperty("dimension").GetString() ?? string.Empty;
            var values = entEl.GetProperty("valueIn").EnumerateArray().Select(v => v.GetString() ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return parse.Entities.Any(e => e.Dimension.Equals(dim, StringComparison.OrdinalIgnoreCase) &&
                                           (values.Contains(e.SurfaceText) || values.Contains(e.NormalizedValue)));
        }

        if (el.TryGetProperty("hasAssertion", out var assEl))
        {
            var dim = assEl.GetProperty("dimension").GetString() ?? string.Empty;
            var statusStr = assEl.GetProperty("status").GetString() ?? string.Empty;
            if (!Enum.TryParse<ClinicalAssertionStatus>(statusStr, out var status)) return false;
            return parse.Entities.Any(e => e.Dimension.Equals(dim, StringComparison.OrdinalIgnoreCase) && e.Status == status)
                   || parse.TestEvidences.Any(t => t.TestType.Equals(dim, StringComparison.OrdinalIgnoreCase) && t.Status == status);
        }

        if (el.TryGetProperty("hasRelation", out var relEl))
        {
            var relType = relEl.GetString() ?? string.Empty;
            return parse.Relations.Any(r => r.RelationType.Equals(relType, StringComparison.OrdinalIgnoreCase));
        }

        if (el.TryGetProperty("missingSpecificDrug", out var drugEl) && drugEl.GetBoolean())
        {
            return parse.MissingDimensions.TryGetValue("SpecificDrug", out var st) && st == ClinicalAssertionStatus.NotMentioned;
        }

        return false;
    }
}
