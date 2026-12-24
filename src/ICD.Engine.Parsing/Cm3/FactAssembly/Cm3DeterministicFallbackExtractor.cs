using System.Text.RegularExpressions;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Parsing.Cm3.SectionRecognition;

namespace ICD.Engine.Parsing.Cm3.FactAssembly;

/// <summary>
/// 确定性通用基础手术事实抽取器（用于 AI 关闭或异常降级兜底，V1.0 §10 / E019）。
/// 严格遵循：不依赖单病例硬编码，所有抽取结果均附带原文 quote 交由 Cm3EvidenceGrounder 校验，绝不出码。
/// </summary>
public static class Cm3DeterministicFallbackExtractor
{
    private static readonly Regex ClauseSplitRegex = new(@"[。；;！!\r\n]+", RegexOptions.CultureInvariant);
    private static readonly Regex TitleItemSplitRegex = new(@"[+＋/\r\n]+", RegexOptions.CultureInvariant);
    private static readonly Regex InlineTitleHeadingRegex = new(
        @"(?:^|[\r\n\s\u3000])(?:手术名称|已行手术|实施手术|手术方式)[ \t\u3000]*[：:][ \t\u3000]*(?<val>[^\r\n]+)",
        RegexOptions.CultureInvariant);
    private static readonly Regex TrailingHeaderFieldRegex = new(
        @"[\s\u3000]{2,}[^\s\u3000：:]{2,10}[ \t\u3000]*[：:].*\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex ActionVerbRegex = new(
        @"(?<action>活组织检查|切除术|切开术|清除术|清创术|修补术|修复术|重建术|复位术|固定术|松解术|引流术|吻合术|缝合术|置换术|移植术|植入术|探查术|剥脱术|清扫术|活检|切除|切开|切断|清除|清创|修补|修复|重建|复位|固定|松解|引流|吻合|缝合|置换|移植|植入|置入|取出|摘除|探查|穿刺|造瘘|扩张)",
        RegexOptions.CultureInvariant);

    private static readonly Regex NegatedOrCancelledRegex = new(
        @"(?:取消|未行|未实施|未予|未能|放弃|拒绝|终止未做)",
        RegexOptions.CultureInvariant);

    private static readonly Regex PlannedRegex = new(
        @"(?:原拟|拟行|计划行|准备行|择期行)",
        RegexOptions.CultureInvariant);

    private static readonly Regex HistoricalRegex = new(
        @"(?:既往曾行|既往行|曾于.*?行|年前行|月前行)",
        RegexOptions.CultureInvariant);

    private static readonly Regex ChangedToRegex = new(
        @"(?:术中改行|改为|中转行|转行)",
        RegexOptions.CultureInvariant);

    private static readonly Regex AbortedRegex = new(
        @"(?:中止|被迫终止|停止手术)",
        RegexOptions.CultureInvariant);

    private static readonly Regex ApproachRegex = new(
        @"(?<approach>腹腔镜下|胸腔镜下|关节镜下|宫腔镜下|内镜下|腹腔镜|胸腔镜|关节镜|宫腔镜|内镜|经皮|开放式|开放性|开腹|腹式|经腹|开胸|开颅|机器人辅助)",
        RegexOptions.CultureInvariant);

    private static readonly Regex ExtentRegex = new(
        @"(?<extent>次广泛|改良根治|根治性|根治|次全|大部|部分|全部|完全|局部|广泛|节段性|楔形)",
        RegexOptions.CultureInvariant);

