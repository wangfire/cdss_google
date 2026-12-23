using System.Text.Json;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.AI.Cm3.Schemas;

/// <summary>
/// 受控 LLM 输出的强类型 JSON Schema 解析与安全校验器（V1.0 §11.1 契约测试目标）：
/// 拦截非法 JSON、缺失核心字段、非法枚举值与不在闭集内的幻觉节点 ID。
/// </summary>
public static class Cm3AiSchemaParser
{
    public static bool TryParseFactExtraction(
        string? rawContent,
        string sessionId,
        out IReadOnlyList<Cm3OperationDraft> drafts,
        out IReadOnlyList<Cm3OperationRelation> relations,
        out string errorCategory)
    {
        drafts = Array.Empty<Cm3OperationDraft>();
        relations = Array.Empty<Cm3OperationRelation>();
        errorCategory = string.Empty;

        var jsonText = UnwrapJsonObject(rawContent);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            errorCategory = "EmptyJsonContent";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("operations", out var opsElem) ||
                opsElem.ValueKind != JsonValueKind.Array)
            {
                errorCategory = "MissingOperationsArray";
                return false;
            }

            var parsedDrafts = new List<Cm3OperationDraft>();
            var seq = 0;
            foreach (var item in opsElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errorCategory = "InvalidOperationElement";
                    return false;
                }

                var actionRaw = ReadString(item, "actionRaw");
                if (string.IsNullOrWhiteSpace(actionRaw))
                {
                    errorCategory = "MissingActionRaw";
                    return false;
                }

                if (!TryParseEnum(ReadString(item, "executionStatus"), Cm3ExecutionStatus.Uncertain, out Cm3ExecutionStatus execStatus, requireKnown: true) ||
                    !TryParseEnum(ReadString(item, "independence"), Cm3Independence.Uncertain, out Cm3Independence independence, requireKnown: true) ||
                    !TryParseEnum(ReadString(item, "temporalScope"), Cm3TemporalScope.CurrentProcedure, out Cm3TemporalScope temporal, requireKnown: false) ||
                    !TryParseEnum(ReadString(item, "laterality"), Cm3Laterality.Unspecified, out Cm3Laterality laterality, requireKnown: false))
                {
                    errorCategory = "InvalidEnumValue";
                    return false;
                }

                if (!item.TryGetProperty("evidences", out var evsElem) || evsElem.ValueKind != JsonValueKind.Array)
                {
                    errorCategory = "MissingEvidencesArray";
                    return false;
                }

                var evDrafts = new List<Cm3EvidenceDraft>();
                foreach (var evItem in evsElem.EnumerateArray())
                {
                    if (evItem.ValueKind != JsonValueKind.Object) continue;
                    var field = ReadString(evItem, "field");
                    var quote = ReadString(evItem, "quote");
                    if (string.IsNullOrWhiteSpace(field) || string.IsNullOrWhiteSpace(quote)) continue;

                    TryParseEnum(ReadString(evItem, "evidenceRole"), Cm3EvidenceRole.DirectExecution, out Cm3EvidenceRole role, requireKnown: false);
                    evDrafts.Add(new Cm3EvidenceDraft(
                        Field: field.Trim(),
                        Quote: quote,
                        SourceSection: ReadString(evItem, "sourceSection") ?? "手术经过",
                        EvidenceRole: role,
                        AnchorBefore: ReadString(evItem, "anchorBefore"),
                        AnchorAfter: ReadString(evItem, "anchorAfter")));
                }

                var draftId = ReadString(item, "draftId");
                if (string.IsNullOrWhiteSpace(draftId)) draftId = $"{sessionId}-op-{++seq:D4}";
                else seq++;

                var targetRaw = ReadString(item, "targetRaw");
                var targetNorm = ReadString(item, "targetNormalized");
                var conf = ReadDouble(item, "extractionConfidence", 0.75);
                if (double.IsNaN(conf) || double.IsInfinity(conf) || conf < 0.0 || conf > 1.0)
                {
                    errorCategory = "ConfidenceOutOfRange";
                    return false;
                }

