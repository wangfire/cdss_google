using System.Text.Json;

namespace ICD.Engine.AI.Cm3.Schemas;

/// <summary>
/// 面向 OpenAI 兼容 Structured Outputs（含 Ollama 0.5+/vLLM）的三套严格 JSON Schema。
/// 从采样层锁死枚举与字段类型，再配合 Cm3AiSchemaParser 做确定性二次校验，双重杜绝幻觉与 Schema 漂移。
/// </summary>
public static class Cm3JsonSchemas
{
    public const string FactExtractionName = "cm3_fact_extraction_v1";
    public const string ClosedSetAlignmentName = "cm3_closed_set_alignment_v1";
    public const string DifferenceExplanationName = "cm3_difference_explanation_v1";

    public static JsonElement FactExtractionSchema { get; } = ParseStatic(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["operations", "relations"],
          "properties": {
            "operations": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": [
                  "draftId",
                  "actionRaw",
                  "actionNormalized",
                  "targetRaw",
                  "targetNormalized",
                  "anatomicalSite",
                  "subsite",
                  "laterality",
                  "anatomicalLayer",
                  "approach",
                  "extent",
                  "deviceOrMaterial",
                  "executionStatus",
                  "independence",
                  "temporalScope",
                  "extractionConfidence",
                  "sourceTitleText",
                  "reviewFlags",
                  "evidences"
                ],
                "properties": {
                  "draftId": { "type": "string" },
                  "actionRaw": { "type": "string" },
                  "actionNormalized": { "type": ["string", "null"] },
                  "targetRaw": { "type": ["string", "null"] },
                  "targetNormalized": { "type": ["string", "null"] },
                  "anatomicalSite": { "type": ["string", "null"] },
                  "subsite": { "type": ["string", "null"] },
                  "laterality": {
                    "type": "string",
                    "enum": ["Unspecified", "Left", "Right", "Bilateral", "Midline", "NotApplicable"]
                  },
                  "anatomicalLayer": { "type": ["string", "null"] },
                  "approach": { "type": ["string", "null"] },
                  "extent": { "type": ["string", "null"] },
                  "deviceOrMaterial": {
                    "type": "array",
                    "items": { "type": "string" }
                  },
                  "executionStatus": {
                    "type": "string",
                    "enum": ["Performed", "PartiallyPerformed", "AbortedAfterPartial", "Superseded", "NotPerformed", "Planned", "Historical", "Uncertain"]
                  },
                  "independence": {
                    "type": "string",
                    "enum": ["Independent", "AuxiliaryStep", "ComponentStep", "Repeated", "Uncertain"]
                  },
                  "temporalScope": {
                    "type": "string",
                    "enum": ["CurrentProcedure", "HistoricalProcedure", "PreoperativePlan", "PostoperativeCare", "Uncertain"]
                  },
                  "extractionConfidence": { "type": "number" },
                  "sourceTitleText": { "type": ["string", "null"] },
                  "reviewFlags": {
                    "type": "array",
                    "items": { "type": "string" }
                  },
                  "evidences": {
                    "type": "array",
                    "items": {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["field", "quote", "sourceSection", "evidenceRole", "anchorBefore", "anchorAfter"],
                      "properties": {
                        "field": {
                          "type": "string",
                          "enum": ["action", "target", "anatomicalSite", "subsite", "laterality", "anatomicalLayer", "approach", "extent", "deviceOrMaterial", "title"]
                        },
                        "quote": { "type": "string" },
                        "sourceSection": { "type": "string" },
                        "evidenceRole": {
                          "type": "string",
                          "enum": ["DirectExecution", "DirectAttribute", "ContextOnly", "PlannedOnly", "HistoricalOnly"]
                        },
                        "anchorBefore": { "type": ["string", "null"] },
                        "anchorAfter": { "type": ["string", "null"] }
                      }
                    }
                  }
                }
              }
            },
            "relations": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["fromDraftId", "toDraftId", "relationType", "confidence"],
                "properties": {
                  "fromDraftId": { "type": "string" },
                  "toDraftId": { "type": "string" },
                  "relationType": {
                    "type": "string",
                    "enum": ["PartOfSameProcedure", "Sequential", "SupersededBy", "SameTarget", "RepeatedExecution", "Uncertain"]
                  },
                  "confidence": { "type": "number" }
                }
              }
            }
          }
        }
        """);

    public static JsonElement ClosedSetAlignmentSchema { get; } = ParseStatic(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["alignedNodeIds", "alignedTerms", "rationale"],
          "properties": {
            "alignedNodeIds": {
              "type": "array",
              "items": { "type": "integer" }
            },
            "alignedTerms": {
              "type": "array",
              "items": { "type": "string" }
            },
            "rationale": { "type": ["string", "null"] }
          }
        }
        """);

    public static JsonElement DifferenceExplanationSchema { get; } = ParseStatic(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["explanation"],
          "properties": {
            "explanation": { "type": "string" }
          }
        }
        """);

    private static JsonElement ParseStatic(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
