using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Entities;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Infrastructure.Parsing;

/// <summary>
/// 离线转引图谱预解析器：将 5,500+ 条 见/另见/另见情况/现译名 物化为可查询、可审核的 IcdIndexRedirectEdge。
/// </summary>
public static partial class RedirectGraphResolver
{
    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    [GeneratedRegex(@"[\(（][^\)）]*[\)）]", RegexOptions.Compiled)]
    private static partial Regex ParenContentRegex();

    [GeneratedRegex(@"^[－\-\s]+", RegexOptions.Compiled)]
    private static partial Regex LeadingDashRegex();

    public static IReadOnlyList<IcdIndexRedirectEdge> ResolveAll(
        long datasetVersionId,
        IReadOnlyList<IcdIndexNode> nodes)
    {
        // 构建 Level=0 主导词索引与父子索引
        var rootCandidates = new Dictionary<string, List<IcdIndexNode>>(StringComparer.OrdinalIgnoreCase);
        var childrenByParent = new Dictionary<int, List<IcdIndexNode>>();

        foreach (var n in nodes)
        {
            childrenByParent.TryAdd(n.ParentSourceId, new List<IcdIndexNode>());
            childrenByParent[n.ParentSourceId].Add(n);

            if (n.Level == 0)
            {
                AddRootKey(rootCandidates, n.CleanNameZh, n);
                // 支持逗号分隔的复合主导词，如 "变态反应，变应性" / "过敏，敏感" / "结核，结核性"
                foreach (var seg in n.CleanNameZh.Split(new[] { '，', ',', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    AddRootKey(rootCandidates, seg, n);
                }
                if (!string.IsNullOrWhiteSpace(n.BracketSynonymsJson))
                {
                    var syns = JsonSerializer.Deserialize<List<string>>(n.BracketSynonymsJson);
                    if (syns != null)
                    {
                        foreach (var s in syns) AddRootKey(rootCandidates, s, n);
                    }
                }
                foreach (var variant in IndexTermSplitter.BuildBracketExpandedVariants(n.OriginalNameZh, n.CleanNameZh))
                {
                    AddRootKey(rootCandidates, variant, n);
                }
            }
        }

        var edges = new List<IcdIndexRedirectEdge>(6000);
        foreach (var node in nodes)
        {
            if (node.RedirectType == RedirectType.None || string.IsNullOrWhiteSpace(node.RedirectTargetText))
                continue;

            var rawTarget = node.RedirectTargetText.Trim();
            var externalTable = DetectExternalTable(rawTarget);
            var tokens = SplitTargetTokens(rawTarget);

            if (externalTable != null)
            {
                edges.Add(new IcdIndexRedirectEdge
                {
                    DatasetVersionId = datasetVersionId,
                    SourceId = node.SourceId,
                    EdgeSeq = 1,
                    RedirectType = node.RedirectType,
                    RawTargetText = rawTarget,
                    TargetPathTokensJson = JsonSerializer.Serialize(tokens, JsonOpts),
                    TargetKind = "ExternalTable",
                    TargetSourceId = null,
                    TargetExternalTable = externalTable,
                    ResolutionStatus = "ExternalTable",
                    ReviewStatus = "Auto"
                });
                continue;
            }

            var matchedIds = ResolveInternalTargetIds(tokens, rootCandidates, childrenByParent);
            string status;
            int? targetSourceId = null;
            string? candidateJson = null;

            if (matchedIds.Count == 1)
            {
                status = "Resolved";
                targetSourceId = matchedIds[0];
            }
            else if (matchedIds.Count > 1)
            {
                status = "Ambiguous";
                targetSourceId = matchedIds[0];
                candidateJson = JsonSerializer.Serialize(matchedIds.Take(10).ToList());
            }
            else
            {
                status = "Unresolved";
            }

            edges.Add(new IcdIndexRedirectEdge
            {
                DatasetVersionId = datasetVersionId,
                SourceId = node.SourceId,
                EdgeSeq = 1,
                RedirectType = node.RedirectType,
                RawTargetText = rawTarget,
                TargetPathTokensJson = JsonSerializer.Serialize(tokens, JsonOpts),
                TargetKind = "InternalNode",
                TargetSourceId = targetSourceId,
                TargetExternalTable = null,
                ResolutionStatus = status,
                CandidateTargetIdsJson = candidateJson,
                ReviewStatus = "Auto"
            });
        }

        return edges;
    }

    private static string? DetectExternalTable(string rawTarget)
    {
        if (rawTarget.Contains("药物和化学制剂表", StringComparison.Ordinal))
            return "DRUG_TABLE";
        if (rawTarget.Contains("肿瘤表", StringComparison.Ordinal) || rawTarget.Contains("肿瘤性质表", StringComparison.Ordinal) || rawTarget.Contains("按部位划分的肿瘤", StringComparison.Ordinal))
            return "TUMOR_TABLE";
        if (rawTarget.Contains("外部原因", StringComparison.Ordinal) || rawTarget.Contains("外因索引", StringComparison.Ordinal))
            return "EXTERNAL_CAUSE";
        if (rawTarget.Contains("流产索引", StringComparison.Ordinal))
            return "ABORTION_TABLE";
        return null;
    }

    private static List<string> SplitTargetTokens(string rawTarget)
    {
        // 先去除括号附注但保留主体，按中英文逗号/顿号拆分
        var noParens = ParenContentRegex().Replace(rawTarget, string.Empty);
        var parts = noParens
            .Split(new[] { '，', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => LeadingDashRegex().Replace(p, string.Empty).Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .ToList();
        return parts.Count > 0 ? parts : new List<string> { rawTarget };
    }

    private static List<int> ResolveInternalTargetIds(
        IReadOnlyList<string> tokens,
        Dictionary<string, List<IcdIndexNode>> rootCandidates,
        Dictionary<int, List<IcdIndexNode>> childrenByParent)
    {
        if (tokens.Count == 0) return new List<int>();

        var leadToken = tokens[0];
        if ((!rootCandidates.TryGetValue(leadToken, out var roots) || roots.Count == 0) &&
            !(leadToken.EndsWith("病", StringComparison.Ordinal) &&
              leadToken.Length >= 3 &&
              rootCandidates.TryGetValue(leadToken[..^1], out roots) &&
              roots.Count > 0))
        {
            return new List<int>();
        }

        if (tokens.Count == 1)
            return roots.Select(r => r.SourceId).Distinct().ToList();

        var currentNodes = roots;
        for (var i = 1; i < tokens.Count; i++)
        {
            var subToken = tokens[i];
            var nextNodes = new List<IcdIndexNode>();

            foreach (var cur in currentNodes)
            {
                if (!childrenByParent.TryGetValue(cur.SourceId, out var chList)) continue;
                foreach (var ch in chList)
                {
                    if (IsTokenMatch(ch.CleanNameZh, subToken))
                        nextNodes.Add(ch);
                }
            }

            // 如果直接子节点没有匹配，尝试穿过一层空编码关系节点（如 由于/伴有）
            if (nextNodes.Count == 0)
            {
                foreach (var cur in currentNodes)
                {
                    if (!childrenByParent.TryGetValue(cur.SourceId, out var chList)) continue;
                    foreach (var mid in chList.Where(m => m.NodeType == IndexNodeType.RelationConnector))
                    {
                        if (!childrenByParent.TryGetValue(mid.SourceId, out var grandList)) continue;
                        foreach (var g in grandList)
                        {
                            if (IsTokenMatch(g.CleanNameZh, subToken))
                                nextNodes.Add(g);
                        }
                    }
                }
            }

            if (nextNodes.Count == 0)
                return new List<int>();

            currentNodes = nextNodes;
        }

        return currentNodes.Select(n => n.SourceId).Distinct().ToList();
    }

    private static bool IsTokenMatch(string cleanName, string token)
    {
        if (cleanName.Equals(token, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var part in cleanName.Split(new[] { '，', ',', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var seg in IndexTermSplitter.ExpandSegmentsWithSharedPrefix(cleanName))
        {
            if (seg.Equals(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void AddRootKey(Dictionary<string, List<IcdIndexNode>> dict, string key, IcdIndexNode node)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        dict.TryAdd(key.Trim(), new List<IcdIndexNode>());
        dict[key.Trim()].Add(node);
    }
}