                parsedDrafts.Add(new Cm3OperationDraft(
                    DraftId: draftId.Trim(),
                    SessionId: sessionId,
                    Action: new Cm3TermValue(actionRaw.Trim(), ReadString(item, "actionNormalized")),
                    Target: string.IsNullOrWhiteSpace(targetRaw) ? null : new Cm3TermValue(targetRaw.Trim(), targetNorm),
                    AnatomicalSite: ReadString(item, "anatomicalSite"),
                    Subsite: ReadString(item, "subsite"),
                    Laterality: laterality,
                    AnatomicalLayer: ReadString(item, "anatomicalLayer"),
                    Approach: ReadString(item, "approach"),
                    Extent: ReadString(item, "extent"),
                    DeviceOrMaterial: ReadStringArray(item, "deviceOrMaterial"),
                    ExecutionStatus: execStatus,
                    Independence: independence,
                    TemporalScope: temporal,
                    EvidenceDrafts: evDrafts,
                    ExtractionConfidence: conf,
                    ReviewFlags: ReadStringArray(item, "reviewFlags"),
                    SourceTitleText: ReadString(item, "sourceTitleText")));
            }

            var parsedRelations = new List<Cm3OperationRelation>();
            if (root.TryGetProperty("relations", out var relsElem) && relsElem.ValueKind == JsonValueKind.Array)
            {
                var rSeq = 0;
                foreach (var rel in relsElem.EnumerateArray())
                {
                    if (rel.ValueKind != JsonValueKind.Object) continue;
                    var fromId = ReadString(rel, "fromDraftId");
                    var toId = ReadString(rel, "toDraftId");
                    if (string.IsNullOrWhiteSpace(fromId) || string.IsNullOrWhiteSpace(toId)) continue;
                    if (!TryParseEnum(ReadString(rel, "relationType"), Cm3RelationType.Uncertain, out Cm3RelationType relType, requireKnown: false))
                        continue;

                    var rConf = Math.Clamp(ReadDouble(rel, "confidence", 0.7), 0.0, 1.0);
                    parsedRelations.Add(new Cm3OperationRelation(
                        RelationId: $"{sessionId}-rel-{++rSeq:D4}",
                        FromFactId: fromId.Trim(),
                        ToFactId: toId.Trim(),
                        RelationType: relType,
                        EvidenceIds: Array.Empty<string>(),
                        Confidence: rConf));
                }
            }

            drafts = parsedDrafts;
            relations = parsedRelations;
            return true;
        }
        catch (JsonException)
        {
            errorCategory = "InvalidJsonSyntax";
            return false;
        }
    }

    public static bool TryParseClosedSetAlignment(
        string? rawContent,
        string factId,
        IReadOnlyList<Cm3ClosedSetRecallItem> allowedClosedSet,
        out Cm3ClosedSetAlignment? alignment,
        out string errorCategory)
    {
        alignment = null;
        errorCategory = string.Empty;

        var jsonText = UnwrapJsonObject(rawContent);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            errorCategory = "EmptyJsonContent";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorCategory = "RootNotObject";
                return false;
            }

            var allowedIds = allowedClosedSet.Select(c => c.NodeId).ToHashSet();
            var allowedTermsById = allowedClosedSet.ToDictionary(c => c.NodeId, c => c.PathSegment);

            var validNodeIds = new List<int>();
            var hasHallucinatedId = false;

            if (root.TryGetProperty("alignedNodeIds", out var idsElem) && idsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in idsElem.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var id))
                    {
                        if (allowedIds.Contains(id))
                        {
                            if (!validNodeIds.Contains(id)) validNodeIds.Add(id);
                        }
                        else
                        {
                            hasHallucinatedId = true;
                        }
                    }
                }
            }

            // 若模型全部返回了不在闭集内的幻觉节点 ID，显式拒绝
            if (validNodeIds.Count == 0 && hasHallucinatedId)
            {
                errorCategory = "HallucinatedNodeIdRejected";
                return false;
            }

            var validTerms = validNodeIds
                .Select(id => allowedTermsById[id])
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            alignment = new Cm3ClosedSetAlignment(
                FactId: factId,
                AlignedNodeIds: validNodeIds,
                AlignedTerms: validTerms,
                Rationale: ReadString(root, "rationale"));
            return true;
        }
        catch (JsonException)
        {
            errorCategory = "InvalidJsonSyntax";
            return false;
        }
    }

    public static bool TryParseDifferenceExplanation(
        string? rawContent,
        out string? explanation,
        out string errorCategory)
    {
        explanation = null;
        errorCategory = string.Empty;

        var jsonText = UnwrapJsonObject(rawContent);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            errorCategory = "EmptyJsonContent";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonText, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorCategory = "RootNotObject";
                return false;
            }

            var text = ReadString(root, "explanation");
            if (string.IsNullOrWhiteSpace(text))
            {
                errorCategory = "EmptyExplanation";
                return false;
            }

            explanation = text.Trim();
            return true;
        }
        catch (JsonException)
        {
            errorCategory = "InvalidJsonSyntax";
            return false;
        }
    }

    internal static string? UnwrapJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = s.IndexOf('\n');
            if (firstNewLine >= 0) s = s[(firstNewLine + 1)..];
            var lastFence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence >= 0) s = s[..lastFence];
            s = s.Trim();
        }

        var firstBrace = s.IndexOf('{');
        var lastBrace = s.LastIndexOf('}');
        if (firstBrace < 0 || lastBrace <= firstBrace) return null;
        return s.Substring(firstBrace, lastBrace - firstBrace + 1);
    }

    private static string? ReadString(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.String) return null;
        var val = el.GetString()?.Trim();
        if (string.IsNullOrEmpty(val)) return null;
        if (val.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("n/a", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("notspecified", StringComparison.OrdinalIgnoreCase) ||
            val.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            val is "无" or "未提及" or "未说明" or "不详")
            return null;
        return val;
    }

    private static double ReadDouble(JsonElement obj, string propName, double fallback)
    {
        if (!obj.TryGetProperty(propName, out var el)) return fallback;
        return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v) ? v : fallback;
    }

    private static string[] ReadStringArray(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!.Trim());
        }
        return list.ToArray();
    }

    private static bool TryParseEnum<TEnum>(string? value, TEnum defaultValue, out TEnum parsed, bool requireKnown)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            parsed = defaultValue;
            return !requireKnown;
        }

        if (Enum.TryParse<TEnum>(value.Trim(), ignoreCase: true, out var result) && Enum.IsDefined(result))
        {
            parsed = result;
            return true;
        }

        parsed = defaultValue;
        return false;
    }
}
