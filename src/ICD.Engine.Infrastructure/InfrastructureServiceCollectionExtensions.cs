using ICD.Engine.Application.Interfaces;
using ICD.Engine.Infrastructure.Importers;
using ICD.Engine.Infrastructure.Persistence;
using ICD.Engine.Infrastructure.Services;
using ICD.Engine.Infrastructure.Snapshots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ICD.Engine.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddIcdInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connStr = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION");

        if (!string.IsNullOrWhiteSpace(connStr))
        {
            services.AddDbContext<IcdEngineDbContext>(opt => opt.UseSqlServer(connStr));
        }

        services.AddSingleton<IKnowledgeSnapshotProvider, KnowledgeSnapshotProvider>();
        services.AddScoped<ICommonIndexImporter, CommonIndexExcelImporter>();
        services.AddScoped<IClinicalV2Importer, ClinicalV2ExcelImporter>();
        services.AddScoped<ISpecializedKnowledgeImporter, SpecializedKnowledgeImporter>();
        services.AddScoped<IKnowledgeImportCoordinator, KnowledgeImportCoordinator>();
        services.AddScoped<IDatasetQueryService, DatasetQueryService>();
        services.AddScoped<IDatasetReviewService, DatasetReviewService>();
        services.AddScoped<IMatchAuditRepository, SqlMatchAuditRepository>();
        services.AddScoped<IManualReviewService, ManualReviewService>();
        return services;
    }
}
