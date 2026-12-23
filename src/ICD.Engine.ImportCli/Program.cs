using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.ImportCli;
using ICD.Engine.Infrastructure;
using ICD.Engine.Matching;
using ICD.Engine.Parsing;
using ICD.Engine.Rules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// Explicit CM3 M3 independent persistence commands (cannot trigger diagnostic default import).
if (ICD.Engine.ImportCli.Cm3.Cm3PersistenceCommand.CanHandle(args))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3PersistenceCommand.Run(args, Console.Out, Console.Error);
    return;
}

// Explicit CM3 V2 label validation and layered evaluation cannot enter any import command.
if (args.Any(a => a.StartsWith("--cm3-validate-labels", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3ValidateLabelsCommand.Run(args, Console.Out, Console.Error);
    return;
}

if (args.Any(a => a.StartsWith("--cm3-eval-v2", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3EvalV2Command.Run(args, Console.Out, Console.Error);
    return;
}

// Explicit CM3 V2 dual-engine offline runner cannot enter any import or scoring command.
if (args.Any(a => a.StartsWith("--cm3-run-v2", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3RunV2Command.Run(args, Console.Out, Console.Error);
    return;
}

// Explicit CM3 operation/path evidence review cannot enter any import or scoring command.
if (args.Any(a => a.StartsWith("--cm3-review", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3OperationReview.Run(args, Console.Out, Console.Error);
    return;
}

// Explicit unlabeled CM3 evidence handling must precede other CM3 and diagnostic commands.
if (args.Any(a => a.StartsWith("--cm3-extract", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3Extract.Run(args, Console.Out, Console.Error);
    return;
}

// CM3 preflight is read-only, including mixed or malformed arguments. Never reach default import.
if (args.Any(a => a.StartsWith("--cm3", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3IndexInspect.Run(args, Console.Out, Console.Error);
    return;
}

// CM3 评测只读本地文件。在配置诊断服务之前分流，参数错误也不得进入默认知识导入。
if (args.Any(a => a.StartsWith("--benchmark-cm3", StringComparison.OrdinalIgnoreCase)))
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Environment.ExitCode = ICD.Engine.ImportCli.Cm3.Cm3Benchmark.Run(args, Console.Out);
    return;
}

// 旧版无参调用仍执行默认导入。未知命令（含拼错的评测命令）不能触发数据库写入。
if (args.Length > 0 && args[0] is not ("--import-phase2" or "--benchmark-clinical-v2")
    && !(args[0] == "--demo" && args.Length >= 2))
{
    Console.Error.WriteLine("命令无效，未执行导入。请核对 --benchmark-cm3 等命令及参数。");
    Environment.ExitCode = 2;
    return;
}

var devConfigPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/ICD.Engine.Api/appsettings.Development.json"));
var repoRoot = Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "knowledge"))
    ? Directory.GetCurrentDirectory()
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

var configBuilder = new ConfigurationBuilder()
    .AddEnvironmentVariables();

if (File.Exists(devConfigPath))
    configBuilder.AddJsonFile(devConfigPath, optional: true);

var localDevFromRoot = Path.Combine(repoRoot, "src/ICD.Engine.Api/appsettings.Development.json");
if (File.Exists(localDevFromRoot))
    configBuilder.AddJsonFile(localDevFromRoot, optional: true);

var configuration = configBuilder.Build();

var services = new ServiceCollection();
services.AddSingleton<IConfiguration>(configuration);
services.Configure<MatchingLimitsOptions>(_ => { });
services.AddIcdInfrastructure(configuration);
services.AddSingleton<IDiagnosisParserPipeline, RuleAndDictionaryDiagnosisParser>();
services.AddSingleton<ILeadTermGenerator, LeadTermGenerator>();
services.AddSingleton<IIndexTreeMatcher, IndexTreeMatcher>();
services.AddSingleton<IPathSemanticValidator, PathSemanticValidator>();
services.AddSingleton<IClassificationRuleValidator, ClassificationRuleValidator>();
services.AddSingleton<IClinicalCodeDrillDownService, ClinicalCodeDrillDownService>();
services.AddSingleton<ICandidateRanker, CandidateRanker>();
services.AddSingleton<IMatchingStrategy, CommonIcdStrategy>();
services.AddSingleton<IMatchingStrategy, NeoplasmStrategy>();
services.AddSingleton<IMatchingStrategy, DrugPoisoningStrategy>();
services.AddSingleton<IMatchingStrategy, ExternalCauseStrategy>();
services.AddSingleton<IMatchingStrategy, AbortionStrategy>();
services.AddSingleton<IStrategyRouter, StrategyRouter>();
services.AddScoped<IICDMatchingOrchestrator, ICDMatchingOrchestrator>();

await using var sp = services.BuildServiceProvider();

// 支持 --demo "诊断名称" 实时端到端匹配演示
if (args.Length >= 2 && args[0] == "--demo")
{
    var diag = args[1];
    var snap = sp.GetRequiredService<IKnowledgeSnapshotProvider>();
    await snap.ReloadAsync(CancellationToken.None);
    var orchestrator = sp.GetRequiredService<IICDMatchingOrchestrator>();
    var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag), CancellationToken.None);

    var json = JsonSerializer.Serialize(resp, new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    });
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Console.WriteLine(json);
    return;
}

if (args.Length >= 1 && args[0] == "--import-phase2")
{
    var phase2Importer = sp.GetRequiredService<ISpecializedKnowledgeImporter>();
    var knowledgeDir = Path.Combine(repoRoot, "knowledge");
    Console.WriteLine("=== 导入并激活 Phase 2 专业知识表（肿瘤/形态学/药物/流产/损伤外因）===");
    var summaries = await phase2Importer.ImportAllPhase2Async(knowledgeDir, "ImportCli-Phase2", CancellationToken.None);
    foreach (var s in summaries)
    {
        Console.WriteLine($"[{s.DatasetType}] Ver={s.VersionCode}, Rows={s.TotalRows}, Codes={s.CodeSplitRows}, Closures={s.ClosureRows}, Redirects={s.RedirectEdgesTotal} (Resolved={s.RedirectResolvedCount}), Elapsed={s.Elapsed.TotalSeconds:F2}s");
    }
    return;
}

if (args.Length >= 1 && args[0] == "--benchmark-clinical-v2")
{
    var inputExcel = Path.Combine(repoRoot, "knowledge", "国家临床版ICD-10疾病编码2.0(2022汇总版).xlsx");
    var outputExcel = args.Length >= 2
        ? Path.GetFullPath(args[1])
        : Path.Combine(repoRoot, "output", "国家临床版ICD10_V2.0_全量智能匹配评测对照表.xlsx");
    await ClinicalV2BenchmarkRunner.RunAsync(sp, inputExcel, outputExcel, CancellationToken.None);
    return;
}

var coordinator = sp.GetRequiredService<IKnowledgeImportCoordinator>();
var queryService = sp.GetRequiredService<IDatasetQueryService>();

var commonExcel = Path.Combine(repoRoot, "knowledge", "ICD诊断索引表.xlsx");
var clinicalExcel = Path.Combine(repoRoot, "knowledge", "国家临床版ICD-10疾病编码2.0(2022汇总版).xlsx");
var draftOut = Path.Combine(repoRoot, "artifacts", "seed-terms.draft.json");

Console.WriteLine("=== 1. 导入 国家临床版 ICD-10 疾病编码 2.0 ===");
var clinSummary = await coordinator.ImportClinicalV2Async(clinicalExcel, "CLIN-V2.0-2022", "ImportCli", CancellationToken.None);
Console.WriteLine($"导入完成: VersionId={clinSummary.DatasetVersionId}, Rows={clinSummary.TotalRows}, Elapsed={clinSummary.Elapsed.TotalSeconds:F2}s");
await coordinator.ActivateDatasetAsync(clinSummary.DatasetVersionId, CancellationToken.None);
Console.WriteLine("临床版 2.0 已激活。");

Console.WriteLine("\n=== 2. 导入 普通 ICD 诊断索引表并生成结构化图谱 ===");
var idxSummary = await coordinator.ImportCommonIndexAsync(commonExcel, "IDX-COMMON-V2.1", "ImportCli", draftOut, CancellationToken.None);
Console.WriteLine($"导入完成: VersionId={idxSummary.DatasetVersionId}, Nodes={idxSummary.TotalRows}, Codes={idxSummary.CodeSplitRows}, Closures={idxSummary.ClosureRows}, Elapsed={idxSummary.Elapsed.TotalSeconds:F2}s");
Console.WriteLine($"转引边统计: Total={idxSummary.RedirectEdgesTotal}, Resolved={idxSummary.RedirectResolvedCount}, ExternalTable={idxSummary.RedirectExternalTableCount}, Ambiguous={idxSummary.RedirectAmbiguousCount}, Unresolved={idxSummary.RedirectUnresolvedCount}");
Console.WriteLine($"语义标签数: {idxSummary.SemanticTagCount}, 质检记录数: {idxSummary.QualityIssuesCount}");
Console.WriteLine($"冷启动词典草稿: {idxSummary.ColdStartDraftPath}");

await coordinator.ActivateDatasetAsync(idxSummary.DatasetVersionId, CancellationToken.None);
Console.WriteLine("普通索引数据集已激活。");

Console.WriteLine("\n=== 3. 生成全量质检体检报告 ===");
var report = await queryService.GetQualityReportAsync(idxSummary.DatasetVersionId, CancellationToken.None);
if (report != null)
{
    Console.WriteLine($"版本={report.VersionCode} | 状态={report.ImportStatus} | IsActive={report.IsActive}");
    Console.WriteLine($"总节点={report.TotalNodes}, 总拆分编码={report.TotalCodes}, 语义标签={report.SemanticTagCount}");
    Console.WriteLine($"转引图谱: Total={report.RedirectTotal}, Resolved={report.RedirectResolved}, ExternalTable={report.RedirectExternalTable}, Ambiguous={report.RedirectAmbiguous}, Unresolved={report.RedirectUnresolved}");
    Console.WriteLine($"质检汇总: 环/孤儿={report.CycleOrOrphanCount}, 层级跳跃={report.LevelJumpCount}, 跨属疑似={report.SuspectCrossTaxonCount}, 空叶节点={report.EmptyLeafCount}, 标签冲突={report.SemanticTagConflicts}");
    Console.WriteLine($"临床版2.0亚目覆盖率: {report.ClinicalSubcategoryCoverageRate}%");
}
