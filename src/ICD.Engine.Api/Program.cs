using System.Text.Json.Serialization;
using ICD.Engine.AI;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Infrastructure;
using ICD.Engine.Matching;
using ICD.Engine.Parsing;
using ICD.Engine.Rules;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, lc) => lc
    .ReadFrom.Configuration(ctx.Configuration)
    .WriteTo.Console());

builder.Services.Configure<MatchingLimitsOptions>(builder.Configuration.GetSection(MatchingLimitsOptions.SectionName));
builder.Services.Configure<FeatureFlagsOptions>(builder.Configuration.GetSection(FeatureFlagsOptions.SectionName));
builder.Services.Configure<SnapshotOptions>(builder.Configuration.GetSection(SnapshotOptions.SectionName));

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
