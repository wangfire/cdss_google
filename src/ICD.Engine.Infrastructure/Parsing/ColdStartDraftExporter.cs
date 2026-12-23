using System.Text.Json;
using System.Text.RegularExpressions;
using ICD.Engine.Domain.Entities;

namespace ICD.Engine.Infrastructure.Parsing;

public sealed record ColdStartDraftTerm(
    string CanonicalConceptId,
    string CanonicalName,
    string SurfaceText,
    string TermCategory,
    string SurfaceType,
    int? AnchorSourceId);

public sealed record ColdStartDraftBundle(
    string GeneratedFromVersion,
    DateTime GeneratedAtUtc,
    int LeadTermsCount,
    int BracketSynonymsCount,
    int NonEssentialModifiersCount,
    int CurrentTranslationAliasesCount,
    int ClinicalTokensCount,
    IReadOnlyList<ColdStartDraftTerm> DraftTerms);

/// <summary>
/// 索引/临床版词表向诊断解析词典冷启动反哺生成器（V2.1 第 4.2 节步骤 7）。
/// </summary>
public static class ColdStartDraftExporter
{
    public static ColdStartDraftBundle BuildFromCommonIndex(
        string versionCode,
        IReadOnlyList<IcdIndexNode> nodes)
    {
        var items = new List<ColdStartDraftTerm>(15000);
        var dedup = new HashSet<(string Surface, string Category, string Type)>();
        int leadCnt = 0, bracketCnt = 0, modCnt = 0, transCnt = 0;

        foreach (var n in nodes)
        {
            if (n.Level == 0 && !string.IsNullOrWhiteSpace(n.CleanNameZh))
            {
                var concept = $"IDX_LEAD_{n.SourceId}";
                foreach (var seg in n.CleanNameZh.Split(new[] { '，', ',', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (dedup.Add((seg, "IndexLeadTerm", "Canonical")))
                    {
                        items.Add(new ColdStartDraftTerm(concept, n.CleanNameZh, seg, "IndexLeadTerm", "Canonical", n.SourceId));
                        leadCnt++;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(n.BracketSynonymsJson))
            {
                var syns = JsonSerializer.Deserialize<List<string>>(n.BracketSynonymsJson);
                if (syns != null)
                {
                    foreach (var s in syns)
                    {
                        if (dedup.Add((s, "AliasSynonym", "BracketAlias")))
                        {
                            items.Add(new ColdStartDraftTerm($"IDX_SYN_{n.SourceId}", n.CleanNameZh, s, "AliasSynonym", "BracketAlias", n.SourceId));
                            bracketCnt++;
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(n.NonEssentialModifiersJson))
            {
                var mods = JsonSerializer.Deserialize<List<string>>(n.NonEssentialModifiersJson);
                if (mods != null)
                {
                    foreach (var m in mods)
                    {
                        if (m.Length is >= 2 and <= 15 && dedup.Add((m, "NonEssentialModifier", "IndexModifier")))
                        {
                            items.Add(new ColdStartDraftTerm($"IDX_MOD_{m}", m, m, "NonEssentialModifier", "IndexModifier", null));
                            modCnt++;
                        }
                    }
                }
            }

            if (n.RedirectType == Domain.Enums.RedirectType.CurrentTranslation && !string.IsNullOrWhiteSpace(n.RedirectTargetText))
            {
                if (dedup.Add((n.CleanNameZh, "CurrentTranslationAlias", "LegacyTranslation")))
                {
                    items.Add(new ColdStartDraftTerm($"IDX_TRANS_{n.SourceId}", n.RedirectTargetText, n.CleanNameZh, "CurrentTranslationAlias", "LegacyTranslation", n.SourceId));
                    transCnt++;
                }
            }
        }

        return new ColdStartDraftBundle(
            versionCode,
            DateTime.UtcNow,
            leadCnt,
            bracketCnt,
            modCnt,
            transCnt,
            0,
            items);
    }

    public static void WriteToFile(string outputPath, ColdStartDraftBundle bundle)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(bundle, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(outputPath, json, System.Text.Encoding.UTF8);
    }

    public static IReadOnlyList<string> ExtractClinicalModifiers(string diseaseName)
    {
        if (string.IsNullOrWhiteSpace(diseaseName))
            return Array.Empty<string>();

        var tokens = new List<string>();
        foreach (Match m in Regex.Matches(diseaseName, @"[\(（]([^\)）]+)[\)）]"))
        {
            var inner = m.Groups[1].Value.Trim();
            foreach (var p in inner.Split(new[] { ',', '，', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrEmpty(p)) tokens.Add(p);
            }
        }

        foreach (var kw in new[] { "增殖型", "干酪性", "空洞型", "浸润型", "慢性", "隐匿型", "初治", "复治", "单耐药", "多耐药", "广泛耐药", "涂阴", "涂阳", "培阳", "培阴", "手术后", "术后" })
        {
            if (diseaseName.Contains(kw, StringComparison.Ordinal))
                tokens.Add(kw);
        }

        return tokens.Distinct(StringComparer.Ordinal).ToList();
    }
}
