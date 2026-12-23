using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ICD.Engine.Api.Controllers;

[ApiController]
[Route("api/v1/admin")]
public sealed class AdminKnowledgeController : ControllerBase
{
    private readonly IKnowledgeImportCoordinator _coordinator;
    private readonly IDatasetQueryService _queryService;
    private readonly IDatasetReviewService _reviewService;

    public AdminKnowledgeController(
        IKnowledgeImportCoordinator coordinator,
        IDatasetQueryService queryService,
        IDatasetReviewService reviewService)
    {
        _coordinator = coordinator;
        _queryService = queryService;
        _reviewService = reviewService;
    }

    [HttpPost("datasets/import/common-index")]
    public async Task<ActionResult<ImportSummaryDto>> ImportCommonIndex([FromBody] ImportFileRequest req, CancellationToken ct)
    {
        var summary = await _coordinator.ImportCommonIndexAsync(req.ExcelFilePath, req.VersionCode, req.ImportedBy ?? "admin", req.ColdStartDraftOutputPath, ct);
        return Ok(summary);
    }

    [HttpPost("datasets/import/clinical-v2")]
    public async Task<ActionResult<ImportSummaryDto>> ImportClinicalV2([FromBody] ImportFileRequest req, CancellationToken ct)
    {
        var summary = await _coordinator.ImportClinicalV2Async(req.ExcelFilePath, req.VersionCode, req.ImportedBy ?? "admin", ct);
        return Ok(summary);
    }

    [HttpPost("datasets/{versionId:long}/activate")]
    public async Task<IActionResult> ActivateDataset(long versionId, CancellationToken ct)
    {
        await _coordinator.ActivateDatasetAsync(versionId, ct);
        return NoContent();
    }

    [HttpGet("datasets/{versionId:long}/quality-report")]
    public async Task<ActionResult<DatasetQualityReportDto>> GetQualityReport(long versionId, CancellationToken ct)
    {
        try
        {
            var report = await _queryService.GetQualityReportAsync(versionId, ct);
            return report is null ? NotFound() : Ok(report);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpPost("index/redirects/{edgeId:long}/review")]
    public async Task<ActionResult<RedirectEdgeDto>> ReviewRedirect(long edgeId, [FromBody] RedirectEdgeReviewRequest request, CancellationToken ct)
        => Ok(await _reviewService.ReviewRedirectEdgeAsync(edgeId, request, ct));

    [HttpPost("index/semantic-tags/{datasetVersionId:long}/review")]
    public async Task<ActionResult<SemanticTagDto>> ReviewSemanticTag(long datasetVersionId, [FromBody] SemanticTagReviewRequest request, CancellationToken ct)
        => Ok(await _reviewService.ReviewSemanticTagAsync(datasetVersionId, request, ct));

    public sealed record ImportFileRequest(string ExcelFilePath, string VersionCode, string? ImportedBy, string? ColdStartDraftOutputPath);
}
