using FluentAssertions;
using ICD.Engine.AI.Cm3;
using ICD.Engine.AI.Cm3.Schemas;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Matching;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using ICD.Engine.Infrastructure.Cm3.Terminology;
using ICD.Engine.Matching.Cm3;
using ICD.Engine.Parsing.Cm3.EvidenceGrounding;
using ICD.Engine.Parsing.Cm3.FactAssembly;
using ICD.Engine.Parsing.Cm3.SectionRecognition;
using ICD.Engine.Parsing.Cm3.SessionSegmentation;

namespace ICD.Engine.UnitTests;

public sealed class Cm3V2FactExtractionAndDualEngineTests
{
    private static readonly Lazy<FileCm3KnowledgeSnapshotProvider> RealProvider = new(() =>
        new FileCm3KnowledgeSnapshotProvider(ResolveWorkbookPath()));

    private static string ResolveWorkbookPath()
    {
        foreach (var root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(root);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "knowledge", "CM3手术索引表.xlsx");
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("未找到 knowledge/CM3手术索引表.xlsx");
    }

    [Fact]
    public void E011_UnverifiedAttributeQuote_IsStrippedAndCannotFilterPath_UnverifiedActionIsRejected()
    {
        const string record = "手术名称：胆囊切除术\n手术经过：术中顺利完成胆囊切除。";
        var grounder = new Cm3EvidenceGrounder();

        // 草稿 1：主干 action 在原文中存在，但模型幻觉编造了"腹腔镜"与"左侧" -> 必须剥离，保留主干
        var draftWithBadAttr = new Cm3OperationDraft(
            DraftId: "op-1",
            SessionId: "session-01",
            Action: new("切除", "Excision"),
            Target: new("胆囊", "Gallbladder"),
            AnatomicalSite: "胆囊",
            Subsite: null,
            Laterality: Cm3Laterality.Left,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts:
            [
                new("action", "完成胆囊切除", "手术经过", Cm3EvidenceRole.DirectExecution),
                new("target", "胆囊", "手术经过", Cm3EvidenceRole.DirectAttribute),
                new("approach", "腹腔镜下进入", "手术经过", Cm3EvidenceRole.DirectAttribute),
                new("laterality", "左侧胆囊", "手术经过", Cm3EvidenceRole.DirectAttribute)
            ],
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        // 草稿 2：主干 action 本身不在原文 -> 整条事实必须拒收
        var draftWithHallucinatedAction = new Cm3OperationDraft(
            DraftId: "op-2",
            SessionId: "session-01",
            Action: new("脾切除"),
            Target: new("脾"),
            AnatomicalSite: "脾",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts: [new("action", "另行脾切除术", "手术经过", Cm3EvidenceRole.DirectExecution)],
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        var grounded = grounder.Verify(record, [draftWithBadAttr, draftWithHallucinatedAction]);
        grounded.RejectedUnverifiedQuoteCount.Should().Be(1);
        grounded.Facts.Should().ContainSingle(f => f.FactId == "op-1");

        var kept = grounded.Facts[0];
        kept.Approach.Should().BeNull();
        kept.Laterality.Should().Be(Cm3Laterality.Unspecified);
        kept.ReviewFlags.Should().Contain("EvidenceUnverified:approach");
        kept.ReviewFlags.Should().Contain("EvidenceUnverified:laterality");
        kept.Target!.Raw.Should().Be("胆囊");
    }

    [Fact]
    public void E012_RepeatedQuote_DisambiguatesWithAnchorOrMarksSpanAmbiguousWithoutGuessing()
    {
        const string record = "手术经过：先于左臂清创，后于右臂清创。";
        var grounder = new Cm3EvidenceGrounder();

        // 1. 不提供锚点 -> 同一 quote 出现 2 次，必须标 SpanAmbiguous 并保留 2 个候选跨度，绝不任选第一个
        var ambiguousDraft = MakeSingleQuoteDraft("op-amb", "session-01", "清创", "清创", anchorBefore: null);
        var ambRes = grounder.Verify(record, [ambiguousDraft]);
        ambRes.Facts.Should().ContainSingle();
        var ambEv = ambRes.Evidences.Single();
        ambEv.VerificationStatus.Should().Be(Cm3EvidenceVerification.SpanAmbiguous);
        ambEv.Start.Should().BeNull();
        ambEv.CandidateSpans.Should().HaveCount(2);

        // 2. 提供锚点 "右臂" -> 精准定位到第二次出现的 UTF-16 坐标
        var disambDraft = MakeSingleQuoteDraft("op-ok", "session-01", "清创", "清创", anchorBefore: "右臂");
        var okRes = grounder.Verify(record, [disambDraft]);
        var okEv = okRes.Evidences.Single();
        okEv.VerificationStatus.Should().Be(Cm3EvidenceVerification.Verified);
        okEv.Start.Should().Be(record.LastIndexOf("清创", StringComparison.Ordinal));
        record.Substring(okEv.Start!.Value, okEv.Length!.Value).Should().Be("清创");
    }

    [Fact]
    public void E007_And_E010_MultiSessionSegmentation_KeepsCrossSessionIsolatedAndPreservesSameCode()
    {
        const string multiRecord =
            "手术记录\n手术时间：2026-06-03 09:00\n手术名称：清创术\n手术经过：腹腔镜下探查，右侧创面清创完成。\n\n" +
            "手术记录\n手术时间：2026-06-08 14:00\n手术名称：清创术\n手术经过：再次行创面清创完成。";

        var sessions = Cm3SessionSegmenter.Segment(multiRecord);
        sessions.Should().HaveCount(2);
        sessions[0].BoundaryUncertain.Should().BeFalse();
        sessions[1].BoundaryUncertain.Should().BeFalse();

        // E010: 在 session-02 里尝试借用 session-01 的"腹腔镜"与"右侧" -> 反查必须失败并置空！
        var crossSessionDraft = new Cm3OperationDraft(
            DraftId: "op-s2",
            SessionId: "session-02",
            Action: new("清创"),
            Target: null,
            AnatomicalSite: null,
            Subsite: null,
            Laterality: Cm3Laterality.Right,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts:
            [
                new("action", "再次行创面清创完成", "手术经过", Cm3EvidenceRole.DirectExecution),
                new("approach", "腹腔镜下", "手术经过", Cm3EvidenceRole.DirectAttribute),
                new("laterality", "右侧", "手术经过", Cm3EvidenceRole.DirectAttribute)
            ],
            ExtractionConfidence: 0.88,
            ReviewFlags: Array.Empty<string>());

        var grounder = new Cm3EvidenceGrounder();
        var res = grounder.VerifyInSessions(multiRecord, sessions, [crossSessionDraft]);
        res.Facts.Should().ContainSingle();
        res.Facts[0].Approach.Should().BeNull();
        res.Facts[0].Laterality.Should().Be(Cm3Laterality.Unspecified);
        res.Facts[0].ReviewFlags.Should().Contain("EvidenceUnverified:approach");
        res.Facts[0].ReviewFlags.Should().Contain("EvidenceUnverified:laterality");
    }

    [Fact]
    public async Task E001_E002_E003_E008_DualEngine_FirstEndToEndCase_WithMockAi()
    {
        const string text =
            "手术名称：腹腔镜下胆囊全部切除术\n" +
            "手术经过：术中改行腹腔镜下胆囊部分切除术并完成。另在腹腔镜下行肝活组织检查。原拟行的其他操作取消。";

        const string mockJson =
            """
            {
              "operations": [
                {
                  "draftId": "op-0001",
                  "actionRaw": "切除术",
                  "actionNormalized": "Cholecystectomy",
                  "targetRaw": "胆囊",
                  "targetNormalized": "Gallbladder",
                  "anatomicalSite": "胆囊",
                  "laterality": "NotApplicable",
                  "approach": "腹腔镜",
                  "extent": "全部",
                  "executionStatus": "Superseded",
                  "independence": "Independent",
                  "temporalScope": "CurrentProcedure",
                  "extractionConfidence": 0.92,
                  "sourceTitleText": "胆囊全部切除术",
                  "evidences": [
                    { "field": "action", "quote": "胆囊全部切除术", "sourceSection": "手术名称", "evidenceRole": "PlannedOnly" }
                  ]
                },
                {
                  "draftId": "op-0002",
                  "actionRaw": "切除术",
                  "actionNormalized": "Cholecystectomy",
                  "targetRaw": "胆囊",
                  "targetNormalized": "Gallbladder",
                  "anatomicalSite": "胆囊",
                  "laterality": "NotApplicable",
                  "approach": "腹腔镜",
                  "extent": "部分",
                  "executionStatus": "Performed",
                  "independence": "Independent",
                  "temporalScope": "CurrentProcedure",
                  "extractionConfidence": 0.96,
                  "evidences": [
                    { "field": "action", "quote": "术中改行腹腔镜下胆囊部分切除术并完成", "sourceSection": "手术经过", "evidenceRole": "DirectExecution" },
                    { "field": "target", "quote": "胆囊", "sourceSection": "手术经过", "evidenceRole": "DirectAttribute", "anchorAfter": "部分切除术" },
                    { "field": "approach", "quote": "腹腔镜", "sourceSection": "手术经过", "evidenceRole": "DirectAttribute", "anchorBefore": "改行" },
                    { "field": "extent", "quote": "部分", "sourceSection": "手术经过", "evidenceRole": "DirectAttribute", "anchorBefore": "胆囊" }
                  ]
                },
                {
                  "draftId": "op-0003",
                  "actionRaw": "活组织检查",
                  "actionNormalized": "Biopsy",
                  "targetRaw": "肝",
                  "targetNormalized": "Liver",
                  "anatomicalSite": "肝",
                  "laterality": "NotApplicable",
                  "approach": "腹腔镜",
                  "executionStatus": "Performed",
                  "independence": "Independent",
                  "temporalScope": "CurrentProcedure",
                  "extractionConfidence": 0.95,
                  "evidences": [
                    { "field": "action", "quote": "另在腹腔镜下行肝活组织检查", "sourceSection": "手术经过", "evidenceRole": "DirectExecution" },
                    { "field": "target", "quote": "肝", "sourceSection": "手术经过", "evidenceRole": "DirectAttribute" },
                    { "field": "approach", "quote": "腹腔镜", "sourceSection": "手术经过", "evidenceRole": "DirectAttribute", "anchorBefore": "另在" }
                  ]
                },
                {
                  "draftId": "op-0004",
                  "actionRaw": "其他操作",
                  "executionStatus": "NotPerformed",
                  "independence": "Independent",
                  "temporalScope": "PreoperativePlan",
                  "extractionConfidence": 0.90,
                  "evidences": [
                    { "field": "action", "quote": "原拟行的其他操作取消", "sourceSection": "手术经过", "evidenceRole": "PlannedOnly" }
                  ]
                }
              ],
              "relations": [
                { "fromDraftId": "op-0001", "toDraftId": "op-0002", "relationType": "SupersededBy", "confidence": 0.95 }
              ]
            }
            """;

        var mockClient = new StubPrivateModelClient(new Cm3PrivateModelResponse(true, mockJson));
        var aiAssist = new Cm3SemanticAssistService(mockClient);
        var extractor = new Cm3OperationFactExtractor(aiAssist, new Cm3EvidenceGrounder());
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());
        var orchestrator = new Cm3DualEngineOrchestrator(RealProvider.Value, extractor, matcher, aiAssist);

        var run = await orchestrator.RunAsync(new Cm3ExtractionRequest(text, "SIM-E2E-1", AllowAiAssist: true));
        run.AiDegraded.Should().BeFalse();
        run.Extraction.Facts.Should().HaveCount(4);
        run.Extraction.Relations.Should().ContainSingle(r => r.RelationType == Cm3RelationType.SupersededBy);

        var byId = run.MatchResults.ToDictionary(m => m.FactId);
        // 旧术式 Superseded 与取消项 NotPerformed 均不进入已实施出码
        byId["op-0001"].Candidates.Should().BeEmpty();
        byId["op-0004"].Candidates.Should().BeEmpty();

        // 改行后完成的胆囊部分切除 -> 51.24 ExactMatch
        byId["op-0002"].Status.Should().Be(Cm3MatchStatus.ExactMatch);
        byId["op-0002"].Candidates.Should().ContainSingle(c => c.CodeExpression == "51.24");

        // 正文独有的腹腔镜下肝活组织检查 -> 50.14 ExactMatch
        byId["op-0003"].Status.Should().Be(Cm3MatchStatus.ExactMatch);
        byId["op-0003"].Candidates.Should().ContainSingle(c => c.CodeExpression == "50.14");
    }

    [Fact]
    public async Task E019_AiTimeoutAndInvalidSchema_GracefullyDegradesToDeterministicExtractor()
    {
        const string text = "手术名称：腹腔镜下胆囊部分切除术\n手术经过：术中行腹腔镜下胆囊部分切除术。";

        // 1. AI 超时降级
        var timeoutClient = new StubPrivateModelClient(new Cm3PrivateModelResponse(false, null, Cm3DegradeReason.Timeout, "ModelTimeout"));
        var extractor1 = new Cm3OperationFactExtractor(new Cm3SemanticAssistService(timeoutClient));
        var res1 = await extractor1.ExtractAsync(new Cm3ExtractionRequest(text, "R-TO", AllowAiAssist: true));
        res1.AiDegraded.Should().BeTrue();
        res1.DegradeReason.Should().Be(Cm3DegradeReason.Timeout);
        res1.Facts.Should().NotBeEmpty();

        // 2. AI 返回非法 Schema 降级
        var badSchemaClient = new StubPrivateModelClient(new Cm3PrivateModelResponse(true, "{ \"operations\": [ { \"actionRaw\": \"切除\", \"executionStatus\": \"INVALID_ENUM\" } ] }"));
        var extractor2 = new Cm3OperationFactExtractor(new Cm3SemanticAssistService(badSchemaClient));
        var res2 = await extractor2.ExtractAsync(new Cm3ExtractionRequest(text, "R-BAD", AllowAiAssist: true));
        res2.AiDegraded.Should().BeTrue();
        res2.DegradeReason.Should().Be(Cm3DegradeReason.InvalidSchema);
        res2.Facts.Should().NotBeEmpty();
    }

    [Fact]
    public async Task PrivacyPolicy_BlocksExternalPublicEndpointWhenAllowExternalIsFalse()
    {
        using var client = new OpenAiCompatibleModelClient(new Cm3AiOptions
        {
            Enabled = true,
            Endpoint = "https://api.openai.com/v1",
            Model = "gpt-4o",
            AllowExternalEndpoint = false
        });

        var resp = await client.CompleteAsync(new Cm3PrivateModelRequest("sys", "user"));
        resp.Success.Should().BeFalse();
        resp.FailureReason.Should().Be(Cm3DegradeReason.EndpointUnavailable);
        resp.ErrorCategory.Should().Be("ExternalEndpointBlockedByPrivacyPolicy");
    }

    [Fact]
    public void ClosedSetSchemaParser_RejectsHallucinatedNodeIdsOutsideClosedSet()
    {
        var allowed = new[]
        {
            new Cm3ClosedSetRecallItem(5294, 5295, "活组织检查", "活组织检查", "Biopsy", true)
        };

        var ok = Cm3AiSchemaParser.TryParseClosedSetAlignment(
            """{"alignedNodeIds": [999999], "alignedTerms": ["虚构术式"], "rationale": "guess"}""",
            "op-1", allowed, out var alignment, out var err);

        ok.Should().BeFalse();
        alignment.Should().BeNull();
        err.Should().Be("HallucinatedNodeIdRejected");
    }

    [Fact]
    public void TextCoordinateMap_PreservesUtf16OffsetsAcrossNewlinesAndFullWidthPunctuation()
    {
        const string original = "第一行\r\n  腹腔镜下\n  胆囊  部分切除术（完成）";
        var map = new Cm3TextCoordinateMap(original);
        var spans = map.FindAllSpans("腹腔镜下胆囊部分切除术(完成)");
        spans.Should().ContainSingle();
        var slice = original.Substring(spans[0].Start, spans[0].Length);
        slice.Should().StartWith("腹腔镜下").And.EndWith("（完成）");
    }

    [Fact]
    public void StrictJsonSchemas_AreValidAndConstrainEnums()
    {
        Cm3JsonSchemas.FactExtractionSchema.GetProperty("type").GetString().Should().Be("object");
        Cm3JsonSchemas.ClosedSetAlignmentSchema.GetProperty("required").EnumerateArray()
            .Select(e => e.GetString()).Should().Contain(["alignedNodeIds", "alignedTerms", "rationale"]);
        Cm3JsonSchemas.DifferenceExplanationSchema.GetProperty("required").EnumerateArray()
            .Select(e => e.GetString()).Should().Contain("explanation");
    }

    [Fact]
    public void M1a_ValidateLabelsAndLayeredEvaluator_WorkOnPhase1SyntheticFixtures()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ResolveWorkbookPath())!, ".."));
        var fixtures = Path.Combine(repoRoot, "tests", "fixtures", "cm3-phase1");
        var recPath = Path.Combine(fixtures, "records.json");
        var lblPath = Path.Combine(fixtures, "labels.json");
        var predPath = Path.Combine(fixtures, "predictions.json");

        using var valOut = new StringWriter();
        using var valErr = new StringWriter();
        var valCode = ICD.Engine.ImportCli.Cm3.Cm3ValidateLabelsCommand.Run(
            ["--cm3-validate-labels", "--records", recPath, "--labels", lblPath], valOut, valErr);
        valCode.Should().Be(0);
        valOut.ToString().Should().Contain("\"valid\": true");

        using var evalOut = new StringWriter();
        using var evalErr = new StringWriter();
        var evalCode = ICD.Engine.ImportCli.Cm3.Cm3EvalV2Command.Run(
            ["--cm3-eval-v2", "--records", recPath, "--labels", lblPath, "--predictions", predPath, "--split", "dev"],
            evalOut, evalErr);
        evalCode.Should().Be(0);
        var json = evalOut.ToString();
        json.Should().Contain("\"extractionF1\"");
        json.Should().Contain("\"definiteAccuracy\"");
        json.Should().Contain("\"searchIncompleteRate\"");
        json.Should().Contain("\"aiDegradedRate\"");
    }

    [Fact]
    public void Grounder_ResolvesSameSentenceAttributesAndPriorApproachWithinSession_WithoutCrossSessionLeak()
    {
        const string record =
            "第一次手术记录\n手术经过：遂中转开腹，改行开腹胆囊部分切除术。\n探查肝脏右叶表面见结节，另行肝楔形活检术，标本送检。\n\n" +
            "第二次手术记录\n手术经过：行简单缝合术。";

        var sessions = Cm3SessionSegmenter.Segment(record);
        sessions.Should().HaveCount(2);

        var grounder = new Cm3EvidenceGrounder();
        var draftInS1 = new Cm3OperationDraft(
            DraftId: "op-biopsy",
            SessionId: sessions[0].SessionId,
            Action: new("活检术", "Biopsy"),
            Target: new("肝脏", "Liver"),
            AnatomicalSite: "肝脏右叶",
            Subsite: null,
            Laterality: Cm3Laterality.Right,
            AnatomicalLayer: null,
            Approach: "开腹",
            Extent: "楔形",
            DeviceOrMaterial: ["不存在的虚构器械"],
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts: [new("action", "另行肝楔形活检术", "手术经过", Cm3EvidenceRole.DirectExecution)],
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>());

        var draftInS2 = new Cm3OperationDraft(
            DraftId: "op-s2",
            SessionId: sessions[1].SessionId,
            Action: new("缝合术", "Suture"),
            Target: null,
            AnatomicalSite: null,
            Subsite: null,
            Laterality: Cm3Laterality.Unspecified,
            AnatomicalLayer: null,
            Approach: "开腹", // 仅出现在场次1，严禁跨场继承！
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts: [new("action", "行简单缝合术", "手术经过", Cm3EvidenceRole.DirectExecution)],
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        var grounded = grounder.VerifyInSessions(record, sessions, [draftInS1, draftInS2]);
        grounded.Facts.Should().HaveCount(2);

        var f1 = grounded.Facts.Single(f => f.FactId == "op-biopsy");
        f1.Target!.Raw.Should().Be("肝脏");
        f1.AnatomicalSite.Should().Be("肝脏右叶");
        f1.Laterality.Should().Be(Cm3Laterality.Right);
        f1.Approach.Should().Be("开腹");
        f1.Extent.Should().Be("楔形");
        f1.DeviceOrMaterial.Should().BeEmpty("原文未出现的器械必须继续拦截防幻觉");
        f1.ReviewFlags.Should().Contain("EvidenceUnverified:deviceOrMaterial");
        f1.ReviewFlags.Should().NotContain("EvidenceUnverified:target");
        f1.ReviewFlags.Should().NotContain("EvidenceUnverified:approach");

        // 所有自动补充的证据必须精确对应原文 UTF-16 坐标
        var f1Evs = grounded.Evidences.Where(e => e.FactId == "op-biopsy").ToArray();
        f1Evs.Should().Contain(e => e.Field == "target" && e.Quote == "肝脏" && e.VerificationStatus == Cm3EvidenceVerification.Verified);
        f1Evs.Should().Contain(e => e.Field == "approach" && e.Quote == "开腹" && e.EvidenceRole == Cm3EvidenceRole.ContextOnly);
        foreach (var ev in f1Evs.Where(e => e.Start.HasValue && e.Length.HasValue))
            record.Substring(ev.Start!.Value, ev.Length!.Value).Should().Be(ev.Quote);

        // 场次2严禁借用场次1的“开腹”
        var f2 = grounded.Facts.Single(f => f.FactId == "op-s2");
        f2.Approach.Should().BeNull();
        f2.ReviewFlags.Should().Contain("EvidenceUnverified:approach");
    }

    [Fact]
    public async Task RealWorkbook_LiverWedgeBiopsy_OpenHits5012_AndLaparoscopicHits5014()
    {
        var snapshot = RealProvider.Value.GetActiveSnapshot();
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        var openFact = new Cm3OperationFact(
            FactId: "op-liver-open",
            SessionId: "s-1",
            Action: new("活检术", "Biopsy"),
            Target: new("肝脏右叶", "Liver"),
            AnatomicalSite: "肝脏右叶",
            Subsite: null,
            Laterality: Cm3Laterality.Right,
            AnatomicalLayer: null,
            Approach: "开腹",
            Extent: "楔形",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-act", "ev-tgt", "ev-app"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>());

        var openRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            openFact,
            [
                new Cm3OperationEvidence("ev-act", "op-liver-open", "s-1", "action", "另行肝楔形活检术", 0, 8, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution),
                new Cm3OperationEvidence("ev-tgt", "op-liver-open", "s-1", "target", "肝脏", 0, 2, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectAttribute),
                new Cm3OperationEvidence("ev-app", "op-liver-open", "s-1", "approach", "开腹", 0, 2, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.ContextOnly)
            ],
            snapshot));

        openRes.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        openRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "50.12");

        var lapFact = openFact with { FactId = "op-liver-lap", Approach = "腹腔镜" };
        var lapRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            lapFact,
            [
                new Cm3OperationEvidence("ev-act", "op-liver-lap", "s-1", "action", "腹腔镜下肝楔形活检术", 0, 10, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution),
                new Cm3OperationEvidence("ev-tgt", "op-liver-lap", "s-1", "target", "肝脏", 0, 2, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectAttribute),
                new Cm3OperationEvidence("ev-app", "op-liver-lap", "s-1", "approach", "腹腔镜", 0, 3, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectAttribute)
            ],
            snapshot));

        lapRes.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        lapRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "50.14");
    }

    [Fact]
    public async Task Grounder_SpanAmbiguousAction_StillGroundsApproachFromCandidateSentencesAndHits4701()
    {
        const string record =
            "手术名称：腹腔镜下阑尾切除术\n" +
            "手术经过：常规建立气腹，探查后决定行阑尾切除术，完整切除阑尾。";

        var sessions = Cm3SessionSegmenter.Segment(record);
        var grounder = new Cm3EvidenceGrounder();
        var draft = new Cm3OperationDraft(
            DraftId: "op-app-amb",
            SessionId: sessions[0].SessionId,
            Action: new("切除术", "Appendectomy"),
            Target: new("阑尾", "Appendix"),
            AnatomicalSite: "阑尾",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts: [new("action", "阑尾切除术", "手术经过", Cm3EvidenceRole.DirectExecution)],
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "腹腔镜下阑尾切除术");

        var grounded = grounder.VerifyInSessions(record, sessions, [draft]);
        var fact = grounded.Facts.Should().ContainSingle().Subject;
        fact.Approach.Should().Be("腹腔镜", "即使 action 出现两次标为 SpanAmbiguous，也不应误杀同句/同场存在的入路");
        fact.ReviewFlags.Should().NotContain("EvidenceUnverified:approach");

        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());
        var matchRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact, grounded.Evidences, RealProvider.Value.GetActiveSnapshot()));
        matchRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "47.01");
    }

    private static Cm3OperationDraft MakeSingleQuoteDraft(
        string draftId, string sessionId, string action, string quote, string? anchorBefore) =>
        new(
            DraftId: draftId,
            SessionId: sessionId,
            Action: new(action),
            Target: null,
            AnatomicalSite: null,
            Subsite: null,
            Laterality: Cm3Laterality.Unspecified,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceDrafts: [new("action", quote, "手术经过", Cm3EvidenceRole.DirectExecution, anchorBefore, null)],
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

    private sealed class StubPrivateModelClient(Cm3PrivateModelResponse fixedResponse) : IPrivateModelClient
    {
        public bool IsEnabled => true;
        public string ModelName => "stub-local-7b";
        public Task<Cm3PrivateModelResponse> CompleteAsync(Cm3PrivateModelRequest request, CancellationToken ct = default) =>
            Task.FromResult(fixedResponse);
    }
}
