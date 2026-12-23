using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using ExcelDataReader.Exceptions;
using ICD.Engine.Infrastructure.Cm3;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>Read-only, unlabeled operation and classification-tree evidence review.</summary>
public static class Cm3OperationReview
{
    private const string Usage =
        "仅生成实验性父链待复核证据：--cm3-review --source local|synthetic --records <records.json> --index <index.xlsx> --output <new.json>。不执行导入、定码或评分。";

    private const string BodyContextReview = "BodyContextReview";
    private const string NamedNerveNecEvidence = "SourceNamedNerveNecEvidence";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly HashSet<string> AllowedQualityFlags = new(
        Enum.GetNames<Cm3IssueKind>()
            .Concat(Enum.GetNames<Cm3DirectiveKind>().Select(kind => "Directive:" + kind))
            .Concat(["ParentheticalQualifierUnverified", "MissingPathEvidence", "NoCodeInColumn",
                "IndexDirectiveUnconsumed", "IndexCodeAnnotationUnconsumed", "SpanAllocationLimitReached", "SurfaceFormUnverified",
                "SourceBilingualExtentEvidence", "SourceTerminologyAliasEvidence", "SourceLateralityUnspecified",
                "SourceSeeReferralEvidence", "SourceSubsiteUnspecified", "SourceBilingualPelvicRegionEvidence",
                NamedNerveNecEvidence, "SpecificNerveUnverified", "NecApplicabilityUnverified"]),
        StringComparer.Ordinal);

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            var options = ParseOptions(args);
            var recordsPath = LocalPath(options.Records, ".json");
            var indexPath = LocalPath(options.Index, ".xlsx");
            var outputPath = LocalPath(options.Output, ".json");
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(recordsPath, outputPath, comparison) || string.Equals(indexPath, outputPath, comparison) ||
                !IsRegularInput(recordsPath) || !IsRegularInput(indexPath) || File.Exists(outputPath) || Directory.Exists(outputPath))
                throw new InvalidDataException();

            // A structural error at any workbook node prevents a review, even if that node would never be searched.
            var loaded = Cm3IndexWorkbookLoader.Load(indexPath);
            if (!loaded.Report.StructurallyValid || loaded.Snapshot is not { } snapshot)
                throw new InvalidDataException();

            var records = ReviewRecords(recordsPath, snapshot);
            var report = new
            {
                schemaVersion = "cm3-unlabeled-operation-path-review-v1",
                source = options.Source,
                experimental = true,
                evidenceOnly = true,
                reviewOnly = true,
                labelsUsed = false,
                scoringPerformed = false,
                codeAssigned = false,
                offsetUnit = "UTF-16",
                offsetBase = 0,
                index = new { sha256 = snapshot.Source.Sha256, nodeCount = snapshot.NodesById.Count },
                summary = Summarize(records),
                records
            };

            SaveNew(outputPath, JsonSerializer.SerializeToUtf8Bytes(report, Json));
            output.WriteLine("CM3 无标签手术假设及父链证据报告已生成；候选仅供复核，未执行导入、定码或评分。");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or XmlException
                                   or ExcelReaderException or ArgumentException or NotSupportedException
                                   or UnauthorizedAccessException or SecurityException)
        {
            error.WriteLine(Usage);
            error.WriteLine("无报告生成，请核对参数、记录 JSON、索引结构、输出路径或证据跨度。");
            return 2;
        }
        catch (Exception)
        {
            error.WriteLine("CM3 父链待复核证据处理失败；未执行导入、定码或评分。");
            return 1;
        }
    }

    private static object Summarize(RecordProjection[] records)
    {
        var operations = records.SelectMany(record => record.Operations).ToArray();
        var hypothesisCount = operations.Count(operation => operation.Status != BodyContextReview);
        var candidates = operations.SelectMany(operation => operation.PathReview.Candidates).ToArray();
        return new
        {
            recordCount = records.Length,
            titleFieldCount = records.Sum(record => record.Title.FieldCount),
            recordsWithTitleEvidence = records.Count(record => record.Title.ItemCount > 0),
            titleItemCount = records.Sum(record => record.Title.ItemCount),
            titleOccurrenceCount = records.Sum(record => record.Title.OccurrenceCount),
            recordsWithBodyEvidence = records.Count(record => record.Body.ItemCount > 0),
            bodyItemCount = records.Sum(record => record.Body.ItemCount),
            recordsWithOperations = records.Count(record => record.Operations.Any(operation => operation.Status != BodyContextReview)),
            operationHypothesisCount = hypothesisCount,
            bodyContextReviewCount = operations.Length - hypothesisCount,
            reviewItemCount = operations.Length,
            operationEvidenceCount = operations.Sum(operation => operation.Evidence.Length),
            unlinkedPotentialCount = records.Sum(record => record.Assembly.UnlinkedPotentialCount),
            auxiliaryCount = records.Sum(record => record.Assembly.AuxiliaryCount),
            contextCount = records.Sum(record => record.Assembly.ContextCount),
            recordsWithCandidates = records.Count(record => record.Operations.Any(operation => operation.PathReview.Candidates.Length > 0)),
            operationsWithCandidates = operations.Count(operation => operation.PathReview.Candidates.Length > 0),
            candidateCount = candidates.Length,
            totalCandidateCount = operations.Sum(operation => (long)operation.PathReview.TotalCandidateCount),
            titleStatuses = CountBy(records.Select(record => record.Title.Status)),
            bodyStatuses = CountBy(records.Select(record => record.Body.Status)),
            assemblyStatuses = CountBy(records.Select(record => record.Assembly.Status)),
            operationStatuses = CountBy(operations.Select(operation => operation.Status)),
            pathReviewStatuses = CountBy(operations.Select(operation => operation.PathReview.Status)),
            candidateStatuses = CountBy(candidates.Select(candidate => candidate.Status))
        };
    }

    private static RecordProjection[] ReviewRecords(string path, Cm3IndexSnapshot snapshot)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var doc = JsonDocument.Parse(file);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
            throw new InvalidDataException();

        return root.EnumerateArray().Select((record, index) =>
        {
            if (record.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            var fields = record.EnumerateObject()
                .Where(property => property.Name.Equals("text", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (fields.Length != 1 || fields[0].Value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException();
            // IDs, names, labels and the other original fields are never returned or logged.
            return ProjectRecord(index + 1, fields[0].Value.GetString()!, snapshot);
        }).ToArray();
    }

    private static RecordProjection ProjectRecord(int ordinal, string text, Cm3IndexSnapshot snapshot)
    {
        var title = Cm3TitleEvidenceExtractor.Extract(text);
        var body = Cm3BodyEvidenceExtractor.Extract(text);
        if (title.FieldCount < 0 ||
            title.Status is not ("TitleEvidenceOnly" or "NoTitle" or "ConflictingTitles" or "NeedsReview") ||
            body.Status is not ("NoStructuredBody" or "NoEvidence" or "ReviewRequired" or "EvidenceExtracted"))
            throw new InvalidDataException();

        var available = new HashSet<EvidenceProjection>();
        foreach (var item in title.Items)
        {
            if (item.Status != "TitleEvidenceOnly" ||
                !item.Occurrences.Any(span => span.Start == item.Start && span.Length == item.Length))
                throw new InvalidDataException();
            ValidateSpan(text, item.Start, item.Length, item.Text);
            foreach (var span in item.Occurrences)
            {
                ValidateSpan(text, span.Start, span.Length, item.Text);
                available.Add(new(span.Start, span.Length, "Title", "TitleEvidenceOnly", "Title"));
            }
        }

        foreach (var item in body.Items)
        {
            if (item.State is not ("PerformedEvidence" or "Negated" or "Planned" or "History" or "Uncertain" or "Observation") ||
                item.Role is not ("PotentialProcedure" or "AuxiliaryStep" or "Context"))
                throw new InvalidDataException();
            ValidateSpan(text, item.Start, item.Length, item.Text);
            available.Add(new(item.Start, item.Length, "Body", item.State, item.Role));
        }

        var assembly = Cm3OperationAssembler.Assemble(text, title, body);
        if (assembly.Status is not ("NeedsReview" or "NoOperations" or "ConflictReview") ||
            assembly.UnlinkedPotentialCount < 0 || assembly.AuxiliaryCount < 0 || assembly.ContextCount < 0 ||
            assembly.Operations.SkipWhile(op => op.Status != BodyContextReview).Any(op => op.Status != BodyContextReview))
            throw new InvalidDataException();
        var operations = assembly.Operations.Select((op, index) =>
            ProjectOperation(index + 1, text, available, op, snapshot)).ToArray();
        return new(ordinal,
            new(title.FieldCount, title.Status, title.Items.Length, title.Items.Sum(item => item.Occurrences.Length)),
            new(body.Status, body.Items.Length),
            new(assembly.Status, assembly.UnlinkedPotentialCount, assembly.AuxiliaryCount, assembly.ContextCount),
            operations);
    }

    private static OperationProjection ProjectOperation(int ordinal, string text, HashSet<EvidenceProjection> available,
        Cm3OperationHypothesis op, Cm3IndexSnapshot snapshot)
    {
        if (op.Status is not ("TitleOnlyReview" or "BodySupportedReview" or "BodyOnlyReview" or "ConflictReview" or BodyContextReview))
            throw new InvalidDataException();
        var evidence = op.Evidence.Select(item =>
            new EvidenceProjection(item.Start, item.Length, item.Source, item.State, item.Role)).ToArray();
        if (evidence.Length == 0 ||
            evidence.Any(item => !available.Contains(item) && !IsPositiveBodySubspan(text, available, item)))
            throw new InvalidDataException();

        var qualifierCounts = new QualifierCounts(op.Actions.Length, op.Targets.Length, op.Approaches.Length,
            op.Lateralities.Length, op.Extents.Length);
        if (op.Status == BodyContextReview)
        {
            // An uncertain parent is a standalone review item, never an operation or matcher input.
            if (op.MatchTexts.Length != 0 || evidence is not [var parent] || !IsUncertainPotentialBody(parent) ||
                !available.Contains(parent) || !IsOriginalSpan(text, parent.Start, parent.Length) ||
                available.Any(other => other.Source == "Body" && other != parent &&
                    parent.Start < other.Start + other.Length && other.Start < parent.Start + parent.Length))
                throw new InvalidDataException();
            return new(ordinal, op.Status, evidence, qualifierCounts, new("BlockedEvidence", 0, []));
        }

        if (evidence.Any(IsUncertainPotentialBody))
            throw new InvalidDataException();

        PathReviewProjection review;
        if (op.Status == "ConflictReview" || evidence.Any(item => item.Source == "Body" && item.State == "Negated"))
        {
            review = new("BlockedConflict", 0, []);
        }
        else
        {
            var originalEvidence = evidence
                .Where(item => item is { Source: "Title", State: "TitleEvidenceOnly", Role: "Title" } ||
                               IsPositiveBody(item))
                .Select(item => text.Substring(item.Start, item.Length)).ToHashSet(StringComparer.Ordinal);
            // No order/normalization fallback: a term must be an intact original span belonging to this operation.
            if (evidence.Any(item => item.Source == "Body" && (item.State is "Planned" or "History")) ||
                op.MatchTexts.Length == 0 || op.MatchTexts.Any(term => !originalEvidence.Contains(term)))
            {
                review = new("BlockedEvidence", 0, []);
                // No verified query was produced. Clarification does not open the blocked search.
                if (op.MatchTexts.Length == 0)
                    review = WithTitleManualReview(review, text, op, evidence, available, qualifierCounts);
            }
            else if (op.Actions.Length > 0 && op.Targets.Length > 0)
            {
                var ordinary = Cm3OperationPathReviewer.Review(snapshot, op.MatchTexts);
                review = ProjectPathReview(snapshot, ordinary, op.MatchTexts);
                // A clarification can annotate only an originally empty ordinary search.
                if (ordinary is { Status: "NoCandidates", TotalCandidateCount: 0, Candidates: [] })
                    review = WithTitleManualReview(review, text, op, evidence, available, qualifierCounts, ordinaryQuery: true);
            }
            else if (op.Status == "TitleOnlyReview" && op.Actions.Length == 0 && op.Targets.Length == 0 &&
                op.MatchTexts.Length == 1 &&
                evidence.All(item => item is { Source: "Title", State: "TitleEvidenceOnly", Role: "Title" } &&
                    text.AsSpan(item.Start, item.Length).SequenceEqual(op.MatchTexts[0].AsSpan())))
            {
                var exact = Cm3OperationPathReviewer.ReviewExactTitle(snapshot, op.MatchTexts);
                review = ProjectPathReview(snapshot, exact);
                // Use the original matcher outcome, not a path whose candidates were filtered later.
                if (exact is { Status: "NoCandidates", TotalCandidateCount: 0, Candidates: [] })
                    review = WithTitleManualReview(review, text, op, evidence, available, qualifierCounts, strictExactTitle: true);
            }
            else
                review = new("BlockedEvidence", 0, []);
        }
        // A valid work item can have independently known qualifiers that the route-neutral
        // fallback did not establish. Omit just that fallback, not the record or legacy paths.
        if (qualifierCounts is not { Actions: 1, Targets: 1, Approaches: 0, Lateralities: 0, Extents: 0 } &&
            review.Candidates.Any(IsPelvicRegionBridge))
        {
            review = OmitCandidates(review, IsPelvicRegionBridge);
        }
        if (review.Candidates.Any(IsNamedNerveNecBridge) && !HasNamedNerveOperationScope(op))
            review = OmitCandidates(review, IsNamedNerveNecBridge);

        return new(ordinal, op.Status, evidence, qualifierCounts, review);
    }

    private static PathReviewProjection WithTitleManualReview(PathReviewProjection review, string text,
        Cm3OperationHypothesis op, EvidenceProjection[] evidence, HashSet<EvidenceProjection> available, QualifierCounts counts,
        bool ordinaryQuery = false, bool strictExactTitle = false)
    {
        var emptyOrdinaryScope = ordinaryQuery && review.Status == "NoCandidates" &&
            counts is { Actions: 1, Targets: 1, Approaches: 0, Extents: 0 } && op.MatchTexts is [_];
        var cranialScope = emptyOrdinaryScope && counts.Lateralities == 0 && op.Actions is ["清除"];
        var carotidScope = emptyOrdinaryScope && counts.Lateralities == 1 &&
            op.Actions is ["剥脱"] && op.Targets is ["颈总动脉外膜"] &&
            op.Lateralities is [var side] && side is ("左" or "左侧" or "右" or "右侧") &&
            string.Equals(op.MatchTexts[0], side + "颈总动脉外膜剥脱术", StringComparison.Ordinal);
        var neurovascularScope = emptyOrdinaryScope && counts.Lateralities == 1 &&
            op.Actions is ["探查"] && op.Targets is ["上肢神经血管"] &&
            op.Lateralities is [var upperLimbSide] && upperLimbSide is ("左" or "左侧" or "右" or "右侧") &&
            string.Equals(op.MatchTexts[0], upperLimbSide + "上肢神经血管探查术", StringComparison.Ordinal);
        var eligibleShape = ordinaryQuery
            ? cranialScope || carotidScope || neurovascularScope
            : counts is { Actions: 0, Targets: 0, Approaches: 0, Lateralities: 0, Extents: 0 };
        if (review is not { Status: "NoCandidates" or "BlockedEvidence", TotalCandidateCount: 0, Candidates: [] } ||
            op.Status != "TitleOnlyReview" || !eligibleShape ||
            evidence.Any(item => item is not { Source: "Title", State: "TitleEvidenceOnly", Role: "Title" } ||
                                 !available.Contains(item) || !IsOriginalSpan(text, item.Start, item.Length)))
            return review;

        // Re-evaluate the actual source title and expose only this closed, non-coding contract.
        var cue = Cm3OperationManualReview.Evaluate(text, op);
        if (cue is not { EvidenceScope: "TitleOnlyNoBoundBodyEvidence" })
            return review;

        var approved = cue switch
        {
            {
                Reason: "CraniotomyHematomaCompartmentUnresolved",
                RequiredChecks: ["PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction"]
            } => cranialScope,
            {
                Reason: "CarotidOuterWallProcedureUnresolved",
                RequiredChecks: ["PerformedProcedure", "VesselIdentityAndLaterality", "VesselWallLayer", "VascularTreatmentAction"]
            } => carotidScope,
            {
                Reason: "UpperLimbNeurovascularExplorationUnresolved",
                RequiredChecks: ["PerformedProcedure", "NeurovascularTargetAndLaterality", "ExplorationScopeAndAction", "SeparateProcedureDocumentation"]
            } => neurovascularScope,
            {
                Reason: "BreastConservingExtentUnresolved",
                RequiredChecks: ["PerformedProcedure", "ResectionExtent"]
            } => !ordinaryQuery,
            {
                Reason: "LimbHematomaClearanceDrainageUnresolved",
                RequiredChecks: ["PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction", "SeparateProcedureDocumentation"]
            } or
            {
                Reason: "ThyroidCancerRadicalExtentUnresolved",
                RequiredChecks: ["PerformedProcedure", "ThyroidResectionExtent", "PathologyBasis", "LymphNodeDissectionDocumentation"]
            } => strictExactTitle && !ordinaryQuery && review.Status == "NoCandidates" && op.MatchTexts is [_],
            _ => false
        };
        return approved ? review with { ManualReview = new(cue.Reason, cue.EvidenceScope, cue.RequiredChecks) } : review;
    }

    private static PathReviewProjection OmitCandidates(PathReviewProjection review, Func<CandidateProjection, bool> omit)
    {
        var kept = review.Candidates.Where(candidate => !omit(candidate)).ToArray();
        var total = review.TotalCandidateCount - (review.Candidates.Length - kept.Length);
        return new(total == 0 ? "NoCandidates" : review.Status, total, kept);
    }

    private static bool IsPelvicRegionBridge(CandidateProjection candidate) =>
        candidate.QualityFlags.Contains("SourceBilingualPelvicRegionEvidence", StringComparer.Ordinal);

    private static bool IsNamedNerveNecBridge(CandidateProjection candidate) =>
        candidate.QualityFlags.Contains(NamedNerveNecEvidence, StringComparer.Ordinal);

    private static bool HasNamedNerveOperationScope(Cm3OperationHypothesis op)
    {
        if (op.Actions is not ["探查"] || op.Targets is not ["喉返神经"] ||
            op.Approaches.Length != 0 || op.Extents.Length != 0 || op.MatchTexts.Length == 0)
            return false;
        var side = op.Lateralities.Length == 0 ? string.Empty : NormalizeSide(op.Lateralities[0]);
        return side is not null && op.Lateralities.All(value => NormalizeSide(value) == side) &&
            op.MatchTexts.All(clip => NamedNerveClipSide(clip) == side);
    }

    private static string? NormalizeSide(string value) => value switch
    {
        "左" or "左侧" => "左",
        "右" or "右侧" => "右",
        _ => null
    };

    private static string NamedNerveClipSide(string text)
    {
        // The matcher already verified each complete original clip. Recheck its side against
        // the assembler independently; two spelling variants of one side count as one side.
        var clip = text.AsSpan().Trim();
        if (clip.StartsWith("施行", StringComparison.Ordinal) || clip.StartsWith("予行", StringComparison.Ordinal))
            clip = clip[2..];
        else if (clip.StartsWith("行", StringComparison.Ordinal))
            clip = clip[1..];
        if (clip.StartsWith("探查", StringComparison.Ordinal))
            clip = clip[2..];
        return clip.StartsWith("左", StringComparison.Ordinal) ? "左" :
            clip.StartsWith("右", StringComparison.Ordinal) ? "右" : string.Empty;
    }

    private static bool IsUncertainPotentialBody(EvidenceProjection evidence) =>
        evidence is { Source: "Body", State: "Uncertain", Role: "PotentialProcedure" };

    private static bool IsPositiveBody(EvidenceProjection evidence) =>
        evidence is { Source: "Body", State: "PerformedEvidence", Role: "PotentialProcedure" };

    private static bool IsPositiveBodySubspan(string text, HashSet<EvidenceProjection> available, EvidenceProjection item)
    {
        if (!IsPositiveBody(item) || !IsOriginalSpan(text, item.Start, item.Length))
            return false;

        // 3A has already validated the full parent slices against the same original UTF-16 input.
        // No merging adjacent parents or borrowing a conflicting/non-positive overlapping body slice.
        var end = item.Start + item.Length;
        return available.Any(parent => IsPositiveBody(parent) && parent.Start <= item.Start && end <= parent.Start + parent.Length) &&
            !available.Any(other => other.Source == "Body" && !IsPositiveBody(other) &&
                item.Start < other.Start + other.Length && other.Start < end);
    }

    private static PathReviewProjection ProjectPathReview(Cm3IndexSnapshot snapshot, Cm3OperationPathReview review,
        string[]? verifiedClips = null)
    {
        if (review.Status is not ("NoUsableEvidence" or "EvidenceLimitExceeded" or "NoCandidates" or
                                  "ReviewOnly" or "CandidateLimitExceeded") ||
            review.TotalCandidateCount < review.Candidates.Length)
            throw new InvalidDataException();

        return new(review.Status, review.TotalCandidateCount,
            review.Candidates.Select(candidate => candidate.QualityFlags.Contains(NamedNerveNecEvidence, StringComparer.Ordinal)
                ? ProjectCandidateFromScope(snapshot, candidate, verifiedClips)
                : ProjectCandidate(snapshot, candidate)).ToArray());
    }

    private static CandidateProjection ProjectCandidate(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate) =>
        ProjectCandidateFromScope(snapshot, candidate, null);

    private static CandidateProjection ProjectCandidateFromScope(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate,
        string[]? verifiedClips)
    {
        var ids = candidate.SourceIds;
        if (candidate.Status is not ("CompletePathReview" or "MissingPathEvidence" or "UnresolvedIndexEvidence") ||
            candidate.QualityFlags.Any(flag => !AllowedQualityFlags.Contains(flag)))
            throw new InvalidDataException();

        var nodes = ReadVerifiedIndexPath(snapshot, ids, candidate.ExcelRows);
        var terminal = nodes[^1];
        if (!string.Equals(terminal.CodeText, candidate.RawCodeE, StringComparison.Ordinal))
            throw new InvalidDataException();
        RequireOriginalIndexPath(nodes, candidate.OriginalPath);

        var matched = candidate.MatchedNodeIds.ToHashSet();
        var missing = candidate.MissingNodeIds.ToHashSet();
        if (matched.Count != candidate.MatchedNodeIds.Length || missing.Count != candidate.MissingNodeIds.Length ||
            matched.Overlaps(missing) || matched.Count + missing.Count != ids.Length ||
            ids.Any(id => !matched.Contains(id) && !missing.Contains(id)) ||
            (candidate.Status == "CompletePathReview" && missing.Count != 0))
            throw new InvalidDataException();

        var surfaceForm = candidate.QualityFlags.Contains("SurfaceFormUnverified", StringComparer.Ordinal);
        var bilingualExtent = candidate.QualityFlags.Contains("SourceBilingualExtentEvidence", StringComparer.Ordinal);
        var terminologyAlias = candidate.QualityFlags.Contains("SourceTerminologyAliasEvidence", StringComparer.Ordinal);
        var directSee = candidate.QualityFlags.Contains("SourceSeeReferralEvidence", StringComparer.Ordinal);
        var bilingualPelvic = candidate.QualityFlags.Contains("SourceBilingualPelvicRegionEvidence", StringComparer.Ordinal);
        var namedNerveNec = candidate.QualityFlags.Contains(NamedNerveNecEvidence, StringComparer.Ordinal);
        var specificNerveUnverified = candidate.QualityFlags.Contains("SpecificNerveUnverified", StringComparer.Ordinal);
        var necApplicabilityUnverified = candidate.QualityFlags.Contains("NecApplicabilityUnverified", StringComparer.Ordinal);
        var unspecifiedSourceSide = candidate.QualityFlags.Contains("SourceLateralityUnspecified", StringComparer.Ordinal);
        var unspecifiedSourceSubsite = candidate.QualityFlags.Contains("SourceSubsiteUnspecified", StringComparer.Ordinal);
        var sourceBridgeCount = (bilingualExtent ? 1 : 0) + (terminologyAlias ? 1 : 0) + (directSee ? 1 : 0) +
            (bilingualPelvic ? 1 : 0) + (namedNerveNec ? 1 : 0);
        if (sourceBridgeCount > 1 || (unspecifiedSourceSide && sourceBridgeCount == 0) ||
            namedNerveNec != specificNerveUnverified || namedNerveNec != necApplicabilityUnverified ||
            (unspecifiedSourceSubsite && !directSee) || directSee != (candidate.DirectiveReferral is not null) ||
            (sourceBridgeCount == 1 && (!surfaceForm || matched.Count != 0 || missing.Count != ids.Length)))
            throw new InvalidDataException();

        if (surfaceForm)
        {
            var unresolvedSource = string.IsNullOrWhiteSpace(terminal.CodeText) ||
                nodes.Any(node => !node.Directives.IsEmpty ||
                    (snapshot.ReviewIssuesByNode.TryGetValue(node.NodeId, out var issues) && !issues.IsEmpty));
            if (missing.Count == 0 || candidate.Status == "CompletePathReview" ||
                (unresolvedSource && candidate.Status != "UnresolvedIndexEvidence"))
                throw new InvalidDataException();
        }

        if (bilingualPelvic &&
            (candidate.Status != "MissingPathEvidence" || candidate.QualityFlags.Length != 3 ||
             !candidate.QualityFlags.Contains("MissingPathEvidence", StringComparer.Ordinal) ||
             !Cm3OperationPathReviewer.VerifyBilingualPelvicRegion(snapshot, candidate)))
            throw new InvalidDataException();

        if (namedNerveNec &&
            (verifiedClips is not { Length: > 0 } || candidate.Status != "UnresolvedIndexEvidence" ||
             !candidate.QualityFlags.Contains("Directive:SeeAlso", StringComparer.Ordinal) ||
             !candidate.QualityFlags.Contains("IndexDirectiveUnconsumed", StringComparer.Ordinal) ||
             !Cm3OperationPathReviewer.VerifyNamedNerveNec(snapshot, candidate, verifiedClips)))
            throw new InvalidDataException();

        // Free-form candidate cells come only from the immutable workbook. The optional official
        // directive is a second source citation, not text from the operation being reviewed.
        var referral = directSee ? ProjectDirectiveReferral(snapshot, candidate, nodes) : null;
        return new(nodes.Select(node => node.NodeId).ToArray(), nodes.Select(node => node.ExcelRow).ToArray(),
            terminal.CodeText, terminal.OriginalPath, candidate.Status,
            ids.Where(matched.Contains).ToArray(), ids.Where(missing.Contains).ToArray(), candidate.QualityFlags, referral);
    }

    private static DirectiveReferralProjection ProjectDirectiveReferral(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate,
        Cm3IndexNode[] target)
    {
        var r = candidate.DirectiveReferral ?? throw new InvalidDataException();
        if (r.Kind != nameof(Cm3DirectiveKind.See) || r.DirectiveColumn != "D" ||
            candidate.Status != "UnresolvedIndexEvidence" ||
            !candidate.QualityFlags.Contains("Directive:See", StringComparer.Ordinal) ||
            !candidate.QualityFlags.Contains("MissingPathEvidence", StringComparer.Ordinal))
            throw new InvalidDataException();

        var source = ReadVerifiedIndexPath(snapshot, r.SourceIds, r.SourceExcelRows);
        var anchor = ReadVerifiedIndexPath(snapshot, r.TargetAnchorIds, r.TargetAnchorExcelRows);
        var sourceTerminal = source[^1];
        if (target.Any(node => node.Directives.Any(d => d.Kind == Cm3DirectiveKind.SeeAlso)) &&
            (!candidate.QualityFlags.Contains("Directive:SeeAlso", StringComparer.Ordinal) ||
             !candidate.QualityFlags.Contains("IndexDirectiveUnconsumed", StringComparer.Ordinal)))
            throw new InvalidDataException();

        RequireOriginalIndexPath(source, r.SourceOriginalPath);
        RequireOriginalIndexPath(anchor, r.TargetAnchorOriginalPath);
        if (!string.IsNullOrWhiteSpace(sourceTerminal.CodeText) ||
            !string.Equals(sourceTerminal.CodeText, r.SourceRawCodeE, StringComparison.Ordinal) ||
            !string.Equals(sourceTerminal.IndexName, r.DirectiveRawText, StringComparison.Ordinal) ||
            !sourceTerminal.Directives.Any(d => d.Kind == Cm3DirectiveKind.See && d.Column == "D" &&
                string.Equals(d.RawText, sourceTerminal.IndexName, StringComparison.Ordinal)) ||
            anchor.Length >= candidate.SourceIds.Length ||
            !r.TargetAnchorIds.SequenceEqual(candidate.SourceIds.Take(anchor.Length)) ||
            !Cm3OperationPathReviewer.VerifyDirectSeeReferral(snapshot, candidate))
            throw new InvalidDataException();

        return new(nameof(Cm3DirectiveKind.See), source.Select(n => n.NodeId).ToArray(), source.Select(n => n.ExcelRow).ToArray(),
            sourceTerminal.CodeText, sourceTerminal.OriginalPath, "D", sourceTerminal.IndexName,
            anchor.Select(n => n.NodeId).ToArray(), anchor.Select(n => n.ExcelRow).ToArray(), anchor[^1].OriginalPath);
    }

    private static Cm3IndexNode[] ReadVerifiedIndexPath(Cm3IndexSnapshot snapshot, int[] ids, int[] rows)
    {
        if (ids.Length == 0 || ids.Length != rows.Length ||
            !snapshot.AncestorPathsByNode.TryGetValue(ids[^1], out var verifiedPath) || !ids.SequenceEqual(verifiedPath))
            throw new InvalidDataException();

        var nodes = new Cm3IndexNode[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            if (!snapshot.NodesById.TryGetValue(ids[i], out var node) || node.NodeId != ids[i] || node.Level != i ||
                node.ParentId != (i == 0 ? 0 : ids[i - 1]) || node.ExcelRow != rows[i])
                throw new InvalidDataException();
            nodes[i] = node;
        }
        return nodes;
    }

    private static void RequireOriginalIndexPath(Cm3IndexNode[] nodes, string originalPath)
    {
        if (!string.Equals(nodes[^1].OriginalPath, originalPath, StringComparison.Ordinal) ||
            !string.Equals(originalPath, string.Join("$", nodes.Select(node => node.PathSegment)), StringComparison.Ordinal))
            throw new InvalidDataException();
    }

    private static Options ParseOptions(string[] args)
    {
        if (args.Length != 9 || args[0] != "--cm3-review") throw new InvalidDataException();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            var flag = args[i];
            var value = args[i + 1];
            if (flag is not ("--source" or "--records" or "--index" or "--output") || string.IsNullOrWhiteSpace(value) ||
                value.StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(flag, value))
                throw new InvalidDataException();
        }

        if (!values.TryGetValue("--source", out var source) || source is not ("local" or "synthetic") ||
            !values.TryGetValue("--records", out var records) || !values.TryGetValue("--index", out var index) ||
            !values.TryGetValue("--output", out var output))
            throw new InvalidDataException();
        return new(source, records, index, output);
    }

    private static string LocalPath(string value, string extension)
    {
        if (IsNetworkOrDevicePath(value)) throw new InvalidDataException();
        var path = Path.GetFullPath(value);
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (IsNetworkOrDevicePath(path) || !string.Equals(Path.GetExtension(name), extension, StringComparison.OrdinalIgnoreCase) ||
            directory is null || !Directory.Exists(directory))
            throw new InvalidDataException();

        if (OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(path) ?? throw new InvalidDataException();
            var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
            if (new DriveInfo(root).DriveType == DriveType.Network || path.AsSpan(root.Length).Contains(':') ||
                stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem[..3] is "COM" or "LPT") &&
                 (stem[3] is >= '0' and <= '9' or '¹' or '²' or '³')))
                throw new InvalidDataException();
        }

        for (DirectoryInfo? parent = new(directory); parent is not null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
        return path;
    }

    private static bool IsRegularInput(string path) =>
        File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private static bool IsNetworkOrDevicePath(string path) =>
        path.Length >= 2 && (path[0] is '/' or '\\') && (path[1] is '/' or '\\');

    private static void ValidateSpan(string source, int start, int length, string text)
    {
        if (!IsOriginalSpan(source, start, length) || !source.AsSpan(start, length).SequenceEqual(text.AsSpan()))
            throw new InvalidDataException();
    }

    private static bool IsOriginalSpan(string source, int start, int length) =>
        start >= 0 && start <= source.Length && length > 0 && length <= source.Length - start &&
        !SplitsSurrogate(source, start) && !SplitsSurrogate(source, start + length);

    private static bool SplitsSurrogate(string source, int offset) =>
        offset > 0 && offset < source.Length &&
        char.IsHighSurrogate(source[offset - 1]) && char.IsLowSurrogate(source[offset]);

    private static SortedDictionary<string, int> CountBy(IEnumerable<string> labels)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var label in labels) counts[label] = counts.GetValueOrDefault(label) + 1;
        return counts;
    }

    private static void SaveNew(string path, byte[] payload)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".cm3-review-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(payload);
            }
            File.Move(temporary, path, overwrite: false);
            created = false;
        }
        finally
        {
            if (created)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private sealed record Options(string Source, string Records, string Index, string Output);
    private sealed record TitleProjection(int FieldCount, string Status, int ItemCount, int OccurrenceCount);
    private sealed record BodyProjection(string Status, int ItemCount);
    private sealed record AssemblyProjection(string Status, int UnlinkedPotentialCount, int AuxiliaryCount, int ContextCount);
    private sealed record RecordProjection(int RecordOrdinal, TitleProjection Title, BodyProjection Body,
        AssemblyProjection Assembly, OperationProjection[] Operations);
    private sealed record EvidenceProjection(int Start, int Length, string Source, string State, string Role);
    private sealed record QualifierCounts(int Actions, int Targets, int Approaches, int Lateralities, int Extents);
    private sealed record OperationProjection(int OperationOrdinal, string Status, EvidenceProjection[] Evidence,
        QualifierCounts QualifierCounts, PathReviewProjection PathReview);
    private sealed record PathReviewProjection(string Status, int TotalCandidateCount, CandidateProjection[] Candidates,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ManualReviewProjection? ManualReview = null);
    private sealed record ManualReviewProjection(string Reason, string EvidenceScope, string[] RequiredChecks);
    private sealed record CandidateProjection(int[] SourceIds, int[] ExcelRows, string RawCodeE, string OriginalPath, string Status,
        int[] MatchedNodeIds, int[] MissingNodeIds, string[] QualityFlags,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectiveReferralProjection? DirectiveReferral);
    private sealed record DirectiveReferralProjection(string Kind, int[] SourceIds, int[] SourceExcelRows,
        string SourceRawCodeE, string SourceOriginalPath, string DirectiveColumn, string DirectiveRawText,
        int[] TargetAnchorIds, int[] TargetAnchorExcelRows, string TargetAnchorOriginalPath);
}

