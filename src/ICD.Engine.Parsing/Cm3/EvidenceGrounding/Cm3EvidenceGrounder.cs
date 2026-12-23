using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Parsing.Cm3.SectionRecognition;

namespace ICD.Engine.Parsing.Cm3.EvidenceGrounding;

using Cm3OperationEvidence = ICD.Engine.Domain.Cm3.Models.Cm3OperationEvidence;

/// <summary>
/// 确定性反幻觉原文证据反查硬校验器（V1.0 §4.6 / E010 / E011 / E012）：
/// - 严格在所属场次原文内反查（禁止跨场借用证据）；
/// - 同一 quote 多次出现时结合 AnchorBefore/AnchorAfter 消歧；无法唯一消歧时标 SpanAmbiguous 并保留候选区间，绝不任选第一个；
/// - 操作主干（action）quote 反查失败 → 拒绝整个事实候选（RejectedUnverifiedQuote）；
/// - 限定属性 quote 反查失败 → 保留事实主干，但强制将该属性置空并标 EvidenceUnverified，严禁参与确定性路径过滤。
/// </summary>
public sealed class Cm3EvidenceGrounder : ICm3EvidenceGrounder
{
    private const int ImmediateAnchorWindowChars = 8;
    private const int LocalAnchorWindowChars = 24;

    public Cm3GroundingResult Verify(string originalText, IReadOnlyList<Cm3OperationDraft> drafts) =>
        VerifyInSessions(originalText, [new Cm3SessionSegment("session-01", 1, 0, originalText?.Length ?? 0, false)], drafts);

