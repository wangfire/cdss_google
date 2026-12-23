using System.Text.Json.Serialization;
using ICD.Engine.AI;
using ICD.Engine.AI.Cm3;
using ICD.Engine.Api.Services;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Matching;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Infrastructure;
using ICD.Engine.Infrastructure.Cm3.Persistence;
using ICD.Engine.Infrastructure.Cm3.Terminology;
using ICD.Engine.Matching;
using ICD.Engine.Matching.Cm3;
using ICD.Engine.Parsing;
using ICD.Engine.Parsing.Cm3.EvidenceGrounding;
using ICD.Engine.Parsing.Cm3.FactAssembly;
using ICD.Engine.Rules;
using Microsoft.Extensions.Options;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, lc) => lc
    .ReadFrom.Configuration(ctx.Configuration)
    .WriteTo.Console());

builder.Services.Configure<MatchingLimitsOptions>(builder.Configuration.GetSection(MatchingLimitsOptions.SectionName));
builder.Services.Configure<FeatureFlagsOptions>(builder.Configuration.GetSection(FeatureFlagsOptions.SectionName));
builder.Services.Configure<SnapshotOptions>(builder.Configuration.GetSection(SnapshotOptions.SectionName));
builder.Services.Configure<Cm3Options>(builder.Configuration.GetSection(Cm3Options.SectionName));

builder.Services.AddIcdInfrastructure(builder.Configuration);

// 核心业务引擎 DI 装配
builder.Services.AddSingleton<IDiagnosisParserPipeline, RuleAndDictionaryDiagnosisParser>();
builder.Services.AddSingleton<ILeadTermGenerator, LeadTermGenerator>();
builder.Services.AddSingleton<IIndexTreeMatcher, IndexTreeMatcher>();
builder.Services.AddSingleton<IPathSemanticValidator, PathSemanticValidator>();
builder.Services.AddSingleton<IClassificationRuleValidator, ClassificationRuleValidator>();
builder.Services.AddSingleton<IClinicalCodeDrillDownService, ClinicalCodeDrillDownService>();
builder.Services.AddSingleton<ICandidateRanker, CandidateRanker>();
builder.Services.AddSingleton<IMatchingStrategy, CommonIcdStrategy>();
builder.Services.AddSingleton<IMatchingStrategy, NeoplasmStrategy>();
builder.Services.AddSingleton<IMatchingStrategy, DrugPoisoningStrategy>();
builder.Services.AddSingleton<IMatchingStrategy, ExternalCauseStrategy>();
builder.Services.AddSingleton<IMatchingStrategy, AbortionStrategy>();
builder.Services.AddSingleton<IStrategyRouter, StrategyRouter>();
builder.Services.AddSingleton<IExternalSemanticAssistClient, NullExternalSemanticAssistClient>();
builder.Services.AddScoped<IICDMatchingOrchestrator, ICDMatchingOrchestrator>();

// CM3 手术事实抽取与索引推理双引擎独立 DI 装配（与诊断引擎物理隔离；有库优先数据库激活快照，无库优雅回退文件快照）
var cm3DbConn = builder.Configuration.GetConnectionString("IcdEngineDb")
    ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION");
if (!string.IsNullOrWhiteSpace(cm3DbConn))
{
    builder.Services.AddSingleton<ICm3KnowledgeStore>(_ => new Cm3IndexImportService(cm3DbConn));
}

