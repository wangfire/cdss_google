using System.Diagnostics;
using System.Globalization;
using System.Text;
using ExcelDataReader;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;
using ICD.Engine.Infrastructure.Parsing;
using Microsoft.Extensions.DependencyInjection;

namespace ICD.Engine.ImportCli;

/// <summary>
/// 国家临床版 ICD-10 V2.0 全量诊断匹配评测与 Excel 导出执行器（不写入数据库审计表）。
/// </summary>
public static class ClinicalV2BenchmarkRunner
{
    private sealed record ClinicalSourceRow(
        int RowNo,
        int ChapterNo,
        string ChapterName,
        string ClassificationCode,
        string FullDiagnosisCode,
        string OriginalPrimaryCode,
        string? OriginalSecondaryCode,
        bool OriginalIsDaggerStar,
        string OriginalCat3,
        string OriginalSubcat,
        string DiseaseName,
        string NodeLevel,
        bool IsCategoryHeader);

    private sealed record BenchmarkItemResult(
        ClinicalSourceRow Source,
        string CoreDisease,
        string ModifiersAndElements,
        string SemanticRelations,
        string MatchedLeadTerms,
        string Top1Subcategory,
        string Top1IndexPaths,
        string Top1ClinicalCode,
        string Top1ClinicalName,
        string Top1DecisionStatus,
        string Top5SubcatSummary,
        string Top5ClinicalSummary,
        bool SubcatTop1Match,
        bool SubcatTopNMatch,
        bool ClinicalTop1Match,
        bool ClinicalTopNMatch,
        bool Cat3Top1Match,
        bool HasCandidate,
        bool RequiresManualReview,
        string AssessmentGrade,
        XlsxCellStyle RowStyle,
        string RuleAndReviewNotes,
        long DurationMs,
        bool HasError,
        string? SuggestedRangeSubcategory = null);

    private static readonly string[] DetailHeaders =
    [
        "行号",
        "章号",
        "层级",
        "原始诊断编码",
        "原始主亚目",
        "原始3位类目",
        "原始诊断名称",
        "核心疾病(解析)",
        "修饰词与要素(解析)",
        "语义关系(解析)",
        "命中主导词",
        "Top1推荐亚目",
        "Top1索引匹配路径",
        "Top1推荐国临V2.0编码",
        "Top1推荐国临V2.0名称",
        "Top1裁决状态",
        "Top5候选亚目汇总",
        "Top5候选国临汇总",
        "亚目Top1一致",
        "亚目TopN命中",
        "国临Top1一致",
        "国临TopN命中",
        "3位类目Top1一致",
        "综合评估分级",
        "规则与复核提示",
        "耗时(ms)",
        "范围细分建议（仅供复核）"
    ];

    private static readonly double[] DetailColumnWidths =
    [
        8,  // 行号
        7,  // 章号
        8,  // 层级
        16, // 原始诊断编码
        12, // 原始主亚目
        12, // 原始3位类目
        36, // 原始诊断名称
        22, // 核心疾病
        38, // 修饰词与要素
        34, // 语义关系
        24, // 命中主导词
        16, // Top1推荐亚目
        56, // Top1索引匹配路径
        18, // Top1推荐国临V2.0编码
        36, // Top1推荐国临V2.0名称
        20, // Top1裁决状态
        48, // Top5候选亚目汇总
        52, // Top5候选国临汇总
        13, // 亚目Top1一致
        13, // 亚目TopN命中
        13, // 国临Top1一致
        13, // 国临TopN命中
        14, // 3位类目Top1一致
        18, // 综合评估分级
        44, // 规则与复核提示
        10, // 耗时(ms)
        24  // 细分建议不参与原亚目命中计算
    ];

    public static async Task RunAsync(
        IServiceProvider sp,
        string excelInputPath,
        string excelOutputPath,
        CancellationToken ct)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (!File.Exists(excelInputPath))
            throw new FileNotFoundException($"找不到源 Excel 文件: {excelInputPath}", excelInputPath);

        var totalSw = Stopwatch.StartNew();
        Console.WriteLine($"[1/5] 正在读取源文件: {excelInputPath}");
        var rows = ReadSourceRows(excelInputPath);
        Console.WriteLine($"      读取完成: 总计 {rows.Count:N0} 条（编码 {rows.Count(r => !r.IsCategoryHeader):N0} 条，类目 {rows.Count(r => r.IsCategoryHeader):N0} 条）。");

        Console.WriteLine("[2/5] 正在预热知识库快照并初始化无审计落库编排器...");
        var snapshotProvider = sp.GetRequiredService<IKnowledgeSnapshotProvider>();
        await snapshotProvider.ReloadAsync(ct);
        var snapshot = snapshotProvider.Current;

