using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ExcelDataReader;

namespace ICD.Engine.Infrastructure.Cm3;

/// <summary>Read one explicit CM3 workbook; no database, registration, or activation.</summary>
public static class Cm3IndexWorkbookLoader
{
    public const string SheetName = "索引中英对照";
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];

    public static Cm3IndexLoadResult Load(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        // Fingerprint and parse the same stream; do not reopen a potentially changed workbook.
        var source = new Cm3IndexSource(Path.GetFileName(path), Convert.ToHexStringLower(SHA256.HashData(stream)),
            stream.Length, SheetName);
        stream.Position = 0;
        using var reader = ExcelReaderFactory.CreateOpenXmlReader(stream);
        var issues = new List<Cm3IndexIssue>();
        var nodes = new Dictionary<int, Cm3IndexNode>();
        var rows = 0;
        var checks = 0;

        while (reader.Name != SheetName)
        {
            if (reader.NextResult()) continue;
            Error(Cm3IssueKind.MissingSheet, null, null, "Sheet", $"缺少工作表“{SheetName}”。");
            return Finish(source, nodes, rows, checks, issues, null);
        }

        if (!reader.Read() || reader.FieldCount != Headers.Length ||
            !Headers.SequenceEqual(Enumerable.Range(0, Headers.Length).Select(i => AsText(reader.GetValue(i)).Trim()),
                StringComparer.Ordinal))
        {
            Error(Cm3IssueKind.InvalidHeaders, 1, null, "A:I", "九列表头或顺序不符。");
            return Finish(source, nodes, rows, checks, issues, null);
        }

        var excelRow = 1;
        while (reader.Read())
        {
            excelRow++;
            var sourceCells = Enumerable.Range(0, Headers.Length).Select(reader.GetValue).ToArray();
            var cells = sourceCells.Select(AsText).ToArray();
            if (cells.All(string.IsNullOrEmpty)) continue;
            rows++;

            var validId = TryNonNegativeInteger(cells[0], out var id) && id > 0;
            var validLevel = TryNonNegativeInteger(cells[5], out var level);
            var validParent = TryNonNegativeInteger(cells[6], out var parent);
            if (!validId)
                Error(Cm3IssueKind.InvalidNodeId, excelRow, null, "A", $"序号不是正整数：{cells[0]}");
            if (!validLevel)
                Error(Cm3IssueKind.InvalidLevel, excelRow, validId ? id : null, "F", $"层级不是非负整数：{cells[5]}");
            if (!validParent)
                Error(Cm3IssueKind.InvalidParentId, excelRow, validId ? id : null, "G", $"父序号不是非负整数：{cells[6]}");
            if (!validId || !validLevel || !validParent) continue;

            var name = cells[3];
            var leadingMarks = 0;
            // The source has both U+2015 and U+2013. Only the leading F marks are hierarchy syntax.
            while (leadingMarks < name.Length && name[leadingMarks] is '―' or '–') leadingMarks++;
            if (leadingMarks < level)
                Error(Cm3IssueKind.LevelMarkerMismatch, excelRow, id, "D/F",
                    $"D 的起首层级标数 {leadingMarks} 不足 F={level}。");
            // H removes the ASCII padding at each D segment boundary (178 characters in this source).
            // Preserve D verbatim and do not normalize spacing or punctuation inside the segment.
            var segment = name[Math.Min(level, leadingMarks)..].Trim(' ');
            if (string.IsNullOrWhiteSpace(segment))
                Error(Cm3IssueKind.MissingName, excelRow, id, "D", "索引名称缺失。");

            var node = new Cm3IndexNode(id, excelRow, parent, level, cells[1], cells[2], name, cells[4], cells[7],
                cells[8], segment, Cm3IndexLiterals.AnalyzeCode(cells[4], cells[1], cells[2]),
                Cm3IndexLiterals.FindDirectives(cells[1], cells[2], name));
            if (!nodes.TryAdd(id, node))
            {
                Error(Cm3IssueKind.DuplicateNodeId, excelRow, id, "A", $"序号 {id} 已在第 {nodes[id].ExcelRow} 行出现。");
                continue;
            }
            Cm3IndexLiterals.AddQualityFindings(node, sourceCells[4] is null or string, issues);
        }

        if (rows == 0)
            Error(Cm3IssueKind.EmptySheet, null, null, "A:I", "工作表没有节点。");

        foreach (var node in nodes.Values)
        {
            if (node.ParentId == 0)
            {
                if (node.Level != 0)
                    Error(Cm3IssueKind.LevelMismatch, node.ExcelRow, node.NodeId, "F/G", "父序号为 0，但层级不是 0。");
            }
            else if (!nodes.TryGetValue(node.ParentId, out var parent))
                Error(Cm3IssueKind.MissingParent, node.ExcelRow, node.NodeId, "G", $"父序号 {node.ParentId} 不存在。");
            else if (node.Level == 0 || node.Level - 1 != parent.Level)
                Error(Cm3IssueKind.LevelMismatch, node.ExcelRow, node.NodeId, "F/G",
                    $"节点 F={node.Level}，父节点 {parent.NodeId} F={parent.Level}，不是父层加一。");
        }

        var paths = RebuildPaths(nodes, issues);
        foreach (var node in nodes.Values)
        {
            if (!paths.TryGetValue(node.NodeId, out var pathIds)) continue;
            checks++;
            var rebuilt = string.Join('$', pathIds.Select(id => nodes[id].PathSegment));
            if (!string.Equals(rebuilt, node.OriginalPath.Trim(' '), StringComparison.Ordinal))
                Error(Cm3IssueKind.PathMismatch, node.ExcelRow, node.NodeId, "H",
                    $"A/G 重建路径「{rebuilt}」与 H 原文「{node.OriginalPath}」不一致。");
        }

        if (issues.All(issue => issue.Severity != Cm3IssueSeverity.StructureError))
        {
            // Same Chinese display path is not identity. Keep different IDs and original codes.
            foreach (var group in nodes.Values.Where(n => !string.IsNullOrWhiteSpace(n.CodeText))
                .GroupBy(n => n.OriginalPath.Trim(' '), StringComparer.Ordinal))
            {
                if (group.Select(n => n.CodeText).Distinct(StringComparer.Ordinal).Count() < 2) continue;
                foreach (var node in group)
                    issues.Add(new(Cm3IssueKind.AmbiguousPathCodes, Cm3IssueSeverity.Review, node.ExcelRow,
                        node.NodeId, "E/H", "同中文路径有不同表码；保留所有独立序号供复核。", node.CodeText,
                        node.Code.Chinese.Expression, node.Code.English.Expression));
            }
            return Finish(source, nodes, rows, checks, issues, paths);
        }

        return Finish(source, nodes, rows, checks, issues, null);

        void Error(Cm3IssueKind kind, int? excel, int? nodeId, string column, string detail) =>
            issues.Add(new(kind, Cm3IssueSeverity.StructureError, excel, nodeId, column, detail));
    }

    private static Dictionary<int, ImmutableArray<int>> RebuildPaths(
        Dictionary<int, Cm3IndexNode> nodes, List<Cm3IndexIssue> issues)
    {
        var validated = new Dictionary<int, ImmutableArray<int>>(nodes.Count);
        var failed = new HashSet<int>();
        foreach (var start in nodes.Keys)
        {
            if (validated.ContainsKey(start) || failed.Contains(start)) continue;
            var trail = new List<int>();
            var inTrail = new HashSet<int>();
            ImmutableArray<int> prefix = [];
            var cursor = start;

            while (cursor != 0 && !validated.TryGetValue(cursor, out prefix))
            {
                if (failed.Contains(cursor) || !nodes.TryGetValue(cursor, out var node)) break;
                if (!inTrail.Add(cursor))
                {
                    issues.Add(new(Cm3IssueKind.ParentCycle, Cm3IssueSeverity.StructureError,
                        node.ExcelRow, node.NodeId, "A/G", $"父链回到序号 {cursor}，存在环。"));
                    break;
                }
                trail.Add(cursor);
                cursor = node.ParentId;
            }

            if (cursor != 0 && prefix.IsDefault)
            {
                failed.UnionWith(trail);
                continue;
            }

            if (cursor == 0) prefix = [];
            // Cache by node. Walk iteratively, even when an edited workbook contains a cycle.
            for (var i = trail.Count - 1; i >= 0; i--)
            {
                prefix = prefix.Add(trail[i]);
                validated.Add(trail[i], prefix);
            }
        }
        return validated;
    }

    private static Cm3IndexLoadResult Finish(Cm3IndexSource source, Dictionary<int, Cm3IndexNode> nodes, int rows,
        int checks, List<Cm3IndexIssue> issues, Dictionary<int, ImmutableArray<int>>? paths)
    {
        var roots = nodes.Values.Where(n => n.ParentId == 0 && n.Level == 0).Select(n => n.NodeId).ToImmutableArray();
        var children = nodes.Values.Where(n => n.ParentId != 0).GroupBy(n => n.ParentId)
            .ToFrozenDictionary(g => g.Key, g => g.Select(n => n.NodeId).ToImmutableArray());
        var terms = paths is null ? null : nodes.Values.Where(Cm3IndexLiterals.CanIndexTerm)
            .GroupBy(n => n.PathSegment.Trim(), StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.Select(n => new Cm3TermHit(
                n.NodeId, paths[n.NodeId][0], paths[n.NodeId])).ToImmutableArray(), StringComparer.Ordinal);
        var snapshot = paths is null || terms is null ? null :
            new Cm3IndexSnapshot(source, nodes.ToFrozenDictionary(), roots, children, paths.ToFrozenDictionary(), terms,
                issues.Where(i => i.Severity == Cm3IssueSeverity.Review && i.NodeId.HasValue)
                    .GroupBy(i => i.NodeId!.Value).ToFrozenDictionary(g => g.Key, g => g.ToImmutableArray()));
        var counts = new Cm3IndexCounts(rows, roots.Length,
            nodes.Count == 0 ? 0 : nodes.Values.Max(n => n.Level),
            nodes.Values.Count(n => !string.IsNullOrWhiteSpace(n.CodeText)),
            nodes.Values.Count(n => !string.IsNullOrWhiteSpace(n.CodeText) && children.ContainsKey(n.NodeId)),
            checks, paths?.Values.Sum(path => path.Length) ?? 0, terms?.Count ?? 0,
            nodes.Values.GroupBy(n => n.Level).ToImmutableSortedDictionary(g => g.Key, g => g.Count()),
            nodes.Values.GroupBy(n => n.LeadTermStatus, StringComparer.Ordinal)
                .ToImmutableSortedDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal));

        return new(new Cm3IndexReport(source, snapshot is not null, counts,
            issues.GroupBy(i => i.Kind.ToString(), StringComparer.Ordinal)
                .ToImmutableSortedDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            issues.OrderBy(i => i.Severity).ThenBy(i => i.ExcelRow).ThenBy(i => i.Kind).ToImmutableArray()),
            snapshot);
    }

    private static bool TryNonNegativeInteger(string value, out int result) =>
        int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out result);

    private static string AsText(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
}
