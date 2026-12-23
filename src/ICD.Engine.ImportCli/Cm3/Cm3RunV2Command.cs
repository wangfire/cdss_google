using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ICD.Engine.AI.Cm3;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Matching;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using ICD.Engine.Infrastructure.Cm3.Terminology;
using ICD.Engine.Matching.Cm3;
using ICD.Engine.Parsing.Cm3.EvidenceGrounding;
using ICD.Engine.Parsing.Cm3.FactAssembly;
using Microsoft.Extensions.Options;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>
/// V1.0 双引擎离线只读执行入口：
/// --cm3-run-v2 --source synthetic|local --records &lt;records.json&gt; --index &lt;index.xlsx&gt; --output &lt;new.json&gt;
///   [--predictions-out &lt;new-pred.json&gt;] [--ai-enable] [--ai-endpoint &lt;url&gt;] [--ai-model &lt;name&gt;] [--ai-timeout &lt;sec&gt;]
/// 严禁覆盖已有文件、严禁写库、local 模式下严禁在输出中泄露病历原文。
/// </summary>
public static class Cm3RunV2Command
{
    private const string Usage =
        "用法：--cm3-run-v2 --source synthetic|local --records <records.json> --index <index.xlsx> --output <new.json> [--predictions-out <pred.json>] [--ai-enable] [--ai-endpoint http://127.0.0.1:11434] [--ai-model qwen2.5:7b] [--ai-timeout 60]";

    private static readonly JsonSerializerOptions JsonReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions JsonWriteOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            var opt = ParseArgs(args);
            if (!File.Exists(opt.RecordsPath) || !File.Exists(opt.IndexPath) ||
                File.Exists(opt.OutputPath) || Directory.Exists(opt.OutputPath) ||
                (opt.PredictionsOutPath is not null && (File.Exists(opt.PredictionsOutPath) || Directory.Exists(opt.PredictionsOutPath))))
            {
                throw new InvalidDataException("输入文件不存在或输出文件已存在（禁止覆盖）。");
            }

            var records = JsonSerializer.Deserialize<Cm3Record[]>(File.ReadAllText(opt.RecordsPath), JsonReadOpts)
                          ?? throw new InvalidDataException("records.json 格式无效。");

            var cm3Options = new Cm3Options
            {
                Ai = new Cm3AiOptions
                {
                    Enabled = opt.AiEnable,
                    Endpoint = opt.AiEndpoint ?? "http://127.0.0.1:11434/v1",
                    Model = opt.AiModel ?? "qwen2.5:7b",
                    TimeoutSeconds = opt.AiTimeoutSeconds ?? 60,
                    MaxConcurrency = 1,
                    MaxRetries = 1,
                    AllowExternalEndpoint = false
                }
            };

            var snapshotProvider = new FileCm3KnowledgeSnapshotProvider(opt.IndexPath);
            var aliasStore = Cm3TerminologyAliasStore.CreateFromEmbeddedV1();
            var matcher = new Cm3IndexMatcher(Options.Create(cm3Options), aliasStore);

            using var aiClient = opt.AiEnable ? new OpenAiCompatibleModelClient(cm3Options.Ai) : null;
            ICm3SemanticAssistService aiAssist = aiClient is not null
                ? new Cm3SemanticAssistService(aiClient)
                : new NullCm3SemanticAssistService();

            var extractor = new Cm3OperationFactExtractor(aiAssist, new Cm3EvidenceGrounder(), cm3Options);
            var orchestrator = new Cm3DualEngineOrchestrator(snapshotProvider, extractor, matcher, aiAssist);

            var snapshot = snapshotProvider.GetActiveSnapshot();
            var isLocal = string.Equals(opt.Source, "local", StringComparison.OrdinalIgnoreCase);

            var detailedResults = new List<object>(records.Length);
            var predictions = new List<Cm3Prediction>(records.Length);

            var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var degradedCount = 0;
            var totalFacts = 0;