    public Cm3GroundingResult VerifyInSessions(
        string originalText,
        IReadOnlyList<Cm3SessionSegment> sessions,
        IReadOnlyList<Cm3OperationDraft> drafts)
    {
        originalText ??= string.Empty;
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(drafts);

        var sessionMap = sessions.ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        var coordMaps = sessions.ToDictionary(
            s => s.SessionId,
            s => new Cm3TextCoordinateMap(originalText.Substring(s.Start, s.Length), s.Start),
            StringComparer.Ordinal);
        var sectionsBySession = sessions.ToDictionary(
            s => s.SessionId,
            s => Cm3SectionRecognizer.Recognize(originalText, s),
            StringComparer.Ordinal);

        var acceptedFacts = new List<Cm3OperationFact>();
        var allEvidences = new List<Cm3OperationEvidence>();
        var rejectedFactCount = 0;
        var unverifiedAttrCount = 0;
        var totalDraftEvidenceCount = 0;
        var groundedEvidenceCount = 0;

        var evSeq = 0;
        var factSeq = 0;

        foreach (var draft in drafts)
        {
            if (!sessionMap.TryGetValue(draft.SessionId, out var session))
            {
                // 跨场或无效场次标识直接拒收
                rejectedFactCount++;
                continue;
            }

            var coordMap = coordMaps[session.SessionId];
            var sections = sectionsBySession[session.SessionId];
            var factId = string.IsNullOrWhiteSpace(draft.DraftId) ? $"op-{++factSeq:D4}" : draft.DraftId;

            var draftEvidences = new List<Cm3OperationEvidence>();
            var fieldVerification = new Dictionary<string, Cm3EvidenceVerification>(StringComparer.OrdinalIgnoreCase);

            foreach (var evDraft in draft.EvidenceDrafts)
            {
                totalDraftEvidenceCount++;
                var evId = $"ev-{++evSeq:D4}";
                var spans = coordMap.FindAllSpans(evDraft.Quote);

                Cm3EvidenceVerification status;
                int? start = null;
                int? length = null;
                IReadOnlyList<Cm3TextSpan>? candidateSpans = null;
                var resolvedSection = evDraft.SourceSection;

                if (spans.Count == 1)
                {
                    status = Cm3EvidenceVerification.Verified;
                    start = spans[0].Start;
                    length = spans[0].Length;
                    groundedEvidenceCount++;
                    resolvedSection = Cm3SectionRecognizer.ResolveSectionName(sections, start.Value, evDraft.SourceSection);
                }
                else if (spans.Count > 1)
                {
                    var disambiguated = TryDisambiguateByAnchors(
                        originalText, session, spans, evDraft.AnchorBefore, evDraft.AnchorAfter);
                    if (disambiguated is not null)
                    {
                        status = Cm3EvidenceVerification.Verified;
                        start = disambiguated.Start;
                        length = disambiguated.Length;
                        groundedEvidenceCount++;
                        resolvedSection = Cm3SectionRecognizer.ResolveSectionName(sections, start.Value, evDraft.SourceSection);
                    }
                    else
                    {
                        // V1.0 E012：多次出现且无法通过锚点消歧 -> SpanAmbiguous，保留全部候选跨度，绝不任选第一个
                        status = Cm3EvidenceVerification.SpanAmbiguous;
                        candidateSpans = spans;
                        groundedEvidenceCount++;
                    }
                }
                else
                {
                    status = IsPrimaryField(evDraft.Field)
                        ? Cm3EvidenceVerification.RejectedUnverifiedQuote
                        : Cm3EvidenceVerification.EvidenceUnverified;
                }

                var evidence = new Cm3OperationEvidence(
                    EvidenceId: evId,
                    FactId: factId,
                    SessionId: session.SessionId,
                    Field: evDraft.Field,
                    Quote: evDraft.Quote,
                    Start: start,
                    Length: length,
                    CoordinateUnit: "Utf16CodeUnit",
                    SourceSection: resolvedSection,
                    VerificationStatus: status,
                    EvidenceRole: evDraft.EvidenceRole,
                    AnchorBefore: evDraft.AnchorBefore,
                    AnchorAfter: evDraft.AnchorAfter,
                    CandidateSpans: candidateSpans);

                draftEvidences.Add(evidence);

                // 同字段有多条证据时，取最高可信状态（Verified > SpanAmbiguous > Unverified > Rejected）
                if (!fieldVerification.TryGetValue(evDraft.Field, out var prev) || IsBetter(status, prev))
                    fieldVerification[evDraft.Field] = status;
            }

            // 规则 1：操作主干（action）必须至少有一条通过反查（Verified 或 SpanAmbiguous）；否则整条事实拒收
            var actionVerified = fieldVerification.TryGetValue("action", out var actStatus) &&
                                 actStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous;
            if (!actionVerified)
            {
                rejectedFactCount++;
                // 记录拒收证据用于审计，但不产出事实对象
                allEvidences.AddRange(draftEvidences.Select(e =>
                    IsPrimaryField(e.Field)
                        ? e with { VerificationStatus = Cm3EvidenceVerification.RejectedUnverifiedQuote }
                        : e));
                continue;
            }

            // 规则 2：限定属性反查失败 -> 置空/重置，严禁未核验属性进入索引推理路径（V1.0 E011）
            var reviewFlags = new List<string>(draft.ReviewFlags);
            if (session.BoundaryUncertain)
                reviewFlags.Add("BoundaryUncertain");

            if (draftEvidences.Any(e => e.VerificationStatus == Cm3EvidenceVerification.SpanAmbiguous))
                reviewFlags.Add("SpanAmbiguous");

            bool IsAttrAllowed(string field, bool hasValue)
            {
                if (!hasValue) return true;
                if (!fieldVerification.TryGetValue(field, out var st))
                {
                    // 若模型未给该属性提供独立证据，检查操作主干 Verified quote 是否直接包含该属性字面值
                    return true;
                }
                if (st is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
                    return true;

                unverifiedAttrCount++;
                reviewFlags.Add($"EvidenceUnverified:{field}");
                return false;
            }

            bool HasExplicitAttributeEvidenceOrInActionQuote(string field, string? rawValue)
            {
                if (string.IsNullOrWhiteSpace(rawValue)) return false;
                if (fieldVerification.TryGetValue(field, out var st))
                {
                    if (st is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous) return true;
                    unverifiedAttrCount++;
                    reviewFlags.Add($"EvidenceUnverified:{field}");
                    return false;
                }

                // 未提供独立字段 quote 时，仅当已验证的 action/title quote 直接包含该字面才允许透传，否则置空防幻觉
                var v = rawValue.Trim();
                var groundedInAction = draftEvidences.Any(e =>
                    e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous &&
                    e.Quote.Contains(v, StringComparison.OrdinalIgnoreCase));
                if (groundedInAction) return true;

                unverifiedAttrCount++;
                reviewFlags.Add($"EvidenceUnverified:{field}");
                return false;
            }

            var target = draft.Target is not null && HasExplicitAttributeEvidenceOrInActionQuote("target", draft.Target.Raw)
                ? draft.Target : null;
            var site = HasExplicitAttributeEvidenceOrInActionQuote("anatomicalSite", draft.AnatomicalSite)
                ? draft.AnatomicalSite : null;
            var subsite = HasExplicitAttributeEvidenceOrInActionQuote("subsite", draft.Subsite)
                ? draft.Subsite : null;
            var layer = HasExplicitAttributeEvidenceOrInActionQuote("anatomicalLayer", draft.AnatomicalLayer)
                ? draft.AnatomicalLayer : null;
            var approach = HasExplicitAttributeEvidenceOrInActionQuote("approach", draft.Approach)
                ? draft.Approach : null;
            var extent = HasExplicitAttributeEvidenceOrInActionQuote("extent", draft.Extent)
                ? draft.Extent : null;

            var laterality = draft.Laterality;
            if (laterality is Cm3Laterality.Left or Cm3Laterality.Right or Cm3Laterality.Bilateral or Cm3Laterality.Midline)
            {
                if (!IsAttrAllowed("laterality", true))
                {
                    laterality = Cm3Laterality.Unspecified;
                }
                else if (!fieldVerification.ContainsKey("laterality") &&
                         !LateralityAppearsInVerifiedQuotes(laterality, draftEvidences))
                {
                    unverifiedAttrCount++;
                    reviewFlags.Add("EvidenceUnverified:laterality");
                    laterality = Cm3Laterality.Unspecified;
                }
            }

            var devices = draft.DeviceOrMaterial
                .Where(d => HasExplicitAttributeEvidenceOrInActionQuote("deviceOrMaterial", d))
                .ToArray();

            var sourceTitle = !string.IsNullOrWhiteSpace(draft.SourceTitleText) &&
                              HasExplicitAttributeEvidenceOrInActionQuote("title", draft.SourceTitleText)
                ? draft.SourceTitleText : null;

            allEvidences.AddRange(draftEvidences);

            acceptedFacts.Add(new Cm3OperationFact(
                FactId: factId,
                SessionId: session.SessionId,
                Action: draft.Action,
                Target: target,
                AnatomicalSite: site,
                Subsite: subsite,
                Laterality: laterality,
                AnatomicalLayer: layer,
                Approach: approach,
                Extent: extent,
                DeviceOrMaterial: devices,
                ExecutionStatus: draft.ExecutionStatus,
                Independence: draft.Independence,
                TemporalScope: draft.TemporalScope,
                EvidenceIds: draftEvidences.Select(e => e.EvidenceId).ToArray(),
                Relations: Array.Empty<Cm3OperationRelation>(),
                ExtractionConfidence: Math.Clamp(draft.ExtractionConfidence, 0.0, 1.0),
                ReviewFlags: reviewFlags.Distinct(StringComparer.Ordinal).ToArray(),
                SourceTitleText: sourceTitle));
        }

        var groundingRate = totalDraftEvidenceCount == 0
            ? 0.0
            : Math.Round((double)groundedEvidenceCount / totalDraftEvidenceCount, 4);

        return new Cm3GroundingResult(
            Facts: acceptedFacts,
            Evidences: allEvidences,
            RejectedUnverifiedQuoteCount: rejectedFactCount,
            UnverifiedAttributeCount: unverifiedAttrCount,
            EvidenceGroundingRate: groundingRate);
    }

    private static Cm3TextSpan? TryDisambiguateByAnchors(
        string originalText,
        Cm3SessionSegment session,
        IReadOnlyList<Cm3TextSpan> spans,
        string? anchorBefore,
        string? anchorAfter)
    {
        if (string.IsNullOrWhiteSpace(anchorBefore) && string.IsNullOrWhiteSpace(anchorAfter))
            return null;

        // 1. 优先尝试紧邻匹配（锚点紧贴在 quote 前/后 8 字符内），避免相邻短分句跨句误命中
        var immediate = FilterByAnchorWindow(originalText, session, spans, anchorBefore, anchorAfter, ImmediateAnchorWindowChars);
        if (immediate.Count == 1) return immediate[0];
        if (immediate.Count > 1) return null; // 存在多处完全同紧邻上下文 -> 真实歧义，返回 SpanAmbiguous

        // 2. 紧邻无命中时回退至局部窗口（24 字符）
        var local = FilterByAnchorWindow(originalText, session, spans, anchorBefore, anchorAfter, LocalAnchorWindowChars);
        return local.Count == 1 ? local[0] : null;
    }

    private static List<Cm3TextSpan> FilterByAnchorWindow(
        string originalText,
        Cm3SessionSegment session,
        IReadOnlyList<Cm3TextSpan> spans,
        string? anchorBefore,
        string? anchorAfter,
        int windowChars)
    {
        var sessionEnd = session.Start + session.Length;
        var matched = new List<Cm3TextSpan>();
        var beforeTrimmed = anchorBefore?.Trim();
        var afterTrimmed = anchorAfter?.Trim();

        foreach (var span in spans)
        {
            var beforeOk = true;
            if (!string.IsNullOrEmpty(beforeTrimmed))
            {
                var winLen = Math.Max(windowChars, beforeTrimmed.Length + 4);
                var winStart = Math.Max(session.Start, span.Start - winLen);
                var beforeText = originalText.Substring(winStart, span.Start - winStart);
                beforeOk = beforeText.Contains(beforeTrimmed, StringComparison.Ordinal);
            }

            var afterOk = true;
            if (!string.IsNullOrEmpty(afterTrimmed))
            {
                var spanEnd = span.Start + span.Length;
                var winLen = Math.Max(windowChars, afterTrimmed.Length + 4);
                var winEnd = Math.Min(sessionEnd, spanEnd + winLen);
                var afterText = originalText.Substring(spanEnd, winEnd - spanEnd);
                afterOk = afterText.Contains(afterTrimmed, StringComparison.Ordinal);
            }

            if (beforeOk && afterOk)
                matched.Add(span);
        }

        return matched;
    }

    private static bool LateralityAppearsInVerifiedQuotes(Cm3Laterality lat, List<Cm3OperationEvidence> evidences)
    {
        string[] cues = lat switch
        {
            Cm3Laterality.Left => ["左", "left"],
            Cm3Laterality.Right => ["右", "right"],
            Cm3Laterality.Bilateral => ["双", "两侧", "bilateral"],
            Cm3Laterality.Midline => ["中线", "正中", "midline"],
            _ => Array.Empty<string>()
        };
        return evidences.Any(e =>
            e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous &&
            cues.Any(c => e.Quote.Contains(c, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsPrimaryField(string field) =>
        string.Equals(field, "action", StringComparison.OrdinalIgnoreCase);

    private static bool IsBetter(Cm3EvidenceVerification candidate, Cm3EvidenceVerification current) =>
        Rank(candidate) > Rank(current);

    private static int Rank(Cm3EvidenceVerification status) => status switch
    {
        Cm3EvidenceVerification.Verified => 4,
        Cm3EvidenceVerification.SpanAmbiguous => 3,
        Cm3EvidenceVerification.EvidenceUnverified => 2,
        Cm3EvidenceVerification.RejectedUnverifiedQuote => 1,
        _ => 0
    };
}
