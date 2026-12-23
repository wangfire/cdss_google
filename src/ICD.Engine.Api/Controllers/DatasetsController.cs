using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace ICD.Engine.Api.Controllers;

[ApiController]
[Route("api/v1/icd")]
public sealed class DatasetsController : ControllerBase
{
    private readonly IDatasetQueryService _queryService;

    public DatasetsController(IDatasetQueryService queryService)
    {
        _queryService = queryService;
    }

    [HttpGet("datasets/active")]
    public async Task<ActionResult<ActiveDatasetsStatusDto>> GetActiveStatus(CancellationToken ct)
        => Ok(await _queryService.GetActiveStatusAsync(ct));

    [HttpGet("index/nodes/{sourceId:int}/path")]
    public async Task<ActionResult<IndexNodePathDto>> GetNodePath(int sourceId, [FromQuery] long? datasetVersionId, CancellationToken ct)
    {
        try
        {
            var result = await _queryService.GetNodePathAsync(sourceId, datasetVersionId, ct);
            return result is null ? NotFound() : Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("index/nodes/{sourceId:int}/children")]
    public async Task<ActionResult<IReadOnlyList<IndexNodeSummaryDto>>> GetChildren(int sourceId, [FromQuery] long? datasetVersionId, CancellationToken ct)
    {
        try
        {
            return Ok(await _queryService.GetChildrenAsync(sourceId, datasetVersionId, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("index/search")]
    public async Task<ActionResult<IReadOnlyList<IndexNodeSummaryDto>>> Search([FromQuery] string keyword, [FromQuery] int limit = 20, [FromQuery] long? datasetVersionId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return BadRequest("keyword is required.");
        try
        {
            return Ok(await _queryService.SearchNodesAsync(keyword, limit, datasetVersionId, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("clinical/by-subcategory/{subcat}")]
    public async Task<ActionResult<IReadOnlyList<ClinicalCodeDto>>> GetClinicalBySubcat(string subcat, [FromQuery] long? datasetVersionId, CancellationToken ct)
    {
        try
        {
            return Ok(await _queryService.GetClinicalBySubcategoryAsync(subcat, datasetVersionId, ct));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }
}
