using ICD.Engine.Domain.Entities;

namespace ICD.Engine.Infrastructure.Parsing;

public sealed record TreeIntegrityReport(
    int CycleCount,
    int OrphanCount,
    int LevelJumpCount,
    IReadOnlyList<int> CycleSourceIds,
    IReadOnlyList<(int SourceId, int ParentSourceId)> OrphanNodes,
    IReadOnlyList<(int SourceId, int ExpectedLevel, int ActualLevel)> LevelJumpNodes,
    IReadOnlyList<IcdIndexNodeClosure> Closures);

/// <summary>
/// 索引树结构校验与全量祖先-后代闭包构建器。
/// </summary>
public static class IndexClosureBuilder
{
    public static TreeIntegrityReport BuildAndValidate(long datasetVersionId, IReadOnlyList<IcdIndexNode> nodes)
    {
        var byId = new Dictionary<int, IcdIndexNode>(nodes.Count);
        foreach (var n in nodes)
        {
            byId[n.SourceId] = n;
        }

        var cycles = new List<int>();
        var orphans = new List<(int, int)>();
        var levelJumps = new List<(int, int, int)>();
        var closures = new List<IcdIndexNodeClosure>(nodes.Count * 3);

        foreach (var node in nodes)
        {
            // 层级连续性检查
            if (node.ParentSourceId == 0)
            {
                if (node.Level != 0)
                    levelJumps.Add((node.SourceId, 0, node.Level));
            }
            else if (byId.TryGetValue(node.ParentSourceId, out var parent))
            {
                if (node.Level != parent.Level + 1)
                    levelJumps.Add((node.SourceId, parent.Level + 1, node.Level));
            }
            else
            {
                orphans.Add((node.SourceId, node.ParentSourceId));
            }

            // 回溯构建闭包（含自身 Depth=0）
            var visited = new HashSet<int>();
            var currentId = node.SourceId;
            var depth = 0;

            while (currentId != 0)
            {
                if (!visited.Add(currentId))
                {
                    cycles.Add(node.SourceId);
                    break;
                }

                closures.Add(new IcdIndexNodeClosure
                {
                    DatasetVersionId = datasetVersionId,
                    AncestorSourceId = currentId,
                    DescendantSourceId = node.SourceId,
                    Depth = depth
                });

                if (!byId.TryGetValue(currentId, out var cur))
                    break;

                if (cur.ParentSourceId != 0 && !byId.ContainsKey(cur.ParentSourceId))
                    break; // 已在上面记录为 orphan

                currentId = cur.ParentSourceId;
                depth++;
            }
        }

        return new TreeIntegrityReport(
            cycles.Count,
            orphans.Count,
            levelJumps.Count,
            cycles,
            orphans,
            levelJumps,
            closures);
    }
}