            for (var i = 0; i < records.Length; i++)
            {
                var rec = records[i];
                var run = orchestrator.RunAsync(new Cm3ExtractionRequest(rec.Text, rec.RecordId, opt.AiEnable)).GetAwaiter().GetResult();
                if (run.AiDegraded) degradedCount++;
                totalFacts += run.Extraction.Facts.Count;

                foreach (var m in run.MatchResults)
                {
                    var key = m.Status.ToString();
                    statusCounts[key] = statusCounts.GetValueOrDefault(key) + 1;
                }

                // local 模式隐藏患者标识与原文摘录，只输出匿名序号、坐标与结构化状态/路径/编码
                detailedResults.Add(new
                {
                    recordIndex = i + 1,
                    recordId = isLocal ? $"R{i + 1:D2}" : rec.RecordId,
                    sessionCount = run.Extraction.Sessions.Count,
                    aiDegraded = run.AiDegraded,
                    degradeReason = run.DegradeReason,
                    evidenceGroundingRate = run.Extraction.EvidenceGroundingRate,
                    rejectedUnverifiedQuoteCount = run.Extraction.RejectedUnverifiedQuoteCount,
                    facts = run.Extraction.Facts.Select(f => new
                    {
                        f.FactId,
                        f.SessionId,
                        action = isLocal ? (f.Action.Normalized ?? "[redacted]") : f.Action.Raw,
                        executionStatus = f.ExecutionStatus,
                        independence = f.Independence,
                        temporalScope = f.TemporalScope,
                        f.Laterality,
                        f.ExtractionConfidence,
                        f.ReviewFlags,
                        evidenceSpans = run.Extraction.Evidences
                            .Where(e => e.FactId == f.FactId)
                            .Select(e => new { e.EvidenceId, e.Field, e.Start, e.Length, e.VerificationStatus, e.EvidenceRole, e.SourceSection })
                    }),
                    matches = run.MatchResults.Select(m => new
                    {
                        m.FactId,
                        m.SearchCompleted,
                        m.Status,
                        m.IndexMatchConfidence,
                        m.VisitedNodeCount,
                        m.ExpandedBranchCount,
                        m.MaxReferralDepthReached,
                        m.SearchIncompleteReason,
                        m.ReviewReasons,
                        candidates = m.Candidates.Select(c => new
                        {
                            c.CodeExpression,
                            c.CodeExpressionType,
                            c.CodeApproved,
                            c.SourceNodeIds,
                            c.FullIndexPath,
                            pathCount = c.Paths.Count,
                            c.MatchSources,
                            c.ReviewReasons,
                            c.IndexMatchConfidence
                        }),
                        partialPathCount = m.PartialPaths.Count,
                        unresolvedReferralCount = m.UnresolvedReferrals.Count,
                        differenceExplanation = isLocal ? null : m.CandidateDifferenceExplanation
                    })
                });

                // 生成兼容 --benchmark-cm3 --predictions 的标准预测对象（保留原始 recordId 用于本地离线配对评分）
                var performedMatches = run.Extraction.Facts
                    .Zip(run.MatchResults, (fact, match) => (fact, match))
                    .Where(pair => pair.fact.ExecutionStatus is Cm3ExecutionStatus.Performed
                        or Cm3ExecutionStatus.PartiallyPerformed or Cm3ExecutionStatus.AbortedAfterPartial)
                    .Where(pair => pair.match.Status != Cm3MatchStatus.OmittedByIndexRule)
                    .Select(pair =>
                    {
                        var primaryEv = run.Extraction.Evidences.FirstOrDefault(e =>
                            e.FactId == pair.fact.FactId && e.Start.HasValue && e.Length.HasValue);
                        var opName = !string.IsNullOrWhiteSpace(pair.fact.SourceTitleText)
                            ? pair.fact.SourceTitleText
                            : (pair.fact.Target?.Raw ?? pair.fact.AnatomicalSite ?? string.Empty) + pair.fact.Action.Raw;

                        var cands = pair.match.Candidates.SelectMany(c =>
                            c.Paths.Select(p => new Cm3Candidate(
                                Code: c.CodeExpression,
                                Path: p.SourceNodeIds.ToArray(),
                                SourceRow: p.ExcelRows.Count > 0 ? p.ExcelRows[^1] : null))).ToArray();

                        return new Cm3Operation(
                            Name: opName,
                            Candidates: cands,
                            Start: primaryEv?.Start,
                            Length: primaryEv?.Length,
                            Reason: pair.match.Status.ToString(),
                            Complete: pair.match.SearchCompleted);
                    }).ToArray();

                predictions.Add(new Cm3Prediction(rec.RecordId, performedMatches, run.AiDegraded ? $"AiDegraded:{run.DegradeReason}" : null));
            }

