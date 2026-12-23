using System.Security;
using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>Projects local, unlabeled evidence into a text-free report, without matching or database setup.</summary>
public static class Cm3Extract
{
    private const string Usage =
        "仅生成实验性无标签证据：--cm3-extract --source local|synthetic --records <records.json> --output <new.json>。不执行导入、编码或评分。";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            var options = ParseOptions(args);
            var recordsPath = LocalJsonPath(options.Records);
            var outputPath = LocalJsonPath(options.Output);
            if (string.Equals(recordsPath, outputPath, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !File.Exists(recordsPath) || File.Exists(outputPath) || Directory.Exists(outputPath) ||
                (File.GetAttributes(recordsPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();

            var records = ExtractRecords(recordsPath);
            var titleItems = records.SelectMany(record => record.Title.Items).ToArray();
            var bodyItems = records.SelectMany(record => record.Body.Items).ToArray();
            var report = new
            {
                schemaVersion = "cm3-unlabeled-evidence-v1",
                source = options.Source,
                experimental = true,
                evidenceOnly = true,
                labelsUsed = false,
                scoringPerformed = false,
                matchingPerformed = false,
                offsetUnit = "UTF-16",
                offsetBase = 0,
                evidenceNotice = "标题项与正文项是两路证据，不是编码术式，不能相加为实施操作数或当成临床结论。",
                summary = new
                {
                    recordCount = records.Length,
                    titleFieldCount = records.Sum(record => record.Title.FieldCount),
                    recordsWithTitleEvidence = records.Count(record => record.Title.Items.Length > 0),
                    titleItemCount = titleItems.Length,
                    titleOccurrenceCount = titleItems.Sum(item => item.Occurrences.Length),
                    recordsWithBodyEvidence = records.Count(record => record.Body.Items.Length > 0),
                    bodyItemCount = bodyItems.Length,
                    titleStatuses = CountBy(records.Select(record => record.Title.Status)),
                    titleItemStatuses = CountBy(titleItems.Select(item => item.Status)),
                    bodyStatuses = CountBy(records.Select(record => record.Body.Status)),
                    bodyStates = CountBy(bodyItems.Select(item => item.State)),
                    bodyRoles = CountBy(bodyItems.Select(item => item.Role))
                },
                records
            };

            SaveNew(outputPath, JsonSerializer.SerializeToUtf8Bytes(report, Json));
            output.WriteLine("CM3 实验性无标签证据报告已生成；未执行编码、匹配或评分。");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or NotSupportedException
                                   or UnauthorizedAccessException or SecurityException)
        {
            // Do not echo values, filenames, original spans, or exception messages.
            error.WriteLine(Usage);
            error.WriteLine("无报告生成，请核对参数、记录 JSON、输出路径或证据跨度。");
            return 2;
        }
        catch (Exception)
        {
            error.WriteLine("CM3 无标签证据处理失败；未执行导入、编码或评分。");
            return 1;
        }
    }

    private static Options ParseOptions(string[] args)
    {
        if (args.Length != 7 || args[0] != "--cm3-extract") throw new InvalidDataException();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            var flag = args[i];
            var value = args[i + 1];
            if (flag is not ("--source" or "--records" or "--output") || string.IsNullOrWhiteSpace(value) ||
                value.StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(flag, value))
                throw new InvalidDataException();
        }

        if (!values.TryGetValue("--source", out var source) || source is not ("local" or "synthetic") ||
            !values.TryGetValue("--records", out var records) || !values.TryGetValue("--output", out var output))
            throw new InvalidDataException();
        return new(source, records, output);
    }

    private static string LocalJsonPath(string value)
    {
        if (IsNetworkOrDevicePath(value)) throw new InvalidDataException();
        var path = Path.GetFullPath(value);
        var name = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path);
        if (IsNetworkOrDevicePath(path) || !string.Equals(Path.GetExtension(name), ".json", StringComparison.OrdinalIgnoreCase) ||
            directory is null || !Directory.Exists(directory))
            throw new InvalidDataException();

        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(path) ?? throw new InvalidDataException();
            if (new DriveInfo(root).DriveType == DriveType.Network || path.AsSpan(root.Length).Contains(':') ||
                IsReservedDeviceName(name))
                throw new InvalidDataException();

            // A local-looking path must not redirect the report to a UNC target through a junction.
            for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException();
        }
        return path;
    }

    private static bool IsNetworkOrDevicePath(string path) =>
        path.Length >= 2 && (path[0] is '/' or '\\') && (path[1] is '/' or '\\');

    private static bool IsReservedDeviceName(string name)
    {
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem[..3] is "COM" or "LPT") &&
             (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³'));
    }

    private static RecordProjection[] ExtractRecords(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var doc = JsonDocument.Parse(file);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            throw new InvalidDataException();

        // Only read the text property. Record keys, names, labels and other metadata are not part of extraction.
        return root.EnumerateArray().Select((record, index) =>
        {
            if (record.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var fields = record.EnumerateObject()
                .Where(property => property.Name.Equals("text", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (fields.Length != 1 || fields[0].Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException();
            return ProjectRecord(index + 1, fields[0].Value.GetString()!);
        }).ToArray();
    }

    private static RecordProjection ProjectRecord(int ordinal, string text)
    {
        var title = Cm3TitleEvidenceExtractor.Extract(text);
        var body = Cm3BodyEvidenceExtractor.Extract(text);
        if (title.FieldCount < 0 ||
            title.Status is not ("TitleEvidenceOnly" or "NoTitle" or "ConflictingTitles" or "NeedsReview") ||
            body.Status is not ("NoStructuredBody" or "NoEvidence" or "ReviewRequired" or "EvidenceExtracted"))
            throw new InvalidDataException();

        var titleItems = title.Items.Select(item =>
        {
            if (item.Status != "TitleEvidenceOnly" ||
                !item.Occurrences.Any(span => span.Start == item.Start && span.Length == item.Length))
                throw new InvalidDataException();
            ValidateSpan(text, item.Start, item.Length, item.Text);
            var occurrences = item.Occurrences.Select(span =>
            {
                ValidateSpan(text, span.Start, span.Length, item.Text);
                return new SpanProjection(span.Start, span.Length);
            }).ToArray();
            return new TitleItemProjection(item.Start, item.Length, item.Status, occurrences);
        }).ToArray();

        var bodyItems = body.Items.Select(item =>
        {
            if (item.State is not ("PerformedEvidence" or "Negated" or "Planned" or "History" or "Uncertain" or "Observation") ||
                item.Role is not ("PotentialProcedure" or "AuxiliaryStep" or "Context"))
                throw new InvalidDataException();
            ValidateSpan(text, item.Start, item.Length, item.Text);
            return new BodyItemProjection(item.Start, item.Length, item.State, item.Role);
        }).ToArray();

        return new(ordinal, new(title.FieldCount, title.Status, titleItems), new(body.Status, bodyItems));
    }

    private static void ValidateSpan(string source, int start, int length, string expectedText)
    {
        if (start < 0 || start > source.Length || length <= 0 || length > source.Length - start ||
            SplitsSurrogate(source, start) || SplitsSurrogate(source, start + length) ||
            !source.AsSpan(start, length).SequenceEqual(expectedText.AsSpan()))
            throw new InvalidDataException();
    }

    private static bool SplitsSurrogate(string source, int offset) =>
        offset > 0 && offset < source.Length &&
        char.IsHighSurrogate(source[offset - 1]) && char.IsLowSurrogate(source[offset]);

    private static SortedDictionary<string, int> CountBy(IEnumerable<string> labels)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var label in labels) counts[label] = counts.GetValueOrDefault(label) + 1;
        return counts;
    }

    private static void SaveNew(string path, byte[] payload)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".cm3-evidence-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(payload);
            }
            // A competing publisher cannot cause overwrite or a partially written report.
            File.Move(temporary, path, overwrite: false);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private sealed record Options(string Source, string Records, string Output);
    private sealed record SpanProjection(int Start, int Length);
    private sealed record TitleItemProjection(int Start, int Length, string Status, SpanProjection[] Occurrences);
    private sealed record TitleProjection(int FieldCount, string Status, TitleItemProjection[] Items);
    private sealed record BodyItemProjection(int Start, int Length, string State, string Role);
    private sealed record BodyProjection(string Status, BodyItemProjection[] Items);
    private sealed record RecordProjection(int RecordOrdinal, TitleProjection Title, BodyProjection Body);
}

