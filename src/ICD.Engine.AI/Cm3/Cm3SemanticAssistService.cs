using ICD.Engine.AI.Cm3.Prompts;
using ICD.Engine.AI.Cm3.Schemas;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.AI.Cm3;

/// <summary>
/// CM3 三阶段受控语义辅助服务实现：
/// ① 自由文本事实草稿抽取 ② 索引闭集词表对齐 ③ 多候选差异解读。
/// 严禁输出任何 CM3 编码或自创节点 ID；异常全部转化为明确 DegradeReason 供上游优雅降级。
/// </summary>
public sealed class Cm3SemanticAssistService : ICm3SemanticAssistService
{
    private readonly IPrivateModelClient _client;

    public bool IsEnabled => _client.IsEnabled;

    public Cm3SemanticAssistService(IPrivateModelClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<Cm3AiDraftExtractionResponse> ExtractOperationDraftsAsync(
        string sessionText,
        Cm3SessionSegment session,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!_client.IsEnabled)
            return new Cm3AiDraftExtractionResponse(
                false, Array.Empty<Cm3OperationDraft>(), Array.Empty<Cm3OperationRelation>(),
                Cm3DegradeReason.EndpointUnavailable, "AiDisabled");

        var userPrompt = Cm3PromptTemplates.BuildFactExtractionUserPrompt(sessionText, session.SessionId);
        var resp = await _client.CompleteAsync(
            new Cm3PrivateModelRequest(
                Cm3PromptTemplates.FactExtractionSystemPrompt,
                userPrompt,
                RequireJsonObject: true,
                Temperature: 0.0,
                JsonSchemaName: Cm3JsonSchemas.FactExtractionName,
                JsonSchema: Cm3JsonSchemas.FactExtractionSchema),
            ct).ConfigureAwait(false);

        if (!resp.Success)
            return new Cm3AiDraftExtractionResponse(
                false, Array.Empty<Cm3OperationDraft>(), Array.Empty<Cm3OperationRelation>(),
                resp.FailureReason ?? Cm3DegradeReason.EndpointUnavailable, resp.ErrorCategory,
                resp.PromptTokens, resp.CompletionTokens, resp.ElapsedMs);

        if (!Cm3AiSchemaParser.TryParseFactExtraction(resp.Content, session.SessionId, out var drafts, out var relations, out var errCat))
            return new Cm3AiDraftExtractionResponse(
                false, Array.Empty<Cm3OperationDraft>(), Array.Empty<Cm3OperationRelation>(),
                Cm3DegradeReason.InvalidSchema, errCat,
                resp.PromptTokens, resp.CompletionTokens, resp.ElapsedMs);

        return new Cm3AiDraftExtractionResponse(
            true, drafts, relations, null, null, resp.PromptTokens, resp.CompletionTokens, resp.ElapsedMs);
    }

    public async Task<Cm3AiClosedSetAlignmentResponse> AlignClosedSetAsync(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3ClosedSetRecallItem> closedSetCandidates,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fact);
        if (!_client.IsEnabled || closedSetCandidates is null || closedSetCandidates.Count == 0)
            return new Cm3AiClosedSetAlignmentResponse(false, null, Cm3DegradeReason.EndpointUnavailable, "AiDisabledOrEmptyClosedSet");

        var userPrompt = Cm3PromptTemplates.BuildClosedSetAlignmentUserPrompt(fact, closedSetCandidates);
        var resp = await _client.CompleteAsync(
            new Cm3PrivateModelRequest(
                Cm3PromptTemplates.ClosedSetAlignmentSystemPrompt,
                userPrompt,
                RequireJsonObject: true,
                Temperature: 0.0,
                JsonSchemaName: Cm3JsonSchemas.ClosedSetAlignmentName,
                JsonSchema: Cm3JsonSchemas.ClosedSetAlignmentSchema),
            ct).ConfigureAwait(false);

        if (!resp.Success)
            return new Cm3AiClosedSetAlignmentResponse(
                false, null, resp.FailureReason ?? Cm3DegradeReason.EndpointUnavailable, resp.ErrorCategory, resp.ElapsedMs);

        if (!Cm3AiSchemaParser.TryParseClosedSetAlignment(resp.Content, fact.FactId, closedSetCandidates, out var alignment, out var errCat))
            return new Cm3AiClosedSetAlignmentResponse(
                false, null, Cm3DegradeReason.InvalidSchema, errCat, resp.ElapsedMs);

        return new Cm3AiClosedSetAlignmentResponse(true, alignment, null, null, resp.ElapsedMs);
    }

    public async Task<Cm3AiDifferenceExplanationResponse> ExplainCandidateDifferencesAsync(
        Cm3OperationFact fact,
        Cm3MatchResult matchResult,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(matchResult);

        if (!_client.IsEnabled)
            return new Cm3AiDifferenceExplanationResponse(false, null, Cm3DegradeReason.EndpointUnavailable, "AiDisabled");

        var userPrompt = Cm3PromptTemplates.BuildDifferenceExplanationUserPrompt(fact, matchResult);
        var resp = await _client.CompleteAsync(
            new Cm3PrivateModelRequest(
                Cm3PromptTemplates.DifferenceExplanationSystemPrompt,
                userPrompt,
                RequireJsonObject: true,
                Temperature: 0.1,
                JsonSchemaName: Cm3JsonSchemas.DifferenceExplanationName,
                JsonSchema: Cm3JsonSchemas.DifferenceExplanationSchema),
            ct).ConfigureAwait(false);

        if (!resp.Success)
            return new Cm3AiDifferenceExplanationResponse(
                false, null, resp.FailureReason ?? Cm3DegradeReason.EndpointUnavailable, resp.ErrorCategory, resp.ElapsedMs);

        if (!Cm3AiSchemaParser.TryParseDifferenceExplanation(resp.Content, out var explanation, out var errCat))
            return new Cm3AiDifferenceExplanationResponse(
                false, null, Cm3DegradeReason.InvalidSchema, errCat, resp.ElapsedMs);

        return new Cm3AiDifferenceExplanationResponse(true, explanation, null, null, resp.ElapsedMs);
    }
}