            var report = new
            {
                schemaVersion = "cm3-dual-engine-v2-run-v1",
                source = opt.Source,
                aiEnabled = opt.AiEnable,
                aiModel = opt.AiEnable ? cm3Options.Ai.Model : null,
                knowledge = new
                {
                    snapshot.Version.VersionId,
                    snapshot.Version.Sha256,
                    nodeCount = snapshot.NodesById.Count
                },
                summary = new
                {
                    recordCount = records.Length,
                    totalFacts,
                    degradedRecordCount = degradedCount,
                    matchStatusCounts = statusCounts
                },
                records = detailedResults
            };

            SaveNewFile(opt.OutputPath, JsonSerializer.SerializeToUtf8Bytes(report, JsonWriteOpts));
            if (opt.PredictionsOutPath is not null)
                SaveNewFile(opt.PredictionsOutPath, JsonSerializer.SerializeToUtf8Bytes(predictions, JsonWriteOpts));

            output.WriteLine($"CM3 V2 双引擎离线运行完成：records={records.Length}, facts={totalFacts}, aiDegraded={degradedCount}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            error.WriteLine(Usage);
            error.WriteLine($"参数或输入校验失败：{ex.GetType().Name}");
            return 2;
        }
        catch (Exception ex)
        {
            error.WriteLine($"CM3 V2 双引擎离线执行失败：{ex.GetType().Name}");
            return 1;
        }
    }

    private static void SaveNewFile(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(bytes);
    }

    private sealed record CliOptions(
        string Source,
        string RecordsPath,
        string IndexPath,
        string OutputPath,
        string? PredictionsOutPath,
        bool AiEnable,
        string? AiEndpoint,
        string? AiModel,
        int? AiTimeoutSeconds);

    private static CliOptions ParseArgs(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "--cm3-run-v2", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();

        string? source = null, records = null, index = null, output = null, predOut = null, aiEndpoint = null, aiModel = null;
        int? aiTimeout = null;
        var aiEnable = false;

        for (var i = 1; i < args.Length; i++)
        {
            var flag = args[i];
            if (flag == "--ai-enable") { aiEnable = true; continue; }
            if (i + 1 >= args.Length) throw new InvalidDataException();
            var val = args[++i];
            switch (flag)
            {
                case "--source": source = val; break;
                case "--records": records = val; break;
                case "--index": index = val; break;
                case "--output": output = val; break;
                case "--predictions-out": predOut = val; break;
                case "--ai-endpoint": aiEndpoint = val; break;
                case "--ai-model": aiModel = val; break;
                case "--ai-timeout":
                    if (!int.TryParse(val, out var t) || t <= 0) throw new InvalidDataException();
                    aiTimeout = t;
                    break;
                default:
                    throw new InvalidDataException();
            }
        }

        if (source is not ("synthetic" or "local") ||
            string.IsNullOrWhiteSpace(records) ||
            string.IsNullOrWhiteSpace(index) ||
            string.IsNullOrWhiteSpace(output))
            throw new InvalidDataException();

        return new CliOptions(source, records, index, output, predOut, aiEnable, aiEndpoint, aiModel, aiTimeout);
    }
}
