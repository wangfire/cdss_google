using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Services;

public static class VolumeOneInfectionReview
{
    private static readonly string[] Headings = LoadHeadings();

    private static string[] LoadHeadings()
    {
        using var reader = new StreamReader(typeof(VolumeOneInfectionReview).Assembly
            .GetManifestResourceStream("VolumeOneInfections.tsv")!);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    public const string Channel = "VolumeOneExact";
    private sealed record Evidence(string Code, string Heading, string Agent, string Site);

    // 主码独立核验病原、部位和感染，原文必须完整覆盖；不能删除额外限定。
    private static Evidence? Resolve(DiagnosisParseResult parse)
    {
        var text = parse.OriginalText.Trim();
        if (!text.EndsWith("感染", StringComparison.Ordinal) || parse.Ambiguities.Count != 0 ||
            parse.Entities.Any(e => e.Status != ClinicalAssertionStatus.PresentPositive)) return null;
        Evidence? hit = null;
        foreach (var line in Headings)
        {
            var fields = line.Split('\t');
            var parts = fields[1].Split('的');
            if (parts.Length != 2) continue;
            var site = parts[0].Split("和其他")[0];
            var agent = parts[1][..^2];
            if (text != agent + site + "感染" ||
                !parse.Entities.Any(e => e.Dimension == "AnatomicalSite" && e.SurfaceText == site) ||
                !parse.Entities.Any(e => e.Dimension is "Pathogen" or "CoreDisease" && e.SurfaceText == agent) ||
                !parse.Entities.Any(e => e.SurfaceText == "感染")) continue;
            if (hit != null) return null;
            hit = new(fields[0], fields[1], agent, site);
        }
        return hit;
    }

    public static PathSemanticValidation? ValidatePrimary(DiagnosisParseResult parse)
    {
        if (Resolve(parse) is not { } hit) return null;
        // 第一卷没有第三卷节点编号，不借用待核实的性别分支。
        string[] tokens = [hit.Agent, hit.Site, "感染"];
        var path = new IndexMatchPath($"V1-{hit.Code}", hit.Heading, [], [], [], hit.Code, null,
            false, false, hit.Code[..3], tokens, [], true, PathSemanticStatus.Valid, Channel);
        return new(path, PathSemanticStatus.Valid, [$"第一卷 {hit.Code} {hit.Heading}"],
            MatchedCoreElementsCount: tokens.Length, IsLeafOrTerminalMatch: true);
    }

    public static InfectionReview? Find(DiagnosisParseResult parse, PatientContextDto? context, IcdKnowledgeSnapshot snapshot)
    {
        if (Resolve(parse) is not { } hit || !snapshot.RootNodesByTerm.TryGetValue(hit.Agent, out var roots)) return null;
        var (primary, heading, agent, site) = hit;
        InfectionReview? result = null;
        // 先按文字逐层定位，最后才用第一卷主码校验。感染不能直接确认为炎症。
        foreach (var root in roots)
        {
            if (root.CleanNameZh != agent || !snapshot.ChildrenByParentId.TryGetValue(root.SourceId, out var parents)) continue;
            foreach (var parent in parents)
            {
                var sex = parent.CleanNameZh;
                if (sex is not ("男性" or "女性") ||
                    !snapshot.ChildrenByParentId.TryGetValue(parent.SourceId, out var leaves)) continue;
                var supplied = context?.Sex?.Trim().ToUpperInvariant() switch
                {
                    "F" or "FEMALE" or "女" or "女性" => "女性",
                    "M" or "MALE" or "男" or "男性" => "男性",
                    _ => null
                };
                if (supplied != null && supplied != sex) continue;
                foreach (var leaf in leaves)
                {
                    if (leaf.CleanNameZh != site + "炎" ||
                        leaf.Codes is not [{ CodeForm: IcdCodeForm.DaggerStarPair, IsIncomplete: false, SecondaryCode: { } star } code] ||
                        code.PrimaryCode != primary) continue;
                    IndexNodeRuntime[] chain = [root, parent, leaf];
                    if (chain.Any(n => n.DataQualityStatus != "Normal" || n.NodeType == IndexNodeType.RedirectOnly ||
                        snapshot.GetSemanticTags(n.SourceId).Any(t => t.TagCategory == "TestConstraint"))) continue;
                    if (result != null) return null;
                    result = new(code.PrimaryCode, heading, chain.Select(n => n.SourceId).ToArray(),
                        chain.Select(n => n.CleanNameZh).ToArray(), star,
                        supplied == null ? [sex, leaf.CleanNameZh] : [leaf.CleanNameZh]);
                }
            }
        }
        return result;
    }
}