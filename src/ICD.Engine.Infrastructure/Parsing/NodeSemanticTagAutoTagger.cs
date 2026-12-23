using ICD.Engine.Domain.Entities;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Infrastructure.Parsing;

/// <summary>
/// 节点结构化语义标签自动初标器（实现 V2.1 第 4.2 节步骤 6 的 5 类正交语义标签）。
/// </summary>
public static class NodeSemanticTagAutoTagger
{
    public static IReadOnlyList<IcdIndexNodeSemanticTag> GenerateTags(
        long datasetVersionId,
        IReadOnlyList<IcdIndexNode> nodes)
    {
        var tags = new List<IcdIndexNodeSemanticTag>(nodes.Count / 8);

        foreach (var node in nodes)
        {
            var zh = node.CleanNameZh;
            var rawZh = node.RawIndexNameZh;
            var en = (node.OriginalNameEn ?? string.Empty).ToLowerInvariant();
            var dedup = new HashSet<(string Category, string Value)>();

            void AddTag(string category, string value, string trigger, string evidence)
            {
                if (dedup.Add((category, value)))
                {
                    tags.Add(new IcdIndexNodeSemanticTag
                    {
                        DatasetVersionId = datasetVersionId,
                        SourceId = node.SourceId,
                        TagCategory = category,
                        TagValue = value,
                        TriggerSource = trigger,
                        EvidenceText = evidence.Length > 450 ? evidence[..450] : evidence,
                        Confidence = 1.000m,
                        ReviewStatus = "Auto"
                    });
                }
            }

            // 1. RelationConnector
            if (node.NodeType == IndexNodeType.RelationConnector)
            {
                if (zh == "由于" || zh == "由") AddTag("RelationConnector", "CausedBy", "AutoZhRule", rawZh);
                else if (zh is "伴有" or "伴") AddTag("RelationConnector", "With", "AutoZhRule", rawZh);
                else if (zh == "确定的") AddTag("RelationConnector", "ConfirmedBy", "AutoZhRule", rawZh);
                else if (zh == "按照菌株") AddTag("RelationConnector", "ByStrain", "AutoZhRule", rawZh);
            }

            // 2. ExposureMode（过量/给错 vs 恰当使用正确药物）
            if (rawZh.Contains("过量", StringComparison.Ordinal) ||
                rawZh.Contains("给错", StringComparison.Ordinal) ||
                rawZh.Contains("服错", StringComparison.Ordinal) ||
                en.Contains("overdose", StringComparison.Ordinal) ||
                en.Contains("wrong substance", StringComparison.Ordinal))
            {
                AddTag("ExposureMode", "OverdoseOrWrong",
                    rawZh.Contains("过量") || rawZh.Contains("给错") || rawZh.Contains("服错") ? "AutoZhRule" : "AutoEnRule",
                    $"{rawZh} | {node.OriginalNameEn}");
            }

            if (rawZh.Contains("恰当使用正确", StringComparison.Ordinal) ||
                rawZh.Contains("适当应用正确", StringComparison.Ordinal) ||
                en.Contains("properly administered", StringComparison.Ordinal))
            {
                AddTag("ExposureMode", "ProperUseOnly",
                    rawZh.Contains("恰当") || rawZh.Contains("适当") ? "AutoZhRule" : "AutoEnRule",
                    $"{rawZh} | {node.OriginalNameEn}");
            }

            // 3. TestConstraint（结核/感染检查限定）
            if (rawZh.Contains("被显微镜下痰检查", StringComparison.Ordinal))
                AddTag("TestConstraint", "SputumSmearPositive", "AutoZhRule", rawZh);
            if (rawZh.Contains("仅被培养", StringComparison.Ordinal))
                AddTag("TestConstraint", "CultureOnly", "AutoZhRule", rawZh);
            if (rawZh.Contains("被组织学", StringComparison.Ordinal))
                AddTag("TestConstraint", "HistologyPositive", "AutoZhRule", rawZh);
            if (rawZh.Contains("被未特指的方法", StringComparison.Ordinal))
                AddTag("TestConstraint", "UnspecifiedMethodConfirmed", "AutoZhRule", rawZh);
            if (rawZh.Contains("细菌学和组织学检查为阴性", StringComparison.Ordinal))
                AddTag("TestConstraint", "AllTestsNegative", "AutoZhRule", rawZh);
            if (rawZh.Contains("未做细菌学和组织学检查", StringComparison.Ordinal))
                AddTag("TestConstraint", "NotPerformed", "AutoZhRule", rawZh);
            if (rawZh.Contains("伴有细菌学和组织学证实", StringComparison.Ordinal) ||
                en.Contains("with bacteriological and histological confirmation", StringComparison.Ordinal))
            {
                AddTag("TestConstraint", "BacteriologicalOrHistologicalConfirmed", "AutoZhRule", $"{rawZh} | {node.OriginalNameEn}");
            }

            // 4. ClinicalConstraint
            if (en.Contains("anaphylaxis", StringComparison.Ordinal))
                AddTag("ClinicalConstraint", "AnaphylaxisOnly", "AutoEnRule", $"{rawZh} | {node.OriginalNameEn}");
            if (rawZh.Contains("手术后伤口", StringComparison.Ordinal) ||
                rawZh.Contains("手术伤口", StringComparison.Ordinal) ||
                zh == "伤口感染")
                AddTag("ClinicalConstraint", "WoundSiteRequired", "AutoZhRule", rawZh);

            // 5. TaxonClass（跨属错挂防御：Virus vs Bacteria）
            if (zh.Contains("病毒", StringComparison.Ordinal) ||
                en.Contains("virus", StringComparison.Ordinal) ||
                en.Contains("viral", StringComparison.Ordinal))
            {
                AddTag("TaxonClass", "Virus", "AutoZhRule", $"{rawZh} | {node.OriginalNameEn}");
            }
            else if (!dedup.Any(t => t.Category == "TestConstraint") &&
                     (zh.Contains("大肠杆菌", StringComparison.Ordinal) ||
                      zh.Contains("沙门菌", StringComparison.Ordinal) ||
                      zh.Contains("志贺菌", StringComparison.Ordinal) ||
                      zh.Contains("葡萄球菌", StringComparison.Ordinal) ||
                      zh.Contains("链球菌", StringComparison.Ordinal) ||
                      zh.Contains("厌氧菌", StringComparison.Ordinal) ||
                      zh.Contains("细菌", StringComparison.Ordinal) ||
                      en.Contains("escherichia", StringComparison.Ordinal) ||
                      en.Contains("salmonella", StringComparison.Ordinal) ||
                      en.Contains("shigella", StringComparison.Ordinal) ||
                      en.Contains("staphylococ", StringComparison.Ordinal) ||
                      en.Contains("bacteria", StringComparison.Ordinal)))
            {
                AddTag("TaxonClass", "Bacteria", "AutoZhRule", $"{rawZh} | {node.OriginalNameEn}");
            }
        }

        return tags;
    }
}
