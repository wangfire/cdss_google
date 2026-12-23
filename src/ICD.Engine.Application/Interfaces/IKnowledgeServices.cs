using ICD.Engine.Application.DTOs;

namespace ICD.Engine.Application.Interfaces;

/// <summary>Phase 1 知识库导入协调器</summary>
public interface IKnowledgeImportCoordinator
{
    Task<ImportSummaryDto> ImportCommonIndexAsync(
        string excelFilePath,
        string versionCode,
        string importedBy,
        string? coldStartDraftOutputPath,
        CancellationToken ct);

    Task<ImportSummaryDto> ImportClinicalV2Async(
        string excelFilePath,
        string versionCode,
        string importedBy,
        CancellationToken ct);

    Task ActivateDatasetAsync(long datasetVersionId, CancellationToken ct);
}

public interface ICommonIndexImporter
{
    Task<ImportSummaryDto> ImportAsync(
        string excelFilePath,
        string versionCode,
        string importedBy,
        string? coldStartDraftOutputPath,
        CancellationToken ct);
}

public interface IClinicalV2Importer
{
    Task<ImportSummaryDto> ImportAsync(
        string excelFilePath,
        string versionCode,
        string importedBy,
        CancellationToken ct);
}

/// <summary>Phase 2 专业索引导入适配器预留接口（损伤外因树）</summary>
public interface ITreeKnowledgeImporter
{
    string DatasetType { get; }
    Task<ImportSummaryDto> ImportTreeAsync(string excelFilePath, string versionCode, string importedBy, CancellationToken ct);
}

/// <summary>Phase 2 专业矩阵表导入适配器预留接口（肿瘤/药物/流产）</summary>
public interface IMatrixKnowledgeImporter
{
    string DatasetType { get; }
    Task<ImportSummaryDto> ImportMatrixAsync(string excelFilePath, string versionCode, string importedBy, CancellationToken ct);
}

/// <summary>Phase 2 专业字典导入适配器预留接口（肿瘤形态学）</summary>
public interface IDictionaryKnowledgeImporter
{
    string DatasetType { get; }
    Task<ImportSummaryDto> ImportDictionaryAsync(string excelFilePath, string versionCode, string importedBy, CancellationToken ct);
}

/// <summary>Phase 2 专业知识表统一导入服务（5 套专业表：肿瘤/形态学/药物/流产/损伤外因）。</summary>
public interface ISpecializedKnowledgeImporter
{
    Task EnsureSchemaAsync(CancellationToken ct);
    Task<IReadOnlyList<ImportSummaryDto>> ImportAllPhase2Async(string knowledgeDirectory, string importedBy, CancellationToken ct);
}

public interface IDatasetQueryService
{
    Task<ActiveDatasetsStatusDto> GetActiveStatusAsync(CancellationToken ct);
    Task<DatasetQualityReportDto?> GetQualityReportAsync(long datasetVersionId, CancellationToken ct);
    Task<IndexNodePathDto?> GetNodePathAsync(int sourceId, long? datasetVersionId, CancellationToken ct);
    Task<IReadOnlyList<IndexNodeSummaryDto>> GetChildrenAsync(int sourceId, long? datasetVersionId, CancellationToken ct);
    Task<IReadOnlyList<IndexNodeSummaryDto>> SearchNodesAsync(string keyword, int limit, long? datasetVersionId, CancellationToken ct);
    Task<IReadOnlyList<ClinicalCodeDto>> GetClinicalBySubcategoryAsync(string subcategoryPrefix, long? datasetVersionId, CancellationToken ct);
}

public interface IDatasetReviewService
{
    Task<RedirectEdgeDto> ReviewRedirectEdgeAsync(long edgeId, RedirectEdgeReviewRequest request, CancellationToken ct);
    Task<SemanticTagDto> ReviewSemanticTagAsync(long datasetVersionId, SemanticTagReviewRequest request, CancellationToken ct);
}