builder.Services.AddSingleton(sp =>
{
    var cm3Opts = sp.GetRequiredService<IOptions<Cm3Options>>().Value;
    var env = sp.GetRequiredService<IWebHostEnvironment>();
    var store = sp.GetService<ICm3KnowledgeStore>();
    return new ApiCm3KnowledgeSnapshotProvider(cm3Opts.WorkbookPath, env.ContentRootPath, store);
});
builder.Services.AddSingleton<ICm3KnowledgeSnapshotProvider>(sp => sp.GetRequiredService<ApiCm3KnowledgeSnapshotProvider>());
builder.Services.AddSingleton<ICm3TerminologyAliasStore>(_ => Cm3TerminologyAliasStore.CreateFromEmbeddedV1());
builder.Services.AddSingleton<ICm3IndexMatcher, Cm3IndexMatcher>();
builder.Services.AddSingleton<Cm3EvidenceGrounder>();
builder.Services.AddSingleton<ICm3EvidenceGrounder>(sp => sp.GetRequiredService<Cm3EvidenceGrounder>());
builder.Services.AddSingleton<ICm3SemanticAssistService>(sp =>
{
    var cm3Opts = sp.GetRequiredService<IOptions<Cm3Options>>().Value;
    if (!cm3Opts.Ai.Enabled)
        return new NullCm3SemanticAssistService();
    var client = sp.GetRequiredService<OpenAiCompatibleModelClient>();
    return new Cm3SemanticAssistService(client);
});
builder.Services.AddSingleton(sp =>
{
    var cm3Opts = sp.GetRequiredService<IOptions<Cm3Options>>().Value;
    return new OpenAiCompatibleModelClient(cm3Opts.Ai);
});
builder.Services.AddSingleton<ICm3OperationFactExtractor>(sp =>
{
    var aiAssist = sp.GetRequiredService<ICm3SemanticAssistService>();
    var grounder = sp.GetRequiredService<Cm3EvidenceGrounder>();
    var cm3Opts = sp.GetRequiredService<IOptions<Cm3Options>>().Value;
    return new Cm3OperationFactExtractor(aiAssist, grounder, cm3Opts);
});
builder.Services.AddSingleton<Cm3DualEngineOrchestrator>();

builder.Services.AddControllers()
    .AddJsonOptions(opts => opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHealthChecks();

var app = builder.Build();

// 启动预热进程内不可变内存快照
var snapOpts = app.Configuration.GetSection(SnapshotOptions.SectionName).Get<SnapshotOptions>() ?? new SnapshotOptions();
if (snapOpts.WarmupOnStartup)
{
    var provider = app.Services.GetRequiredService<IKnowledgeSnapshotProvider>();
    try
    {
        await provider.ReloadAsync(CancellationToken.None);
        Log.Information("Knowledge snapshot warmed up successfully: {IndexVer} / {ClinVer}",
            provider.Current.CommonIndexVersionCode, provider.Current.ClinicalV2VersionCode);
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Snapshot warmup skipped or failed during startup.");
        if (snapOpts.FailStartupIfNoActiveDataset) throw;
    }
}

// 预热 CM3 知识快照（优先加载 SQL Server 已激活 CM3_INDEX 版本，无库或未激活时优雅保留文件快照；绝不阻塞原 ICD-10 诊断启动）
var cm3SnapProvider = app.Services.GetRequiredService<ApiCm3KnowledgeSnapshotProvider>();
if (cm3SnapProvider.PersistenceConfigured)
{
    var (switched, msg) = await cm3SnapProvider.InitializeFromStoreAsync(CancellationToken.None);
    Log.Information("CM3 database snapshot warmup: switched={Switched}, message={Message}", switched, msg);
}
if (cm3SnapProvider.IsAvailable)
{
    var cm3Snap = cm3SnapProvider.GetActiveSnapshot();
    Log.Information("CM3 knowledge snapshot active: source={Source}, version={VersionId}, nodes={NodeCount}, roots={RootCount}",
        cm3SnapProvider.SnapshotSource, cm3Snap.Version.VersionId, cm3Snap.NodesById.Count, cm3Snap.RootIds.Length);
}
else
{
    Log.Warning("CM3 knowledge snapshot unavailable: {Reason}", cm3SnapProvider.UnavailableReason);
}

app.UseExceptionHandler(errApp =>
{
    errApp.Run(async ctx =>
    {
        ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsJsonAsync(new { error = "Internal server error", traceId = ctx.TraceIdentifier });
    });
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();
app.MapHealthChecks("/health");
app.Run();