        var parser = sp.GetRequiredService<IDiagnosisParserPipeline>();
        var router = sp.GetRequiredService<IStrategyRouter>();
        var orchestrator = new ICDMatchingOrchestrator(snapshotProvider, parser, router, auditRepo: null,
            ruleValidator: sp.GetRequiredService<IClassificationRuleValidator>());

        Console.WriteLine($"      快照就绪: 索引={snapshot.CommonIndexVersionCode} ({snapshot.NodesBySourceId.Count:N0}节点) | 国临={snapshot.ClinicalV2VersionCode}");
        Console.WriteLine("[3/5] 正在并行执行全量智能匹配...");

        var results = new BenchmarkItemResult[rows.Count];
        var options = new MatchOptionsDto(
            MaxLeadTermCandidates: 5,
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true,
            IncludeAlternativePaths: true,
            IncludeSuspectPaths: true,
            IncludeRejected: false);

        var processed = 0;
        var subcatHitsLive = 0;
        var errorCount = 0;
        var matchSw = Stopwatch.StartNew();
        var degree = Math.Clamp(Environment.ProcessorCount, 4, 12);

        await Parallel.ForEachAsync(
            Enumerable.Range(0, rows.Count),
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
            async (idx, token) =>
            {
                var row = rows[idx];
                BenchmarkItemResult item;
                try
                {
                    var resp = await orchestrator.MatchAsync(
                        new MatchRequestDto(row.DiseaseName, Context: null, Options: options),
                        token);
                    item = BuildResult(row, resp);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Interlocked.Increment(ref errorCount);
                    item = BuildErrorResult(row, ex.Message);
                }

                results[idx] = item;
                if (item.SubcatTop1Match)
                    Interlocked.Increment(ref subcatHitsLive);

                var done = Interlocked.Increment(ref processed);
                if (done % 5000 == 0 || done == rows.Count)
                {
                    var livePct = done > 0 ? Volatile.Read(ref subcatHitsLive) * 100.0 / done : 0;
                    Console.WriteLine($"      进度: {done,6:N0} / {rows.Count:N0} ({done * 100.0 / rows.Count:F1}%) | 耗时 {matchSw.Elapsed.TotalSeconds:F1}s | 实时亚目Top1={livePct:F2}% | 异常={Volatile.Read(ref errorCount)}");
                }
            });

        matchSw.Stop();
        Console.WriteLine($"[4/5] 匹配完成，总耗时 {matchSw.Elapsed.TotalSeconds:F2}s（异常={errorCount}），正在生成 Excel 对照表...");

        var summarySheet = BuildSummarySheet(
            excelInputPath,
            snapshot,
            rows,
            results,
            matchSw.Elapsed,
            errorCount);

        var allRowsSheet = new XlsxSheetSpec(
            Name: "全量匹配对照明细",
            Headers: DetailHeaders,
            ColumnWidths: DetailColumnWidths,
            Rows: results.Select(ToDetailCells),
            FreezeHeader: true,
            AutoFilter: true);

        var missRowsSheet = new XlsxSheetSpec(
            Name: "未精确命中与待核对样本",
            Headers: DetailHeaders,
            ColumnWidths: DetailColumnWidths,
            Rows: results.Where(r => !r.SubcatTop1Match).Select(ToDetailCells),
            FreezeHeader: true,
            AutoFilter: true);

        SimpleXlsxWriter.WriteWorkbook(excelOutputPath, [summarySheet, allRowsSheet, missRowsSheet]);

        var fileInfo = new FileInfo(excelOutputPath);
        Console.WriteLine($"      Excel 已导出: {excelOutputPath} ({fileInfo.Length / 1024.0 / 1024.0:F2} MB)");

        Console.WriteLine("[5/5] 正在回读校验导出的 Excel 文件...");
        var verifiedSheets = VerifyExportedWorkbook(excelOutputPath);
        foreach (var (name, rowCount) in verifiedSheets)
        {
            Console.WriteLine($"      回读校验: Sheet [{name}] = {rowCount:N0} 行（含表头）");
        }

