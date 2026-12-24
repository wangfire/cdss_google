using System.Text.RegularExpressions;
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
                        var attachedFacts = AttachRelations(grounded.Facts, aiResp.Relations).ToList();
                        var sessionEvidences = grounded.Evidences.ToList();

                        // 确定性防漏抽锚定：若本地 LLM 漏抽结构化「手术名称」行导致整场无任何已实施 Independent 主手术，
                        // 且该标题未被 AI 判为 Superseded/NotPerformed/Planned，则经反查硬校验后补回该场次主手术。
                        var hasPerformedIndependent = attachedFacts.Any(f =>
                            f.Independence == Cm3Independence.Independent &&
                            f.ExecutionStatus is Cm3ExecutionStatus.Performed
                                or Cm3ExecutionStatus.PartiallyPerformed
                                or Cm3ExecutionStatus.AbortedAfterPartial);

                        if (!hasPerformedIndependent)
                        {
                            var hasBodyPerformedSteps = attachedFacts.Any(f =>
                                f.ExecutionStatus is Cm3ExecutionStatus.Performed
                                    or Cm3ExecutionStatus.PartiallyPerformed
                                    or Cm3ExecutionStatus.AbortedAfterPartial);

                            var titleDrafts = Cm3DeterministicFallbackExtractor.ExtractTitleOperationDrafts(
                                recordText, session, hasCorroboratingBodyFacts: hasBodyPerformedSteps);

                            if (titleDrafts.Count > 0)
                            {
                                var blockedTitleQuotes = attachedFacts
                                    .Where(f => f.ExecutionStatus is Cm3ExecutionStatus.Superseded
                                        or Cm3ExecutionStatus.NotPerformed
                                        or Cm3ExecutionStatus.Planned)
                                    .Select(f => f.SourceTitleText)
                                    .Where(s => !string.IsNullOrWhiteSpace(s))
                                    .ToHashSet(StringComparer.Ordinal);

                                var filteredDrafts = titleDrafts
                                    .Where(d => string.IsNullOrWhiteSpace(d.SourceTitleText) ||
                                                !blockedTitleQuotes.Contains(d.SourceTitleText))
                                    .ToArray();

                                if (filteredDrafts.Length > 0)
                                {
                                    var titleGrounded = _grounder.VerifyInSessions(recordText, [session], filteredDrafts);
                                    if (titleGrounded.Facts.Count > 0)
                                    {
                                        // 避免 EvidenceId 与已有证据撞号
                                        var evIdOffset = sessionEvidences.Count;
                                        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
                                        var remappedEvs = new List<Cm3OperationEvidence>(titleGrounded.Evidences.Count);
                                        foreach (var ev in titleGrounded.Evidences)
                                        {
                                            var newId = $"ev-t{++evIdOffset:D4}";
                                            idMap[ev.EvidenceId] = newId;
                                            remappedEvs.Add(ev with { EvidenceId = newId });
                                        }

                                        var remappedFacts = titleGrounded.Facts.Select(f => f with
                                        {
                                            EvidenceIds = f.EvidenceIds.Select(id => idMap.GetValueOrDefault(id, id)).ToArray()
                                        }).ToArray();

                                        attachedFacts.InsertRange(0, remappedFacts);
                                        sessionEvidences.InsertRange(0, remappedEvs);
                                    }
                                }
                            }
                        }

                        // 确定性同场文书术式冲突检测 + 截断检测 + 区域淋巴结解剖防漏抽兜底（纯通用，绝不针对单一病例硬编码）
                        AnnotateSameSessionProcedureConflicts(sessionSlice, attachedFacts);
                        AnnotateTruncatedRecordWarning(sessionSlice, attachedFacts);
                        TryRecoverOmittedRegionalLymphNodeStep(recordText, session, sessionSlice, attachedFacts, sessionEvidences);

                        allFacts.AddRange(attachedFacts);
                        allEvidences.AddRange(sessionEvidences);
                        allRelations.AddRange(FilterValidRelations(aiResp.Relations, attachedFacts));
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
            var fallbackFacts = fallbackGrounded.Facts.ToList();
            AnnotateSameSessionProcedureConflicts(sessionSlice, fallbackFacts);
            AnnotateTruncatedRecordWarning(sessionSlice, fallbackFacts);
            allFacts.AddRange(fallbackFacts);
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

    /// <summary>
    /// 纯通用文书末尾截断检测：若记录末尾以省略号结尾，或长文正文在半句残字处突然截断（无句末标点），
    /// 自动附加 RecordTruncated 复核标记提醒编码员核实完整文书，避免遗漏后续操作。
    /// </summary>
    private static void AnnotateTruncatedRecordWarning(string sessionSlice, List<Cm3OperationFact> facts)
    {
        if (facts.Count == 0 || string.IsNullOrWhiteSpace(sessionSlice)) return;
        var trimmed = sessionSlice.TrimEnd();
        if (trimmed.Length < 40) return;

        var endsWithEllipsis = trimmed.EndsWith("…", StringComparison.Ordinal) ||
                               trimmed.EndsWith("...", StringComparison.Ordinal) ||
                               trimmed.EndsWith("……", StringComparison.Ordinal);

        var lastChar = trimmed[^1];
        var hasTerminalPunctuation = lastChar is '。' or '！' or '？' or '；' or '.' or '!' or '?' or ';' or ')' or '）' or '”' or '"' or '》';
        var looksMidSentenceCut = trimmed.Length >= 150 && !hasTerminalPunctuation &&
                                  lastChar >= '\u4e00' && lastChar <= '\u9fff';

        if (!endsWithEllipsis && !looksMidSentenceCut) return;

        const string truncFlag = "RecordTruncated:手术记录末尾疑似截断，请核实后续步骤与完整文书后再终审编码";
        var annotatedAny = false;
        for (var i = 0; i < facts.Count; i++)
        {
            if (facts[i].Independence != Cm3Independence.Independent) continue;
            if (!facts[i].ReviewFlags.Contains(truncFlag, StringComparer.Ordinal))
                facts[i] = facts[i] with { ReviewFlags = facts[i].ReviewFlags.Append(truncFlag).ToArray() };
            annotatedAny = true;
        }
        if (!annotatedAny && !facts[0].ReviewFlags.Contains(truncFlag, StringComparer.Ordinal))
            facts[0] = facts[0] with { ReviewFlags = facts[0].ReviewFlags.Append(truncFlag).ToArray() };
    }

    private static readonly Regex RegionalLymphDissectionCueRegex = new(
        @"(?<phrase>(?:解剖|清扫)(?:左侧?|右侧?|双侧?)?(?<region>腋窝|腹股沟|颈部|盆腔|纵隔))",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 纯通用同场文书术式矛盾检测：若同一场次同时出现局部/保乳范围词与改良根治/全切范围词且无中转/改行说明，
    /// 在主手术事实的 ReviewFlags 中附加显式矛盾复核标记，提示编码员以实际切除范围核验（防范模板复制错误）。
    /// </summary>
    private static void AnnotateSameSessionProcedureConflicts(string sessionSlice, List<Cm3OperationFact> facts)
    {
        if (facts.Count == 0 || string.IsNullOrWhiteSpace(sessionSlice)) return;

        var hasConservingOrPartial =
            sessionSlice.Contains("保乳", StringComparison.Ordinal) ||
            sessionSlice.Contains("局部切除", StringComparison.Ordinal) ||
            sessionSlice.Contains("部分乳腺", StringComparison.Ordinal);

        var hasModifiedRadicalOrTotal =
            sessionSlice.Contains("改良根治", StringComparison.Ordinal) ||
            sessionSlice.Contains("根治性全切", StringComparison.Ordinal);

        var hasConversionCue =
            sessionSlice.Contains("改行", StringComparison.Ordinal) ||
            sessionSlice.Contains("改为", StringComparison.Ordinal) ||
            sessionSlice.Contains("中转", StringComparison.Ordinal);

        if (!hasConservingOrPartial || !hasModifiedRadicalOrTotal || hasConversionCue)
            return;

        const string conflictFlag = "RecordProcedureConflict:同场文书同时出现保乳/局部切除与改良根治表述，请以实际切除范围核验（疑似模板复制冲突）";
        for (var i = 0; i < facts.Count; i++)
        {
            var f = facts[i];
            if (f.Independence != Cm3Independence.Independent) continue;
            if (f.ExecutionStatus is not (Cm3ExecutionStatus.Performed or Cm3ExecutionStatus.PartiallyPerformed or Cm3ExecutionStatus.AbortedAfterPartial))
                continue;
            if (f.ReviewFlags.Contains(conflictFlag, StringComparer.Ordinal)) continue;
            facts[i] = f with { ReviewFlags = f.ReviewFlags.Append(conflictFlag).ToArray() };
        }
    }

    /// <summary>
    /// 纯通用区域淋巴结解剖/清扫防漏抽补全：当正文明确记载区域解剖（如“解剖腋窝”）且伴随“淋巴结”所见，
    /// 而 AI 漏抽了该区域淋巴结操作时，经 Cm3EvidenceGrounder 严格逐字反查后补出一条待核实 AuxiliaryStep 事实。
    /// </summary>
    private void TryRecoverOmittedRegionalLymphNodeStep(
        string fullRecordText,
        Cm3SessionSegment session,
        string sessionSlice,
        List<Cm3OperationFact> attachedFacts,
        List<Cm3OperationEvidence> sessionEvidences)
    {
        if (string.IsNullOrWhiteSpace(sessionSlice) || !sessionSlice.Contains("淋巴结", StringComparison.Ordinal))
            return;

        var match = RegionalLymphDissectionCueRegex.Match(sessionSlice);
        if (!match.Success) return;

        var region = match.Groups["region"].Value;
        var phrase = match.Groups["phrase"].Value;

        var alreadyExtracted = attachedFacts.Any(f =>
            (f.Target?.Raw?.Contains("淋巴", StringComparison.Ordinal) ?? false) ||
            (f.AnatomicalSite?.Contains("淋巴", StringComparison.Ordinal) ?? false) ||
            (f.AnatomicalSite?.Contains(region, StringComparison.Ordinal) ?? false) ||
            (f.Target?.Raw?.Contains(region, StringComparison.Ordinal) ?? false));
        if (alreadyExtracted) return;

        var hasRadicalCue = sessionSlice.Contains("清扫", StringComparison.Ordinal) &&
                            sessionSlice.Contains(region, StringComparison.Ordinal);

        var draft = new Cm3OperationDraft(
            DraftId: $"{session.SessionId}-lymph-001",
            SessionId: session.SessionId,
            Action: new(hasRadicalCue ? "清扫" : "解剖", "Excision"),
            Target: new("淋巴结", "Lymph node"),
            AnatomicalSite: region,
            Subsite: null,
            Laterality: phrase.Contains('左')
                ? Cm3Laterality.Left
                : phrase.Contains('右')
                    ? Cm3Laterality.Right
                    : Cm3Laterality.Unspecified,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Uncertain,
            Independence: Cm3Independence.AuxiliaryStep,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts:
            [
                new("action", phrase, "手术经过", Cm3EvidenceRole.DirectExecution),
                new("target", "淋巴结", "手术经过", Cm3EvidenceRole.DirectAttribute)
            ],
            ExtractionConfidence: 0.78,
            ReviewFlags: ["ScopeUncertain:正文记载区域解剖及淋巴结所见但未明示切除或清扫范围，请核实系单纯淋巴结切除或系统性根治清扫"]);

        var grounded = _grounder.VerifyInSessions(fullRecordText, [session], [draft]);
        if (grounded.Facts.Count == 0) return;

        var evOffset = sessionEvidences.Count;
        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ev in grounded.Evidences)
        {
            var newId = $"ev-l{++evOffset:D4}";
            idMap[ev.EvidenceId] = newId;
            sessionEvidences.Add(ev with { EvidenceId = newId });
        }

        foreach (var f in grounded.Facts)
        {
            attachedFacts.Add(f with
            {
                EvidenceIds = f.EvidenceIds.Select(id => idMap.GetValueOrDefault(id, id)).ToArray()
            });
        }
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
