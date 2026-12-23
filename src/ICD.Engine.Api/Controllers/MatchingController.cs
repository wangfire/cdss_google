using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace ICD.Engine.Api.Controllers;

[ApiController]
[Route("api/v1/icd")]
public sealed class MatchingController : ControllerBase
{
    private readonly IICDMatchingOrchestrator _orchestrator;
    private readonly IManualReviewService _reviewService;
    private readonly MatchingLimitsOptions _limits;

    public MatchingController(
        IICDMatchingOrchestrator orchestrator,
        IManualReviewService reviewService,
        IOptions<MatchingLimitsOptions> limits)
    {
        _orchestrator = orchestrator;
        _reviewService = reviewService;
        _limits = limits.Value;
    }

    [HttpPost("match")]
    [HttpPost("matching")]
    public async Task<ActionResult<MatchResponseDto>> Match([FromBody] MatchRequestDto request, CancellationToken ct)
        => Ok(await _orchestrator.MatchAsync(request, ct));

    [HttpPost("match/batch")]
    public async Task<ActionResult<BatchMatchResponseDto>> MatchBatch([FromBody] BatchMatchRequestDto request, CancellationToken ct)
    {
        if (request.Items is null || request.Items.Count == 0)
            return BadRequest(new { error = "Batch items cannot be empty." });
        if (request.Items.Count > _limits.MaxBatchSize)
            return BadRequest(new { error = $"Batch size {request.Items.Count} exceeds MaxBatchSize={_limits.MaxBatchSize}." });

        return Ok(await _orchestrator.MatchBatchAsync(request, ct));
    }

    [HttpPost("parse")]
    public async Task<ActionResult<DiagnosisParseResult>> ParseOnly([FromBody] MatchRequestDto request, CancellationToken ct)
        => Ok(await _orchestrator.ParseOnlyAsync(request.DiagnosisText, request.Context, ct));

    [HttpGet("match/{matchId:guid}")]
    public async Task<ActionResult<MatchResponseDto>> GetMatchById(Guid matchId, CancellationToken ct)
    {
        var res = await _orchestrator.GetMatchByIdAsync(matchId, ct);
        return res is null ? NotFound() : Ok(res);
    }

    [HttpPost("review")]
    public async Task<ActionResult<ManualReviewResultDto>> SubmitReview([FromBody] ManualReviewRequestDto request, CancellationToken ct)
    {
        try
        {
            var result = await _reviewService.SubmitReviewAsync(request, ct);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [HttpGet("review/{matchAuditId:guid}")]
    public async Task<ActionResult<IReadOnlyList<ManualReviewResultDto>>> GetReviews(Guid matchAuditId, CancellationToken ct)
        => Ok(await _reviewService.GetReviewsByAuditIdAsync(matchAuditId, ct));
}