        totalSw.Stop();
        PrintConsoleSummary(results, errorCount, totalSw.Elapsed);
    }

    private static List<ClinicalSourceRow> ReadSourceRows(string excelInputPath)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var rows = new List<ClinicalSourceRow>(36000);

        using var fs = new FileStream(excelInputPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelReaderFactory.CreateReader(fs);

        var isHeader = true;
        var rowNo = 0;
        while (reader.Read())
        {
            if (isHeader)
            {
                isHeader = false;
                continue;
            }

            var chapterObj = reader.GetValue(0);
            if (chapterObj is null)
                continue;

            var chapterNo = Convert.ToInt32(chapterObj, CultureInfo.InvariantCulture);
            var chapterName = reader.GetValue(1)?.ToString()?.Trim() ?? string.Empty;
            var classCode = reader.GetValue(2)?.ToString()?.Trim() ?? string.Empty;
            var fullDiagCode = reader.GetValue(3)?.ToString()?.Trim() ?? string.Empty;
            var diseaseName = reader.GetValue(4)?.ToString()?.Trim() ?? string.Empty;
            var nodeLevel = reader.GetValue(6)?.ToString()?.Trim() ?? "编码";

            if (string.IsNullOrEmpty(fullDiagCode) && string.IsNullOrEmpty(diseaseName))
                continue;

            rowNo++;
            var (primary, secondary, isDaggerStar, cat3, subcat) = IndexCodeSplitter.ParseClinicalCode(fullDiagCode);

            rows.Add(new ClinicalSourceRow(
                RowNo: rowNo,
                ChapterNo: chapterNo,
                ChapterName: chapterName,
                ClassificationCode: classCode,
                FullDiagnosisCode: fullDiagCode,
                OriginalPrimaryCode: primary,
                OriginalSecondaryCode: secondary,
                OriginalIsDaggerStar: isDaggerStar,
                OriginalCat3: NormalizeCat3(cat3),
                OriginalSubcat: NormalizeSubcat(subcat),
                DiseaseName: diseaseName,
                NodeLevel: nodeLevel,
                IsCategoryHeader: string.Equals(nodeLevel, "类目", StringComparison.Ordinal)));
        }

        return rows;
    }

    private static BenchmarkItemResult BuildResult(ClinicalSourceRow row, MatchResponseDto resp)
    {
        var parsed = resp.ParsedDiagnosis;
        var entityNameById = parsed.Entities
            .GroupBy(e => e.EntityId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().SurfaceText, StringComparer.Ordinal);

        var coreDisease = string.Join("、", parsed.Entities
            .Where(e => string.Equals(e.Dimension, "CoreDisease", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.SurfaceText)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal));

        var modifierParts = new List<string>();
        foreach (var e in parsed.Entities)
        {
            if (string.Equals(e.Dimension, "CoreDisease", StringComparison.OrdinalIgnoreCase))
                continue;
            modifierParts.Add($"[{e.Dimension}]{e.SurfaceText}");
        }
        foreach (var t in parsed.TestEvidences)
        {
            var surface = string.IsNullOrWhiteSpace(t.SurfaceText) ? t.TestType : t.SurfaceText;
            modifierParts.Add($"[检查:{t.TestType}]{surface}({t.Status})");
        }
        var modifiers = string.Join(" | ", modifierParts.Distinct(StringComparer.Ordinal));

        var relations = string.Join(" ; ", parsed.Relations.Select(r =>
        {
            var src = entityNameById.TryGetValue(r.SourceEntityId, out var sName) ? sName : r.SourceEntityId;
            var tgt = entityNameById.TryGetValue(r.TargetEntityId, out var tName) ? tName : r.TargetEntityId;
            return $"{src} -{r.RelationType}-> {tgt}";
        }).Distinct(StringComparer.Ordinal));

        var leadTerms = string.Join(" | ", resp.CandidateGroups
            .SelectMany(g => g.PathEvidence)
            .Select(p => p.LeadTerm)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.Ordinal));

        var top1Group = resp.CandidateGroups.FirstOrDefault();
        var top1Clin = top1Group?.ClinicalV2Candidates.FirstOrDefault();
        var hasCandidate = top1Group is not null;

        var normOrigSubcat = row.OriginalSubcat;
        var normOrigCat3 = row.OriginalCat3;
        var normOrigClin = NormalizeClinicalCode(row.FullDiagnosisCode);

        var subcatTop1Match = top1Group is not null
            && string.Equals(NormalizeSubcat(top1Group.SubcategoryCode), normOrigSubcat, StringComparison.OrdinalIgnoreCase);

        var subcatTopNMatch = resp.CandidateGroups
            .Any(g => string.Equals(NormalizeSubcat(g.SubcategoryCode), normOrigSubcat, StringComparison.OrdinalIgnoreCase));

        var clinTop1Match = top1Clin is not null
            && string.Equals(NormalizeClinicalCode(top1Clin.ClinicalCode), normOrigClin, StringComparison.OrdinalIgnoreCase);

        var clinTopNMatch = resp.CandidateGroups
            .SelectMany(g => g.ClinicalV2Candidates)
            .Any(c => string.Equals(NormalizeClinicalCode(c.ClinicalCode), normOrigClin, StringComparison.OrdinalIgnoreCase));

        var top1Cat3 = top1Group is null
            ? string.Empty
            : NormalizeCat3(IndexCodeSplitter.ExtractPrefixes(NormalizeSubcat(top1Group.SubcategoryCode)).Category3);

        var cat3Top1Match = !string.IsNullOrEmpty(top1Cat3)
            && string.Equals(top1Cat3, normOrigCat3, StringComparison.OrdinalIgnoreCase);

        var (grade, style) = ClassifyGrade(
            hasCandidate,
            clinTop1Match,
            subcatTop1Match,
            subcatTopNMatch,
            clinTopNMatch,
            cat3Top1Match);

        if (subcatTop1Match && top1Group?.PathEvidence.Any(p => p.PathChannel == VolumeOneTabularReview.Channel) == true)
            grade = "亚目Top1一致（第一卷待核）";

        var top1SubcatDisplay = top1Group is null
            ? string.Empty
            : (top1Group.IsDaggerStar && !string.IsNullOrWhiteSpace(top1Group.SecondaryCode)
                ? $"{top1Group.SubcategoryCode}+{top1Group.SecondaryCode}*"
                : top1Group.SubcategoryCode);

        var top1IndexPaths = top1Group is null
            ? string.Empty
            : FormatIndexPaths(top1Group.PathEvidence);

        var top5SubcatSummary = string.Join(" | ", resp.CandidateGroups
            .Take(5)
            .Select(g =>
            {
                var code = g.IsDaggerStar && !string.IsNullOrWhiteSpace(g.SecondaryCode)
                    ? $"{g.SubcategoryCode}+{g.SecondaryCode}*"
                    : g.SubcategoryCode;
                return $"#{g.Rank} {code}({g.DecisionStatus},路径{g.SupportingPathCount}条)";
            }));

        var top5ClinList = new List<string>(5);
        var seenClin = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in resp.CandidateGroups.SelectMany(g => g.ClinicalV2Candidates))
        {
            if (seenClin.Add(c.ClinicalCode))
            {
                top5ClinList.Add($"{c.ClinicalCode} {c.DiseaseName}({c.MatchType})");
                if (top5ClinList.Count >= 5)
                    break;
            }
        }
        var top5ClinicalSummary = string.Join(" | ", top5ClinList);

        var notes = new List<string>();
        foreach (var m in resp.ManualReviewItems)
            if (!string.IsNullOrWhiteSpace(m)) notes.Add(m);
        if (top1Group?.SpecificityReview is { Triggered: true } spec && !string.IsNullOrWhiteSpace(spec.Message))
            notes.Add(spec.Message);
        if (top1Group is not null)
        {
            foreach (var w in top1Group.ConditionWarnings)
                // 整组提示已包含相同警告时，避免重复挤占四条展示名额。
                if (!string.IsNullOrWhiteSpace(w) && !resp.ManualReviewItems.Any(m =>
                    m?.StartsWith($"[{top1Group.SubcategoryCode}] ", StringComparison.Ordinal) == true &&
                    m.EndsWith("：" + w, StringComparison.Ordinal))) notes.Add(w);
        }
        var ruleNotes = string.Join("；", notes.Distinct(StringComparer.Ordinal).Take(4));

        return new BenchmarkItemResult(
            Source: row,
            CoreDisease: coreDisease,
            ModifiersAndElements: modifiers,
            SemanticRelations: relations,
            MatchedLeadTerms: leadTerms,
            Top1Subcategory: top1SubcatDisplay,
            Top1IndexPaths: top1IndexPaths,
            Top1ClinicalCode: top1Clin?.ClinicalCode ?? string.Empty,
            Top1ClinicalName: top1Clin?.DiseaseName ?? string.Empty,
            Top1DecisionStatus: top1Group is null ? "无候选" : top1Group.DecisionStatus.ToString(),
            Top5SubcatSummary: top5SubcatSummary,
            Top5ClinicalSummary: top5ClinicalSummary,
            SubcatTop1Match: subcatTop1Match,
            SubcatTopNMatch: subcatTopNMatch,
            ClinicalTop1Match: clinTop1Match,
            ClinicalTopNMatch: clinTopNMatch,
            Cat3Top1Match: cat3Top1Match,
            HasCandidate: hasCandidate,
            RequiresManualReview: resp.RequiresManualReview,
            AssessmentGrade: grade,
            RowStyle: style,
            RuleAndReviewNotes: ruleNotes,
            DurationMs: resp.DurationMs,
            HasError: false,
            SuggestedRangeSubcategory: top1Group?.SuggestedRangeSubcategory);
    }

    private static BenchmarkItemResult BuildErrorResult(ClinicalSourceRow row, string errorMessage)
        => new(
            Source: row,
            CoreDisease: string.Empty,
            ModifiersAndElements: string.Empty,
            SemanticRelations: string.Empty,
            MatchedLeadTerms: string.Empty,
            Top1Subcategory: string.Empty,
            Top1IndexPaths: string.Empty,
            Top1ClinicalCode: string.Empty,
            Top1ClinicalName: string.Empty,
            Top1DecisionStatus: "异常",
            Top5SubcatSummary: string.Empty,
            Top5ClinicalSummary: string.Empty,
            SubcatTop1Match: false,
            SubcatTopNMatch: false,
            ClinicalTop1Match: false,
            ClinicalTopNMatch: false,
            Cat3Top1Match: false,
            HasCandidate: false,
            RequiresManualReview: true,
            AssessmentGrade: "未匹配出候选",
            RowStyle: XlsxCellStyle.Mismatch,
            RuleAndReviewNotes: $"执行异常: {errorMessage}",
            DurationMs: 0,
            HasError: true);

    private static (string Grade, XlsxCellStyle Style) ClassifyGrade(
        bool hasCandidate,
        bool clinTop1Match,
        bool subcatTop1Match,
        bool subcatTopNMatch,
        bool clinTopNMatch,
        bool cat3Top1Match)
    {
        if (clinTop1Match)
            return ("国临Top1精确", XlsxCellStyle.ExactClinical);
        if (subcatTop1Match)
            return ("亚目Top1精确", XlsxCellStyle.ExactSubcat);
        if (subcatTopNMatch || clinTopNMatch)
            return ("候选TopN召回", XlsxCellStyle.TopNRecall);
        if (cat3Top1Match)
            return ("仅3位类目一致", XlsxCellStyle.TopNRecall);
        if (!hasCandidate)
            return ("未匹配出候选", XlsxCellStyle.Mismatch);
        return ("编码不一致", XlsxCellStyle.Mismatch);
    }

    private static string FormatIndexPaths(IReadOnlyList<PathEvidenceDto> pathEvidence)
    {
        var formatted = new List<string>(3);
        foreach (var p in pathEvidence.Take(3))
        {
            if (p.PathChannel == VolumeOneTabularReview.Channel)
            {
                var attribution = p.ValidationMessages.FirstOrDefault();
                formatted.Add($"第一卷标题（待复核）：{p.LeadTerm}" +
                    (string.IsNullOrEmpty(attribution) ? string.Empty : $"〔{attribution}〕"));
                continue;
            }
            var names = p.OriginalPathNames is { Count: > 0 } ? p.OriginalPathNames : p.PathNames;
            var count = Math.Min(p.SourceIds.Count, names.Count);
            var steps = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                steps.Add($"[{p.SourceIds[i]}]{names[i]}");
            }

            var chainText = steps.Count > 0 ? string.Join(" -> ", steps) : p.LeadTerm;
            if (p.RedirectChain.Count > 0)
            {
                var redir = string.Join(", ", p.RedirectChain.Select(r => $"{r.RedirectType}:{r.TargetText}"));
                chainText += $" (转引: {redir})";
            }
            formatted.Add(chainText);
        }
        return string.Join(" ; ", formatted);
    }

    private static IReadOnlyList<XlsxCell> ToDetailCells(BenchmarkItemResult r)
    {
        var s = r.RowStyle;
        return
        [
            new XlsxCell(null, r.Source.RowNo, s),
            new XlsxCell(null, r.Source.ChapterNo, s),
            new XlsxCell(r.Source.NodeLevel, Style: s),
            new XlsxCell(r.Source.FullDiagnosisCode, Style: s),
            new XlsxCell(r.Source.OriginalSubcat, Style: s),
            new XlsxCell(r.Source.OriginalCat3, Style: s),
            new XlsxCell(r.Source.DiseaseName, Style: s),
            new XlsxCell(r.CoreDisease, Style: s),
            new XlsxCell(r.ModifiersAndElements, Style: s),
            new XlsxCell(r.SemanticRelations, Style: s),
            new XlsxCell(r.MatchedLeadTerms, Style: s),
            new XlsxCell(r.Top1Subcategory, Style: s),
            new XlsxCell(r.Top1IndexPaths, Style: s),
            new XlsxCell(r.Top1ClinicalCode, Style: s),
            new XlsxCell(r.Top1ClinicalName, Style: s),
            new XlsxCell(r.Top1DecisionStatus, Style: s),
            new XlsxCell(r.Top5SubcatSummary, Style: s),
            new XlsxCell(r.Top5ClinicalSummary, Style: s),
            new XlsxCell(r.SubcatTop1Match ? "是" : "否", Style: s),
            new XlsxCell(r.SubcatTopNMatch ? "是" : "否", Style: s),
            new XlsxCell(r.ClinicalTop1Match ? "是" : "否", Style: s),
            new XlsxCell(r.ClinicalTopNMatch ? "是" : "否", Style: s),
            new XlsxCell(r.Cat3Top1Match ? "是" : "否", Style: s),
            new XlsxCell(r.AssessmentGrade, Style: s),
            new XlsxCell(r.RuleAndReviewNotes, Style: s),
            new XlsxCell(null, r.DurationMs, s),
            new XlsxCell(r.SuggestedRangeSubcategory, Style: s)
        ];
    }

    private static XlsxSheetSpec BuildSummarySheet(
        string excelInputPath,
        IcdKnowledgeSnapshot snapshot,
        IReadOnlyList<ClinicalSourceRow> rows,
        IReadOnlyList<BenchmarkItemResult> results,
        TimeSpan matchElapsed,
        int errorCount)
    {
        var summaryRows = new List<IReadOnlyList<XlsxCell>>();
        var total = results.Count;
        var codeOnly = results.Where(r => !r.Source.IsCategoryHeader).ToArray();
        var codeTotal = codeOnly.Length;

        var durations = results.Select(r => r.DurationMs).OrderBy(x => x).ToArray();
        var avgMs = durations.Length > 0 ? durations.Average() : 0;
        var p50Ms = Percentile(durations, 0.50);
        var p95Ms = Percentile(durations, 0.95);

        void AddSectionHeader(string title, string c2 = "", string c3 = "", string c4 = "", string c5 = "", string c6 = "", string c7 = "", string c8 = "", string c9 = "")
        {
            summaryRows.Add(
            [
                new XlsxCell(title, Style: XlsxCellStyle.Header),
                new XlsxCell(c2, Style: XlsxCellStyle.Header),
                new XlsxCell(c3, Style: XlsxCellStyle.Header),
                new XlsxCell(c4, Style: XlsxCellStyle.Header),
                new XlsxCell(c5, Style: XlsxCellStyle.Header),
                new XlsxCell(c6, Style: XlsxCellStyle.Header),
                new XlsxCell(c7, Style: XlsxCellStyle.Header),
                new XlsxCell(c8, Style: XlsxCellStyle.Header),
                new XlsxCell(c9, Style: XlsxCellStyle.Header)
            ]);
        }

        void AddKv(string k, string v)
        {
            summaryRows.Add(
            [
                new XlsxCell(k, Style: XlsxCellStyle.SummaryLabel),
                new XlsxCell(v, Style: XlsxCellStyle.Default)
            ]);
        }

        // 区块 A：任务概况
        AddSectionHeader("【A】评测任务概况", "数值 / 说明");
        AddKv("源文件", excelInputPath);
        AddKv("评测时间 (Local)", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        AddKv("索引版本", $"{snapshot.CommonIndexVersionCode} ({snapshot.NodesBySourceId.Count:N0} 节点)");
        AddKv("临床版 V2.0 版本", snapshot.ClinicalV2VersionCode);
        AddKv("词典 / 规则版本", $"{snapshot.TermDictVersionCode} / {snapshot.RuleSetVersionCode}");
        AddKv("总记录数", $"{total:N0}（编码 {codeTotal:N0} 条 + 类目 {total - codeTotal:N0} 条）");
        AddKv("执行异常数", errorCount.ToString(CultureInfo.InvariantCulture));
        AddKv("并发匹配总耗时", $"{matchElapsed.TotalSeconds:F2} s");
        AddKv("单条耗时 (Avg / P50 / P95)", $"{avgMs:F2} ms / {p50Ms} ms / {p95Ms} ms");
        summaryRows.Add([]);

        // 区块 B：核心准确率指标汇总
        AddSectionHeader("【B】核心准确率指标汇总", "全部记录命中数", "全部记录占比(%)", "纯编码命中数(不含类目)", "纯编码占比(%)");
        void AddMetric(string label, Func<BenchmarkItemResult, bool> pred, XlsxCellStyle st = XlsxCellStyle.Default)
        {
            var allHit = results.Count(pred);
            var codeHit = codeOnly.Count(pred);
            var allPct = total > 0 ? allHit * 100.0 / total : 0;
            var codePct = codeTotal > 0 ? codeHit * 100.0 / codeTotal : 0;
            summaryRows.Add(
            [
                new XlsxCell(label, Style: XlsxCellStyle.SummaryLabel),
                new XlsxCell(null, allHit, st),
                new XlsxCell($"{allPct:F2}%", Style: st),
                new XlsxCell(null, codeHit, st),
                new XlsxCell($"{codePct:F2}%", Style: st)
            ]);
        }

        AddMetric("阶段1：亚目 Top1 一致", r => r.SubcatTop1Match, XlsxCellStyle.ExactSubcat);
        AddMetric("阶段1：亚目 TopN 召回", r => r.SubcatTopNMatch, XlsxCellStyle.TopNRecall);
        AddMetric("阶段2：国临 V2.0 Top1 精确一致", r => r.ClinicalTop1Match, XlsxCellStyle.ExactClinical);
        AddMetric("阶段2：国临 V2.0 TopN 召回", r => r.ClinicalTopNMatch, XlsxCellStyle.TopNRecall);
        AddMetric("3位类目 Top1 一致", r => r.Cat3Top1Match);
        AddMetric("匹配出至少1个候选", r => r.HasCandidate);
        AddMetric("未匹配出候选", r => !r.HasCandidate, XlsxCellStyle.Mismatch);
        AddMetric("触发人工复核提示", r => r.RequiresManualReview);
        summaryRows.Add([]);

        // 区块 C：综合评估分级分布
        AddSectionHeader("【C】综合评估分级分布", "记录数", "占比(%)");
        var gradeOrder = new[]
        {
            ("国临Top1精确", XlsxCellStyle.ExactClinical),
            ("亚目Top1精确", XlsxCellStyle.ExactSubcat),
            ("候选TopN召回", XlsxCellStyle.TopNRecall),
            ("仅3位类目一致", XlsxCellStyle.TopNRecall),
            ("编码不一致", XlsxCellStyle.Mismatch),
            ("未匹配出候选", XlsxCellStyle.Mismatch)
        };
        foreach (var (grade, st) in gradeOrder)
        {
            var cnt = results.Count(r => r.AssessmentGrade == grade);
            var pct = total > 0 ? cnt * 100.0 / total : 0;
            summaryRows.Add(
            [
                new XlsxCell(grade, Style: st),
                new XlsxCell(null, cnt, st),
                new XlsxCell($"{pct:F2}%", Style: st)
            ]);
        }
        summaryRows.Add([]);

        // 区块 D：Top1 裁决状态分布
        AddSectionHeader("【D】Top1 裁决状态分布", "记录数", "占比(%)");
        foreach (var grp in results.GroupBy(r => r.Top1DecisionStatus).OrderByDescending(g => g.Count()))
        {
            var cnt = grp.Count();
            var pct = total > 0 ? cnt * 100.0 / total : 0;
            summaryRows.Add(
            [
                new XlsxCell(grp.Key, Style: XlsxCellStyle.SummaryLabel),
                new XlsxCell(null, cnt),
                new XlsxCell($"{pct:F2}%")
            ]);
        }
        summaryRows.Add([]);

        // 区块 E：分章准确率统计
        AddSectionHeader("【E】分章准确率统计", "章名称", "总条数", "亚目Top1(%)", "亚目TopN(%)", "国临Top1(%)", "国临TopN(%)", "3位类目Top1(%)", "无候选数");
        foreach (var chGroup in results.GroupBy(r => r.Source.ChapterNo).OrderBy(g => g.Key))
        {
            var list = chGroup.ToArray();
            var chCnt = list.Length;
            var chName = list[0].Source.ChapterName;
            var s1 = chCnt > 0 ? list.Count(r => r.SubcatTop1Match) * 100.0 / chCnt : 0;
            var sN = chCnt > 0 ? list.Count(r => r.SubcatTopNMatch) * 100.0 / chCnt : 0;
            var c1 = chCnt > 0 ? list.Count(r => r.ClinicalTop1Match) * 100.0 / chCnt : 0;
            var cN = chCnt > 0 ? list.Count(r => r.ClinicalTopNMatch) * 100.0 / chCnt : 0;
            var k3 = chCnt > 0 ? list.Count(r => r.Cat3Top1Match) * 100.0 / chCnt : 0;
            var noCand = list.Count(r => !r.HasCandidate);

            summaryRows.Add(
            [
                new XlsxCell($"第 {chGroup.Key} 章", Style: XlsxCellStyle.SummaryLabel),
                new XlsxCell(chName),
                new XlsxCell(null, chCnt),
                new XlsxCell($"{s1:F2}%"),
                new XlsxCell($"{sN:F2}%"),
                new XlsxCell($"{c1:F2}%"),
                new XlsxCell($"{cN:F2}%"),
                new XlsxCell($"{k3:F2}%"),
                new XlsxCell(null, noCand)
            ]);
        }

        return new XlsxSheetSpec(
            Name: "评测汇总统计",
            Headers: ["国家临床版 ICD-10 V2.0 智能匹配引擎全量评测报告", "统计值", "说明/占比", "纯编码统计", "纯编码占比", "参考维度", "参考值", "扩展维度", "扩展值"],
            ColumnWidths: [34, 42, 16, 18, 16, 14, 14, 15, 12],
            Rows: summaryRows,
            FreezeHeader: true,
            AutoFilter: false);
    }

    private static List<(string SheetName, int RowCount)> VerifyExportedWorkbook(string excelOutputPath)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sheets = new List<(string, int)>();
        using var fs = File.OpenRead(excelOutputPath);
        using var reader = ExcelReaderFactory.CreateReader(fs);

        do
        {
            var count = 0;
            while (reader.Read())
                count++;
            sheets.Add((reader.Name ?? "(unnamed)", count));
        }
        while (reader.NextResult());

        return sheets;
    }

    private static void PrintConsoleSummary(
        IReadOnlyList<BenchmarkItemResult> results,
        int errorCount,
        TimeSpan totalElapsed)
    {
        var total = results.Count;
        var codeOnly = results.Where(r => !r.Source.IsCategoryHeader).ToArray();
        var codeTotal = codeOnly.Length;

        Console.WriteLine();
        Console.WriteLine("================ 全量评测准确率汇总 ================");
        Console.WriteLine($"总记录数: {total:N0} (纯编码 {codeTotal:N0}) | 异常: {errorCount} | 端到端总耗时: {totalElapsed.TotalSeconds:F2}s");
        Console.WriteLine($"阶段1 亚目 Top1 一致:     {results.Count(r => r.SubcatTop1Match):N0} / {total:N0} ({results.Count(r => r.SubcatTop1Match) * 100.0 / total:F2}%) | 纯编码 {codeOnly.Count(r => r.SubcatTop1Match) * 100.0 / codeTotal:F2}%");
        Console.WriteLine($"阶段1 亚目 TopN 召回:     {results.Count(r => r.SubcatTopNMatch):N0} / {total:N0} ({results.Count(r => r.SubcatTopNMatch) * 100.0 / total:F2}%) | 纯编码 {codeOnly.Count(r => r.SubcatTopNMatch) * 100.0 / codeTotal:F2}%");
        Console.WriteLine($"阶段2 国临 Top1 精确:     {results.Count(r => r.ClinicalTop1Match):N0} / {total:N0} ({results.Count(r => r.ClinicalTop1Match) * 100.0 / total:F2}%) | 纯编码 {codeOnly.Count(r => r.ClinicalTop1Match) * 100.0 / codeTotal:F2}%");
        Console.WriteLine($"阶段2 国临 TopN 召回:     {results.Count(r => r.ClinicalTopNMatch):N0} / {total:N0} ({results.Count(r => r.ClinicalTopNMatch) * 100.0 / total:F2}%) | 纯编码 {codeOnly.Count(r => r.ClinicalTopNMatch) * 100.0 / codeTotal:F2}%");
        Console.WriteLine($"3位类目 Top1 一致:        {results.Count(r => r.Cat3Top1Match):N0} / {total:N0} ({results.Count(r => r.Cat3Top1Match) * 100.0 / total:F2}%)");
        Console.WriteLine($"未匹配出候选:             {results.Count(r => !r.HasCandidate):N0} / {total:N0} ({results.Count(r => !r.HasCandidate) * 100.0 / total:F2}%)");
        Console.WriteLine("====================================================");
    }

    private static string NormalizeClinicalCode(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? string.Empty
            : raw.Trim().ToUpperInvariant().Replace('†', '+').Replace('＊', '*').Replace(" ", string.Empty);

    private static string NormalizeSubcat(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw.Trim().ToUpperInvariant().Replace('†', '+').Replace('＊', '*').Replace(" ", string.Empty);
        var plusIdx = s.IndexOf('+');
        if (plusIdx > 0)
            s = s[..plusIdx];
        return s.TrimEnd('+', '*', '-', '.');
    }

    private static string NormalizeCat3(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? string.Empty
            : raw.Trim().ToUpperInvariant().TrimEnd('-', '.');

    private static long Percentile(long[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Length - 1)];
    }
}