    private static readonly Regex OrganTargetRegex = new(
        @"(?<target>输卵管[、,，和及]?卵巢|双侧?附件|附件|胆囊|甲状腺|乳腺|乳房|阑尾|子宫|卵巢|输卵管|膀胱|肾脏|肾|肝脏|肝|脾脏|脾|胃窦|胃|结肠|直肠|小肠|肠|肺叶|肺|血肿|粘连|骨折|韧带|肌腱|腱|神经|动脉|静脉|淋巴结|皮肤|皮下组织|筋膜|肌肉)",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<Cm3OperationDraft> ExtractDrafts(
        string fullRecordText,
        Cm3SessionSegment session)
    {
        ArgumentNullException.ThrowIfNull(fullRecordText);
        ArgumentNullException.ThrowIfNull(session);

        var sections = Cm3SectionRecognizer.Recognize(fullRecordText, session);
        var drafts = new List<Cm3OperationDraft>();
        var draftSeq = 0;

        // 1. 解析手术经过（优先正文实施事实）
        foreach (var sec in sections.Where(s => s.Kind == Cm3SectionKind.OperationProcedure))
        {
            var body = fullRecordText.Substring(sec.ContentStart, sec.ContentLength);
            foreach (var clause in ClauseSplitRegex.Split(body))
            {
                var trimmed = clause.Trim();
                if (trimmed.Length < 3) continue;

                // 跳过纯标本送检句，防止把标本送检误当独立活检
                if (trimmed.Contains("标本送检", StringComparison.Ordinal) &&
                    !trimmed.Contains("活检", StringComparison.Ordinal) &&
                    !trimmed.Contains("活组织检查", StringComparison.Ordinal))
                    continue;

                var actionMatches = ActionVerbRegex.Matches(trimmed);
                if (actionMatches.Count == 0) continue;

                // 原则：独立动作先建独立事实（对分句中的并列子句按逗号/另行拆分）
                var subClauses = Regex.Split(trimmed, @"(?:[，,]|另行|另于|同时行|再行|并完成|随后行)")
                    .Select(s => s.Trim())
                    .Where(s => s.Length >= 2)
                    .ToArray();

                foreach (var sub in subClauses)
                {
                    var actMatch = ActionVerbRegex.Match(sub);
                    if (!actMatch.Success) continue;

                    var status = InferExecutionStatus(trimmed, sub);
                    var temporal = InferTemporalScope(trimmed, status);
                    var actionRaw = actMatch.Groups["action"].Value;
                    var target = ExtractTarget(sub);
                    var approach = ExtractApproach(sub);
                    var extent = ExtractExtent(sub);
                    var lat = ExtractLaterality(sub);

                    var evDrafts = new List<Cm3EvidenceDraft>
                    {
                        new("action", sub, sec.SectionName,
                            status == Cm3ExecutionStatus.Performed ? Cm3EvidenceRole.DirectExecution : Cm3EvidenceRole.ContextOnly)
                    };
                    if (target is not null)
                        evDrafts.Add(new("target", target, sec.SectionName, Cm3EvidenceRole.DirectAttribute));
                    if (approach is not null)
                        evDrafts.Add(new("approach", approach, sec.SectionName, Cm3EvidenceRole.DirectAttribute));
                    if (extent is not null)
                        evDrafts.Add(new("extent", extent, sec.SectionName, Cm3EvidenceRole.DirectAttribute));

                    drafts.Add(new Cm3OperationDraft(
                        DraftId: $"{session.SessionId}-fb-{++draftSeq:D3}",
                        SessionId: session.SessionId,
                        Action: new(actionRaw),
                        Target: target is null ? null : new(target),
                        AnatomicalSite: target,
                        Subsite: null,
                        Laterality: lat,
                        AnatomicalLayer: null,
                        Approach: approach,
                        Extent: extent,
                        DeviceOrMaterial: Array.Empty<string>(),
                        ExecutionStatus: status,
                        Independence: Cm3Independence.Independent,
                        TemporalScope: temporal,
                        EvidenceDrafts: evDrafts,
                        ExtractionConfidence: 0.65,
                        ReviewFlags: ["DeterministicFallbackExtraction"]));
                }
            }
        }

        // 2. 若正文未抽出任何操作，回退到手术名称栏目提取候选（标注 TitleOnly 提示待复核）
        if (drafts.Count == 0)
        {
            drafts.AddRange(ExtractTitleOperationDrafts(fullRecordText, session, hasCorroboratingBodyFacts: false));
        }

        return drafts;
    }

    /// <summary>
    /// 从当前场次的结构化「手术名称/已行手术/实施手术/手术方式」栏目提取主手术草稿（支持竖排与横排表头）。
    /// 仅当同场正文存在佐证操作事实时可作为干净 Independent 主手术补抽，否则标记 TitleOnlyNoBoundBodyEvidence 供人工复核。
    /// </summary>
    public static IReadOnlyList<Cm3OperationDraft> ExtractTitleOperationDrafts(
        string fullRecordText,
        Cm3SessionSegment session,
        bool hasCorroboratingBodyFacts)
    {
        ArgumentNullException.ThrowIfNull(fullRecordText);
        ArgumentNullException.ThrowIfNull(session);

        var sections = Cm3SectionRecognizer.Recognize(fullRecordText, session);
        var titleSegments = new List<(string SectionName, string RawContent)>();

        foreach (var sec in sections.Where(s => s.Kind == Cm3SectionKind.OperationTitle))
        {
            var raw = fullRecordText.Substring(sec.ContentStart, sec.ContentLength);
            var firstLine = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            firstLine = TrailingHeaderFieldRegex.Replace(firstLine, string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(firstLine))
                titleSegments.Add((sec.SectionName, firstLine));
        }

        // 若表头为横向排版导致行首匹配未命中，在当前场次切片内再做一次行内字段匹配
        if (titleSegments.Count == 0)
        {
            var slice = fullRecordText.Substring(session.Start, session.Length);
            foreach (Match m in InlineTitleHeadingRegex.Matches(slice))
            {
                var val = TrailingHeaderFieldRegex.Replace(m.Groups["val"].Value, string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    titleSegments.Add(("手术名称", val));
            }
        }

        var drafts = new List<Cm3OperationDraft>();
        var seq = 0;
        var seenItems = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (sectionName, titleBody) in titleSegments)
        {
            var rawPieces = TitleItemSplitRegex.Split(titleBody)
                .Select(p => p.Trim())
                .Where(p => p.Length >= 2)
                .ToArray();

            for (var i = 0; i < rawPieces.Length; i++)
            {
                var item = rawPieces[i];
                if (item.Length < 3 || !seenItems.Add(item)) continue;

                var actMatch = ActionVerbRegex.Match(item);
                string? actionRaw = actMatch.Success ? actMatch.Groups["action"].Value : null;
                var evidenceQuote = item;

                // 纯通用中文“共享动词并列标题”支持（例如 “腹式次广泛全子宫+双输卵管、卵巢切除术”）：
                // 若前项不含独立动词而紧邻后项含动作动词，则继承共享动词，并把原文证据扩展为包含前后项的原文片段通过反查校验
                if (actionRaw is null)
                {
                    for (var j = i + 1; j < rawPieces.Length; j++)
                    {
                        var nextAct = ActionVerbRegex.Match(rawPieces[j]);
                        if (nextAct.Success)
                        {
                            actionRaw = nextAct.Groups["action"].Value;
                            var startIdx = titleBody.IndexOf(item, StringComparison.Ordinal);
                            var endIdx = titleBody.IndexOf(rawPieces[j], Math.Max(0, startIdx), StringComparison.Ordinal);
                            if (startIdx >= 0 && endIdx >= startIdx)
                                evidenceQuote = titleBody.Substring(startIdx, (endIdx + rawPieces[j].Length) - startIdx);
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(actionRaw)) continue;

                var target = ExtractTarget(item);
                // 优先从当前项提取入路；若并列组合中仅首项写了全局入路（如 “腹式...+双输卵管、卵巢切除术”），后项可继承该场次标题入路
                var approach = ExtractApproach(item) ?? (i > 0 ? ExtractApproach(rawPieces[0]) : null);
                var extent = ExtractExtent(item);
                var laterality = ExtractLaterality(item);
                var evDrafts = new List<Cm3EvidenceDraft>
                {
                    new("action", evidenceQuote, sectionName,
                        hasCorroboratingBodyFacts ? Cm3EvidenceRole.DirectExecution : Cm3EvidenceRole.ContextOnly),
                    new("title", item, sectionName, Cm3EvidenceRole.ContextOnly)
                };

                drafts.Add(new Cm3OperationDraft(
                    DraftId: $"{session.SessionId}-title-{++seq:D3}",
                    SessionId: session.SessionId,
                    Action: new(actionRaw),
                    Target: target is null ? null : new(target),
                    AnatomicalSite: target,
                    Subsite: null,
                    Laterality: laterality,
                    AnatomicalLayer: null,
                    Approach: approach,
                    Extent: extent,
                    DeviceOrMaterial: Array.Empty<string>(),
                    ExecutionStatus: Cm3ExecutionStatus.Performed,
                    Independence: hasCorroboratingBodyFacts ? Cm3Independence.Independent : Cm3Independence.Uncertain,
                    TemporalScope: Cm3TemporalScope.CurrentProcedure,
                    EvidenceDrafts: evDrafts,
                    ExtractionConfidence: hasCorroboratingBodyFacts ? 0.85 : 0.50,
                    ReviewFlags: hasCorroboratingBodyFacts
                        ? Array.Empty<string>()
                        : ["DeterministicFallbackExtraction", "TitleOnlyNoBoundBodyEvidence"],
                    SourceTitleText: item));
            }
        }

        return drafts;
    }

    private static Cm3ExecutionStatus InferExecutionStatus(string fullClause, string subClause)
    {
        if (NegatedOrCancelledRegex.IsMatch(subClause)) return Cm3ExecutionStatus.NotPerformed;
        if (HistoricalRegex.IsMatch(subClause)) return Cm3ExecutionStatus.Historical;
        if (PlannedRegex.IsMatch(subClause) && !ChangedToRegex.IsMatch(subClause)) return Cm3ExecutionStatus.Planned;
        if (AbortedRegex.IsMatch(subClause)) return Cm3ExecutionStatus.AbortedAfterPartial;
        if (NegatedOrCancelledRegex.IsMatch(fullClause) && PlannedRegex.IsMatch(subClause)) return Cm3ExecutionStatus.NotPerformed;
        return Cm3ExecutionStatus.Performed;
    }

    private static Cm3TemporalScope InferTemporalScope(string clause, Cm3ExecutionStatus status) => status switch
    {
        Cm3ExecutionStatus.Historical => Cm3TemporalScope.HistoricalProcedure,
        Cm3ExecutionStatus.Planned => Cm3TemporalScope.PreoperativePlan,
        _ => HistoricalRegex.IsMatch(clause) ? Cm3TemporalScope.HistoricalProcedure : Cm3TemporalScope.CurrentProcedure
    };

    private static string? ExtractTarget(string text)
    {
        var m = OrganTargetRegex.Match(text);
        return m.Success ? m.Groups["target"].Value : null;
    }

    private static string? ExtractApproach(string text)
    {
        var m = ApproachRegex.Match(text);
        return m.Success ? m.Groups["approach"].Value.TrimEnd('下') : null;
    }

    private static string? ExtractExtent(string text)
    {
        var m = ExtentRegex.Match(text);
        return m.Success ? m.Groups["extent"].Value : null;
    }

    private static Cm3Laterality ExtractLaterality(string text)
    {
        if (text.Contains("双侧", StringComparison.Ordinal) ||
            text.Contains("两侧", StringComparison.Ordinal) ||
            Regex.IsMatch(text, @"双(?:输卵管|卵巢|附件|肺|肾|乳|甲状腺|侧)"))
            return Cm3Laterality.Bilateral;
        var hasLeft = text.Contains('左');
        var hasRight = text.Contains('右');
        if (hasLeft && hasRight) return Cm3Laterality.Bilateral;
        if (hasLeft) return Cm3Laterality.Left;
        if (hasRight) return Cm3Laterality.Right;
        return Cm3Laterality.Unspecified;
    }
}
