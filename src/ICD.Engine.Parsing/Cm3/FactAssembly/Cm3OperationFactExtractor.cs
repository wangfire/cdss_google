using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Parsing.Cm3.EvidenceGrounding;
using ICD.Engine.Parsing.Cm3.SessionSegmentation;

namespace ICD.Engine.Parsing.Cm3.FactAssembly;

using Cm3OperationEvidence = ICD.Engine.Domain.Cm3.Models.Cm3OperationEvidence;

/// <summary>
/// 手术事实抽取引擎总入口（V1.0 §4 / §8.2）：
/// 1. 场次切分（禁止跨场借用上下文）；
/// 2. 启用受控私有 AI 时逐场抽取独立动作草稿，并经 Cm3EvidenceGrounder 反查硬校验；
/// 3. AI 失败（超时/不可达/熔断/Schema非法）或原文反查率低于阈值时自动优雅降级为确定性基础抽取，
///    并显式置位 AiDegraded=true 与 DegradeReason；
/// 4. 绝不在此层产生任何 CM3 编码或路径结论。
/// </summary>
public sealed class Cm3OperationFactExtractor : ICm3OperationFactExtractor
{
    private readonly ICm3SemanticAssistService _aiAssist;
    private readonly Cm3EvidenceGrounder _grounder;
    private readonly Cm3Options _options;

    public Cm3OperationFactExtractor(
        ICm3SemanticAssistService? aiAssist = null,
        Cm3EvidenceGrounder? grounder = null,
        Cm3Options? options = null)
    {
        _aiAssist = aiAssist ?? new NullCm3SemanticAssistService();
        _grounder = grounder ?? new Cm3EvidenceGrounder();
        _options = options ?? new Cm3Options();
    }

    public async Task<Cm3FactExtractionResult> ExtractAsync(Cm3ExtractionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var recordText = request.RecordText ?? string.Empty;
        var sessions = Cm3SessionSegmenter.Segment(recordText);
        if (sessions.Count == 0)
        {
            return new Cm3FactExtractionResult(
                Sessions: Array.Empty<Cm3SessionSegment>(),
                Facts: Array.Empty<Cm3OperationFact>(),
                Evidences: Array.Empty<Cm3OperationEvidence>(),
                Relations: Array.Empty<Cm3OperationRelation>(),
                EvidenceGroundingRate: 0.0,
                RejectedUnverifiedQuoteCount: 0,
                AiDegraded: false,
                DegradeReason: null);
        }

        var allFacts = new List<Cm3OperationFact>();
        var allEvidences = new List<Cm3OperationEvidence>();
        var allRelations = new List<Cm3OperationRelation>();
        var totalRejected = 0;
        var groundingRates = new List<double>();
        var aiDegraded = false;
        Cm3DegradeReason? degradeReason = null;

        var useAi = request.AllowAiAssist && _aiAssist.IsEnabled;

        foreach (var session in sessions)
        {
            ct.ThrowIfCancellationRequested();
            var sessionSlice = recordText.Substring(session.Start, session.Length);

            if (useAi)
            {
                var aiResp = await _aiAssist.ExtractOperationDraftsAsync(sessionSlice, session, ct).ConfigureAwait(false);
                if (aiResp.Success)
                {
                    var grounded = _grounder.VerifyInSessions(recordText, [session], aiResp.Drafts);
                    var hasSufficientGrounding =
                        (aiResp.Drafts.Count == 0 && grounded.RejectedUnverifiedQuoteCount == 0) ||
                        (grounded.Facts.Count > 0 && grounded.EvidenceGroundingRate >= _options.Evidence.MinGroundingRate);

                    if (hasSufficientGrounding)
                    {
                        var attachedFacts = AttachRelations(grounded.Facts, aiResp.Relations);
                        allFacts.AddRange(attachedFacts);
                        allEvidences.AddRange(grounded.Evidences);
                        allRelations.AddRange(FilterValidRelations(aiResp.Relations, grounded.Facts));
                        totalRejected += grounded.RejectedUnverifiedQuoteCount;
                        groundingRates.Add(grounded.EvidenceGroundingRate);
                        continue;
                    }

                    // 证据反查率过低 -> 标记 LowGroundingRate 并优雅降级为确定性抽取
                    aiDegraded = true;
                    degradeReason ??= Cm3DegradeReason.LowGroundingRate;
                    totalRejected += grounded.RejectedUnverifiedQuoteCount;
                }
                else
                {
                    aiDegraded = true;
                    degradeReason ??= aiResp.FailureReason ?? Cm3DegradeReason.EndpointUnavailable;
                }
            }

            // 确定性基础抽取（AI 未启用或降级兜底）
            var fallbackDrafts = Cm3DeterministicFallbackExtractor.ExtractDrafts(recordText, session);
            var fallbackGrounded = _grounder.VerifyInSessions(recordText, [session], fallbackDrafts);
            allFacts.AddRange(fallbackGrounded.Facts);
            allEvidences.AddRange(fallbackGrounded.Evidences);
            totalRejected += fallbackGrounded.RejectedUnverifiedQuoteCount;
            if (fallbackDrafts.Count > 0)
                groundingRates.Add(fallbackGrounded.EvidenceGroundingRate);
        }

        var avgGroundingRate = groundingRates.Count == 0
            ? 1.0
            : Math.Round(groundingRates.Average(), 4);

        return new Cm3FactExtractionResult(
            Sessions: sessions,
            Facts: allFacts,
            Evidences: allEvidences,
            Relations: allRelations,
            EvidenceGroundingRate: avgGroundingRate,
            RejectedUnverifiedQuoteCount: totalRejected,
            AiDegraded: aiDegraded,
            DegradeReason: degradeReason);
    }

    private static IReadOnlyList<Cm3OperationFact> AttachRelations(
        IReadOnlyList<Cm3OperationFact> facts,
        IReadOnlyList<Cm3OperationRelation> relations)
    {
        if (relations.Count == 0 || facts.Count == 0) return facts;
        var validIds = facts.Select(f => f.FactId).ToHashSet(StringComparer.Ordinal);
        var relByFrom = relations
            .Where(r => validIds.Contains(r.FromFactId) && validIds.Contains(r.ToFactId))
            .GroupBy(r => r.FromFactId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Cm3OperationRelation>)g.ToArray(), StringComparer.Ordinal);

        return facts.Select(f =>
            relByFrom.TryGetValue(f.FactId, out var rels)
                ? f with { Relations = rels }
                : f).ToArray();
    }

    private static IReadOnlyList<Cm3OperationRelation> FilterValidRelations(
        IReadOnlyList<Cm3OperationRelation> relations,
        IReadOnlyList<Cm3OperationFact> facts)
    {
        var validIds = facts.Select(f => f.FactId).ToHashSet(StringComparer.Ordinal);
        return relations
            .Where(r => validIds.Contains(r.FromFactId) && validIds.Contains(r.ToFactId))
            .ToArray();
    }
}
