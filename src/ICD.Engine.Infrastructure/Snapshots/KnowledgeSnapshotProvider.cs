using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using Dapper;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;
using ICD.Engine.Infrastructure.Parsing;
using ICD.Engine.Infrastructure.Services;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Snapshots;

public sealed class KnowledgeSnapshotProvider : IKnowledgeSnapshotProvider
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private IcdKnowledgeSnapshot? _current;

    public KnowledgeSnapshotProvider(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public bool IsLoaded => Volatile.Read(ref _current) is not null;

    public IcdKnowledgeSnapshot Current =>
        Volatile.Read(ref _current)
        ?? throw new InvalidOperationException("Knowledge snapshot is not loaded. Call ReloadAsync first or ensure active COMMON_INDEX dataset exists.");

    public async Task ReloadAsync(CancellationToken ct)
    {
        await _reloadLock.WaitAsync(ct);
        try
        {
            await using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync(ct);

            var activeVersions = (await conn.QueryAsync<(string DatasetType, long Id, string VersionCode)>(
                "SELECT DatasetType, Id, VersionCode FROM dbo.IcdDatasetVersion WHERE IsActive = 1 ORDER BY Id DESC;")).ToList();

            (long Id, string VersionCode)? PickVersion(string type)
            {
                foreach (var v in activeVersions)
                {
                    if (string.Equals(v.DatasetType, type, StringComparison.OrdinalIgnoreCase))
                        return (v.Id, v.VersionCode);
                }
                return null;
            }

            var commonVer = PickVersion("COMMON_INDEX");
            if (commonVer is null)
                throw new InvalidOperationException("No active COMMON_INDEX dataset found in database.");

            var clinVer = PickVersion("CLINICAL_V2");
            var ruleVer = PickVersion("RULE_SET");
            var dictVer = PickVersion("TERM_DICT");
            var extCauseVer = PickVersion("EXTERNAL_CAUSE_INDEX");

            if (dictVer is null ||
                string.Equals(dictVer.Value.VersionCode, DefaultMedicalDictionarySeed.DefaultDictVersionCode, StringComparison.OrdinalIgnoreCase))
            {
                dictVer = await MedicalTermSeedService.EnsureSeededAsync(conn, ct);
            }

            // 1~4, 5, 8 并行加载互相独立的索引/临床/专业大表（各用独立 SqlConnection 避免 MARS/串行 RTT 波动）
            var commonTreeTask = Task.Run(async () =>
            {
                await using var treeConn = new SqlConnection(_connectionString);
                await treeConn.OpenAsync(ct);
                return await LoadTreeDataAsync(treeConn, commonVer.Value.Id);
            }, ct);

            var clinTask = Task.Run(async () =>
            {
                var clinBySub = new Dictionary<string, List<ClinicalCodeRuntime>>(10000, StringComparer.OrdinalIgnoreCase);
                var clinByCat3 = new Dictionary<string, List<ClinicalCodeRuntime>>(2000, StringComparer.OrdinalIgnoreCase);
                var clinByNormName = new Dictionary<string, List<ClinicalCodeRuntime>>(36000, StringComparer.OrdinalIgnoreCase);

                if (clinVer.HasValue)
                {
                    await using var clinConn = new SqlConnection(_connectionString);
                    await clinConn.OpenAsync(ct);
                    var clinRows = await clinConn.QueryAsync<ClinicalRow>(
                        @"SELECT FullDiagnosisCode, PrimaryCode, SecondaryCode, IsDaggerStar, Category3Prefix, SubcategoryPrefix,
                                 DiseaseName, CleanDiseaseName, ExtractedTokensJson
                          FROM dbo.IcdClinicalCode
                          WHERE DatasetVersionId = @VerId AND IsCategoryHeader = 0;",
                        new { VerId = clinVer.Value.Id });

                    foreach (var c in clinRows)
                    {
                        var ev = TestEvidenceExtractor.Extract(c.CleanDiseaseName).Evidences;
                        var rt = new ClinicalCodeRuntime(
                            c.FullDiagnosisCode, c.PrimaryCode, c.SecondaryCode, c.IsDaggerStar,
                            c.Category3Prefix, c.SubcategoryPrefix, c.DiseaseName, c.CleanDiseaseName,
                            DeserializeArray(c.ExtractedTokensJson),
                            ev.Count == 0 ? ImmutableArray<ParsedTestEvidence>.Empty : ev.ToImmutableArray());

                        AddToGroup(clinBySub, rt.SubcategoryPrefix, rt);
                        AddToGroup(clinByCat3, rt.Category3Prefix, rt);

                        var normKey = NormalizeClinicalNameFast(rt.CleanDiseaseName);
                        if (normKey.Length > 0)
                        {
                            AddToGroup(clinByNormName, normKey, rt);
                        }
                    }
                }

                return (
                    Sub: clinBySub.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase),
                    Cat3: clinByCat3.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase),
                    Norm: clinByNormName.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase));
            }, ct);

            var phase2Task = Task.Run(async () =>
            {
                await using var p2Conn = new SqlConnection(_connectionString);
                await p2Conn.OpenAsync(ct);
                var neo = await LoadNeoplasmAsync(p2Conn);
                var morph = await LoadMorphologyAsync(p2Conn);
                var drug = await LoadDrugsAsync(p2Conn);
                var abort = await LoadAbortionAsync(p2Conn);
                return (neo, morph, drug, abort);
            }, ct);

            var extTreeTask = extCauseVer.HasValue
                ? Task.Run(async () =>
                {
                    await using var extConn = new SqlConnection(_connectionString);
                    await extConn.OpenAsync(ct);
                    return (TreeDataBundle?)await LoadTreeDataAsync(extConn, extCauseVer.Value.Id);
                }, ct)
                : Task.FromResult<TreeDataBundle?>(null);

            // 6. 加载规则表（并与默认 V2.1 示范规则融合）
            var rules = new List<ClassificationRuleRuntime>();
            if (ruleVer.HasValue)
            {
                var dbRules = await conn.QueryAsync<ClassificationRuleRuntime>(
                    @"SELECT RuleCode, RuleName, RuleType, TargetCodeExpr, ConditionJson, ActionJson, Priority, SourceCitation
                      FROM dbo.IcdClassificationRule
                      WHERE RuleVersionId = @VerId AND IsActive = 1 AND ReviewStatus = 'Approved'
                      ORDER BY Priority;",
                    new { VerId = ruleVer.Value.Id });
                rules.AddRange(dbRules);
            }

            // 7. 加载数据库医学词典与关系映射（dbo.MedicalTerm / dbo.MedicalTermMapping）
            var termRows = (await conn.QueryAsync<TermRow>(
                @"SELECT CanonicalConceptId, CanonicalName, SurfaceText, TermCategory, SurfaceType, ContextConstraint, Priority
                  FROM dbo.MedicalTerm
                  WHERE DictVersionId = @VerId AND ReviewStatus = 'Approved'
                    AND (EffectiveTo IS NULL OR EffectiveTo >= SYSUTCDATETIME());",
                new { VerId = dictVer.Value.Id })).ToList();

            var mappingRows = (await conn.QueryAsync<TermMappingRow>(
                @"SELECT CanonicalConceptId, MappingType, TargetIndexText, ConfidenceWeight
                  FROM dbo.MedicalTermMapping
                  WHERE DictVersionId = @VerId AND ReviewStatus = 'Approved';",
                new { VerId = dictVer.Value.Id })).ToList();

            var lexiconEntries = termRows
                .Select(t => new MedicalTermRuntime(
                    t.SurfaceText,
                    t.TermCategory,
                    t.CanonicalName,
                    t.CanonicalConceptId,
                    t.Priority,
                    t.ContextConstraint,
                    t.SurfaceType))
                .OrderByDescending(t => t.SurfaceText.Length)
                .ThenByDescending(t => t.Priority)
                .ToImmutableArray();

            var synBuilder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var leadAliasBuilder = new Dictionary<string, List<LeadTermAliasRuntime>>(StringComparer.OrdinalIgnoreCase);
            var compoundBuilder = new Dictionary<string, List<CompoundExpansionRuntime>>(StringComparer.Ordinal);
            var condNodeBuilder = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var stemAliasBuilder = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var m in mappingRows)
            {
                switch (m.MappingType)
                {
                    case "IndexSynonym":
                    {
                        var pair = DefaultMedicalDictionarySeed.DeserializePair(m.TargetIndexText);
                        if (pair is { } p)
                        {
                            synBuilder.TryAdd(p.Source, new List<string>());
                            if (!synBuilder[p.Source].Contains(p.Target, StringComparer.OrdinalIgnoreCase))
                                synBuilder[p.Source].Add(p.Target);
                        }
                        break;
                    }
                    case "LeadTermAlias":
                    {
                        var parts = m.CanonicalConceptId.Split("@@", 2);
                        var key = parts[0];
                        var ctx = parts.Length == 2 ? parts[1] : null;
                        leadAliasBuilder.TryAdd(key, new List<LeadTermAliasRuntime>());
                        leadAliasBuilder[key].Add(new LeadTermAliasRuntime(m.TargetIndexText, m.ConfidenceWeight, ctx));
                        break;
                    }
                    case "CompoundExpand":
                    {
                        var parsed = DefaultMedicalDictionarySeed.DeserializeCompoundRule(m.TargetIndexText, m.ConfidenceWeight);
                        if (parsed is { } pr && !string.IsNullOrWhiteSpace(pr.SourceKey))
                        {
                            compoundBuilder.TryAdd(pr.SourceKey, new List<CompoundExpansionRuntime>());
                            compoundBuilder[pr.SourceKey].Add(pr.Rule);
                        }
                        break;
                    }
                    case "ConditionalNode":
                    {
                        condNodeBuilder.TryAdd(m.CanonicalConceptId, new List<string>());
                        if (!condNodeBuilder[m.CanonicalConceptId].Contains(m.TargetIndexText, StringComparer.Ordinal))
                            condNodeBuilder[m.CanonicalConceptId].Add(m.TargetIndexText);
                        break;
                    }
                    case "PathogenStemAlias":
                    {
                        var pair = DefaultMedicalDictionarySeed.DeserializePair(m.TargetIndexText);
                        if (pair is { } p)
                            stemAliasBuilder[p.Source] = p.Target;
                        break;
                    }
                }
            }

            await Task.WhenAll(commonTreeTask, clinTask, phase2Task, extTreeTask);
            var commonTree = await commonTreeTask;
            var (clinSubFrozen, clinCat3Frozen, clinNormFrozen) = await clinTask;
            var (neoRes, morphRes, drugRes, abortRes) = await phase2Task;
            var (neoVer, neoByRow, neoChildren, neoNames, neoBigrams) = neoRes;
            var (morphVer, morphTerms) = morphRes;
            var (drugVer, drugByRow, drugNames, drugBigrams) = drugRes;
            var (abortVer, abortEntries) = abortRes;
            var extTreeOrNull = await extTreeTask;

            // 从普通索引树（严格限定单树，避免与外部原因表 SourceId 重叠）提取尚未在图谱中解析(Unresolved)的
            // 官方“现译名”单向等价关系（仅 旧译名 → [旧译名, 现译名]），保留已 Resolved 边的完整转引证据链，
            // 并跳过词典库已有手工条目。
            var preexistingSynKeys = new HashSet<string>(synBuilder.Keys, StringComparer.OrdinalIgnoreCase);
            static void AddBiSyn(Dictionary<string, List<string>> map, HashSet<string> existingKeys, string a, string b)
            {
                if (a.Length < 2 || b.Length < 2 || a.Equals(b, StringComparison.OrdinalIgnoreCase) || existingKeys.Contains(a))
                    return;
                if (!map.TryGetValue(a, out var list))
                {
                    list = [a];
                    map[a] = list;
                }
                else if (!list.Contains(a, StringComparer.OrdinalIgnoreCase))
                {
                    list.Insert(0, a);
                }
                if (!list.Contains(b, StringComparer.OrdinalIgnoreCase))
                    list.Add(b);
            }

            foreach (var srcNode in commonTree.NodesBySourceId.Values)
            {
                if (srcNode.Level != 0 || srcNode.RedirectType != RedirectType.CurrentTranslation ||
                    string.IsNullOrWhiteSpace(srcNode.RedirectTargetText))
                    continue;
                // 保留已 Resolved 的 DB 现译名转引边原始证据链（避免「前置血管->血管前置」等已解析边反向抢占主锚点）。
                if (commonTree.RedirectEdgesBySourceId.TryGetValue(srcNode.SourceId, out var srcEdges) &&
                    srcEdges.Any(e => e.RedirectType == RedirectType.CurrentTranslation &&
                                      string.Equals(e.ResolutionStatus, "Resolved", StringComparison.OrdinalIgnoreCase)))
                    continue;
                var srcTerm = srcNode.CleanNameZh.Trim();
                var rawTgt = srcNode.RedirectTargetText.Trim();
                // 剥离尾部附加「，又称 ...」（如「巴德-恰里 - 现译名 巴德-基亚里或巴德-吉亚利，又称 布-加综合征」）
                var alsoIdx = rawTgt.IndexOf("又称", StringComparison.Ordinal);
                if (alsoIdx > 0)
                {
                    var alsoPart = rawTgt[(alsoIdx + 2)..].Trim(' ', '，', ',');
                    if (alsoPart.Length >= 2 && alsoPart.IndexOfAny(['(', '（', '、', ' ']) < 0)
                        AddBiSyn(synBuilder, preexistingSynKeys, alsoPart, srcTerm);
                    rawTgt = rawTgt[..alsoIdx].Trim(' ', '，', ',');
                }
                if (srcTerm.Length < 2 || srcTerm.IndexOfAny([',', '，', '(', '（', '、', ' ']) >= 0)
                    continue;
                if (rawTgt.Contains("，", StringComparison.Ordinal) ||
                    rawTgt.Contains(",", StringComparison.Ordinal))
                    continue;

                // 放行官方译名中的「或」并列形式（如「布-加 -> 巴德-基亚里或巴德-吉亚利」）
                var tgtCandidates = rawTgt.Contains('或')
                    ? rawTgt.Split('或', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [rawTgt];
                foreach (var tc in tgtCandidates)
                {
                    var bracketIdx = tc.IndexOf('[');
                    if (bracketIdx > 0 && tc.EndsWith(']'))
                    {
                        var mainTgt = tc[..bracketIdx].Trim();
                        var aliasTgt = tc[(bracketIdx + 1)..^1].Trim();
                        if (mainTgt.Length >= 2)
                            AddBiSyn(synBuilder, preexistingSynKeys, srcTerm, mainTgt);
                        if (aliasTgt.Length >= 2)
                            AddBiSyn(synBuilder, preexistingSynKeys, srcTerm, aliasTgt);
                    }
                    else if (tc.Length >= 2 && tc.IndexOfAny(['(', '（', '、', ' ']) < 0)
                    {
                        AddBiSyn(synBuilder, preexistingSynKeys, srcTerm, tc);
                    }
                }
            }

            var rulesImm = rules.ToImmutableArray();
            var synFrozen = synBuilder.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase);
            var leadAliasFrozen = leadAliasBuilder.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase);
            var compoundFrozen = compoundBuilder.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.Ordinal);
            var condFrozen = condNodeBuilder.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase);
            var stemFrozen = stemAliasBuilder.ToFrozenDictionary(StringComparer.Ordinal);

            IcdKnowledgeSnapshot? extCauseSnapshot = null;
            if (extCauseVer.HasValue && extTreeOrNull is { } extTree)
            {
                extCauseSnapshot = new IcdKnowledgeSnapshot
                {
                    CommonIndexVersionId = extCauseVer.Value.Id,
                    CommonIndexVersionCode = extCauseVer.Value.VersionCode,
                    ClinicalV2VersionId = clinVer?.Id,
                    ClinicalV2VersionCode = clinVer?.VersionCode ?? "NONE",
                    TermDictVersionCode = dictVer.Value.VersionCode,
                    RuleSetVersionCode = ruleVer?.VersionCode ?? "DEMO-RULES-V1.0",
                    LoadedAtUtc = DateTime.UtcNow,
                    NodesBySourceId = extTree.NodesBySourceId,
                    ChildrenByParentId = extTree.ChildrenByParentId,
                    RootNodesByTerm = extTree.RootNodesByTerm,
                    RedirectEdgesBySourceId = extTree.RedirectEdgesBySourceId,
                    SemanticTagsBySourceId = extTree.SemanticTagsBySourceId,
                    ClinicalBySubcategory = clinSubFrozen,
                    ClinicalByCategory3 = clinCat3Frozen,
                    ClinicalByNormalizedName = clinNormFrozen,
                    ActiveRules = rulesImm,
                    SubtreeModifierTermsByRootId = extTree.SubtreeModifierTermsByRootId,
                    LexiconEntries = lexiconEntries,
                    IndexSynonymsByTerm = synFrozen,
                    LeadTermAliasesByConcept = leadAliasFrozen,
                    CompoundExpansionsByConcept = compoundFrozen,
                    ConditionalNodesByConcept = condFrozen,
                    PathogenStemAliases = stemFrozen,
                    SingleCharDiseaseRoots = extTree.SingleCharDiseaseRoots,
                    BigramToCodedNodeIds = extTree.BigramToCodedNodeIds,
                    CodedNodesForInverted = extTree.CodedNodesForInverted,
                    ParentIdsWithSuspectChild = extTree.ParentIdsWithSuspectChild
                };
            }

            var normalized = BuildNormalizedExpressions(commonTree,
                await conn.QueryAsync<(string Term, string Path, string Source, bool BroaderOnly, string? Note)>(new CommandDefinition(
                    "SELECT Term, EnglishPath, SourceUrl, BroaderOnly, ReviewNote FROM dbo.VerifiedIndexTerm WHERE Enabled=1", cancellationToken: ct)),
                out var broader, out var verifiedExpressions, out var reviewNotes);
            var snapshot = new IcdKnowledgeSnapshot
            {
                CommonIndexVersionId = commonVer.Value.Id,
                CommonIndexVersionCode = commonVer.Value.VersionCode,
                ClinicalV2VersionId = clinVer?.Id,
                ClinicalV2VersionCode = clinVer?.VersionCode ?? "NONE",
                TermDictVersionCode = dictVer.Value.VersionCode,
                RuleSetVersionCode = ruleVer?.VersionCode ?? "DEMO-RULES-V1.0",
                LoadedAtUtc = DateTime.UtcNow,
                NodesBySourceId = commonTree.NodesBySourceId,
                ChildrenByParentId = commonTree.ChildrenByParentId,
                RootNodesByTerm = commonTree.RootNodesByTerm,
                OverlappingTerms = OverlappingIndexTerms.Build(commonTree.NodesBySourceId),
                CodedEndsByRoot = BuildCodedEnds(commonTree),
                // 缺少专项知识表时不推断别名或扩大“其他”的作用范围。
                TissueTerms = await TableExistsAsync(conn, "dbo.VerifiedTissueTerm")
                    ? (await conn.QueryAsync<(string Tissue, string Zh, string En, string Surface)>(new CommandDefinition(
                        "SELECT Tissue, ChineseHead, EnglishHead, Surface FROM dbo.VerifiedTissueTerm WHERE Enabled=1",
                        cancellationToken: ct))).ToFrozenDictionary(t => (t.Tissue, t.Zh, t.En), t => t.Surface)
                    : FrozenDictionary<(string, string, string), string>.Empty,
                OtherScopes = await TableExistsAsync(conn, "dbo.VerifiedOtherScope")
                    ? (await conn.QueryAsync<(string, string, string)>(new CommandDefinition(
                        "SELECT Region, MuscleGroup, Tissue FROM dbo.VerifiedOtherScope WHERE Enabled=1",
                        cancellationToken: ct))).ToFrozenSet()
                    : FrozenSet<(string, string, string)>.Empty,
                LevelComponents = await TableExistsAsync(conn, "dbo.VerifiedLevelComponent")
                    ? (await conn.QueryAsync<(string, string, string)>(new CommandDefinition(
                        "SELECT Region, Part, Tissue FROM dbo.VerifiedLevelComponent WHERE Enabled=1",
                        cancellationToken: ct))).ToFrozenSet()
                    : FrozenSet<(string, string, string)>.Empty,
                // 保留“甲(和乙)(水平)”的组合边界；不从普通修饰词猜测部位。
                ExplicitLevelRegions = commonTree.NodesBySourceId.Values
                    .Where(n => n.DataQualityStatus == "Normal" && n.OriginalNameZh.Contains("水平"))
                    .SelectMany(n => n.OriginalNameZh.Split('，', ' '))
                    .Select(s => s.TrimStart('－', '-', '在').Replace("(", "").Replace(")", ""))
                    .Where(s => s.Length > 2 && s.EndsWith("水平", StringComparison.Ordinal))
                    .Select(s => s[..^2]).ToFrozenSet(StringComparer.Ordinal),
                ExactExpressionNodes = BuildExactExpressions(commonTree),
                NormalizedExpressionNodes = normalized,
                BroaderExpressionNodes = broader,
                VerifiedExpressionNodes = verifiedExpressions,
                TermReviewNotes = reviewNotes,
                RedirectEdgesBySourceId = commonTree.RedirectEdgesBySourceId,
                SemanticTagsBySourceId = commonTree.SemanticTagsBySourceId,
                ClinicalBySubcategory = clinSubFrozen,
                ClinicalByCategory3 = clinCat3Frozen,
                ClinicalByNormalizedName = clinNormFrozen,
                ActiveRules = rulesImm,
                SubtreeModifierTermsByRootId = commonTree.SubtreeModifierTermsByRootId,
                LexiconEntries = lexiconEntries,
                IndexSynonymsByTerm = synFrozen,
                LeadTermAliasesByConcept = leadAliasFrozen,
                CompoundExpansionsByConcept = compoundFrozen,
                ConditionalNodesByConcept = condFrozen,
                PathogenStemAliases = stemFrozen,
                SingleCharDiseaseRoots = commonTree.SingleCharDiseaseRoots,
                BigramToCodedNodeIds = commonTree.BigramToCodedNodeIds,
                CodedNodesForInverted = commonTree.CodedNodesForInverted,
                ParentIdsWithSuspectChild = commonTree.ParentIdsWithSuspectChild,
                NeoplasmVersionCode = neoVer,
                NeoplasmEntriesByRow = neoByRow,
                NeoplasmChildrenByParent = neoChildren,
                NeoplasmNameToRows = neoNames,
                NeoplasmBigramToRows = neoBigrams,
                MorphologyVersionCode = morphVer,
                MorphologyTerms = morphTerms,
                DrugTableVersionCode = drugVer,
                DrugEntriesByRow = drugByRow,
                DrugNameToRows = drugNames,
                DrugBigramToRows = drugBigrams,
                AbortionVersionCode = abortVer,
                AbortionEntries = abortEntries,
                ExternalCauseVersionCode = extCauseVer?.VersionCode ?? "NONE",
                ExternalCauseSnapshot = extCauseSnapshot
            };

            Interlocked.Exchange(ref _current, snapshot);
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private static readonly System.Buffers.SearchValues<char> PunctuationCharsToNormalize =
        System.Buffers.SearchValues.Create("（）［］，；＋－");

    private static string NormalizeClinicalNameFast(string? cleanName)
    {
        if (string.IsNullOrWhiteSpace(cleanName))
            return string.Empty;

        var needsNormalize = char.IsWhiteSpace(cleanName[0]) ||
                             char.IsWhiteSpace(cleanName[^1]) ||
                             cleanName.AsSpan().IndexOfAny(PunctuationCharsToNormalize) >= 0;
        return needsNormalize
            ? TestEvidenceExtractor.NormalizePunctuation(cleanName)
            : cleanName;
    }

    private static ImmutableArray<string> DeserializeArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ImmutableArray<string>.Empty;
        var span = json.AsSpan().Trim();
        if (span.Length <= 2 || span.SequenceEqual("[]")) return ImmutableArray<string>.Empty;
        var arr = JsonSerializer.Deserialize<ImmutableArray<string>>(span);
        return arr.IsDefaultOrEmpty ? ImmutableArray<string>.Empty : arr;
    }

    private static void RegisterRootTermSegments(
        Dictionary<string, List<IndexNodeRuntime>> dict,
        string? rawText,
        IndexNodeRuntime node)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return;
        AddRootKey(dict, rawText, node);

        var commaSegs = IndexTermSplitter.SplitCommaSegments(rawText);
        if (commaSegs.Length == 0) return;

        var head = commaSegs[0];
        var hasEnumerationComma = head.Contains('、');
        foreach (var sub in head.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddRootKey(dict, sub, node);
            // 仅安全拆分不含顿号、恰好含 1 个「或」、两段均 ≥4 字且共享 ≥2 字同尾词干的同构并列根词
            // （如「肌红蛋白尿或肌球蛋白尿」），杜绝「记忆障碍、缺乏或丧失」「施莫尔病或结节」「由于或与...」等残片污染。
            if (!hasEnumerationComma &&
                sub.IndexOf('或') is var orPos && orPos > 0 && orPos == sub.LastIndexOf('或') &&
                !sub.Contains(' ') && !sub.Contains('，') && !sub.Contains(','))
            {
                var left = sub[..orPos].Trim();
                var right = sub[(orPos + 1)..].Trim();
                if (left.Length >= 4 && right.Length >= 4 &&
                    left[^2..] == right[^2..] &&
                    !left.Contains("由于", StringComparison.Ordinal) &&
                    !right.Contains("由于", StringComparison.Ordinal))
                {
                    AddRootKey(dict, left, node);
                    AddRootKey(dict, right, node);
                }
            }
        }

        for (var i = 1; i < commaSegs.Length; i++)
        {
            var seg = commaSegs[i];
            var allowSegment = !node.IsLeaf
                ? !IndexTermSplitter.IsExplicitQualifierSegment(seg)
                : IndexTermSplitter.IsSynonymCommaSegment(head, seg);
            if (allowSegment)
            {
                foreach (var sub in seg.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    AddRootKey(dict, sub, node);
            }
        }
    }

    private static void AddRootKey(Dictionary<string, List<IndexNodeRuntime>> dict, string key, IndexNodeRuntime node)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var k = key.Trim();
        AddToGroup(dict, k, node);
    }

    // 同一分组只创建一次列表，避免每条临床记录和索引子节点都分配临时空列表。
    private static void AddToGroup<TKey, TValue>(Dictionary<TKey, List<TValue>> groups, TKey key, TValue value)
        where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var group))
            groups.Add(key, group = []);
        group.Add(value);
    }

    private static readonly HashSet<string> SubtreeStopWords = new(StringComparer.Ordinal)
    {
        "引起", "所致", "伴发", "合并", "并发", "伴有", "由于", "特指的", "未特指", "未提及",
        "其他的", "其他", "一般的", "原发性", "继发性", "所有的", "上述的"
    };

    private static readonly HashSet<string> SingleCharAnatomicalSites = new(StringComparer.Ordinal)
    {
        "鼻", "眼", "耳", "喉", "咽", "肺", "心", "肝", "胃", "肠", "肾", "脑", "脾", "胰", "胆",
        "骨", "唇", "舌", "牙", "颈", "胸", "腹", "背", "腰", "手", "足", "指", "趾", "阴", "肛"
    };

    private static FrozenDictionary<int, FrozenSet<string>> BuildSubtreeModifierTerms(
        Dictionary<int, IndexNodeRuntime> nodesDict,
        Dictionary<int, List<IndexNodeRuntime>> childrenBuilder,
        FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>> tagDict)
    {
        var result = new Dictionary<int, FrozenSet<string>>(8192);

        foreach (var root in nodesDict.Values)
        {
            if (root.Level != 0 || !childrenBuilder.TryGetValue(root.SourceId, out var rootChildren) || rootChildren.Count == 0)
                continue;

            var terms = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<int> { root.SourceId };
            var queue = new Queue<IndexNodeRuntime>();
            foreach (var ch in rootChildren) queue.Enqueue(ch);

            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                if (!visited.Add(node.SourceId)) continue;

                var skipSelfTerms = node.NodeType == IndexNodeType.RelationConnector
                    || (tagDict.TryGetValue(node.SourceId, out var tags) && tags.Any(t => t.TagCategory == "TestConstraint"));

                if (!skipSelfTerms)
                {
                    AddCandidateTerms(terms, node.CleanNameZh);
                    foreach (var syn in node.BracketSynonyms) AddCandidateTerms(terms, syn);
                    foreach (var mod in node.NonEssentialModifiers) AddCandidateTerms(terms, mod);
                    if (!node.ExpandedVariants.IsDefaultOrEmpty)
                    {
                        foreach (var v in node.ExpandedVariants) AddCandidateTerms(terms, v);
                    }
                }

                if (childrenBuilder.TryGetValue(node.SourceId, out var subChildren))
                {
                    foreach (var sc in subChildren) queue.Enqueue(sc);
                }
            }

            if (terms.Count > 0)
                result[root.SourceId] = terms.ToFrozenSet(StringComparer.Ordinal);
        }

        return result.ToFrozenDictionary();
    }

    private static void AddCandidateTerms(HashSet<string> target, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;

        void TryAdd(string token)
        {
            var t = token.Trim();
            if (t.Length == 1)
            {
                if (SingleCharAnatomicalSites.Contains(t)) target.Add(t);
                return;
            }
            if (t.Length is < 2 or > 12) return;
            if (SubtreeStopWords.Contains(t)) return;
            if (t.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '+' or '-' or '、' or '，' or '；' or '（' or '）'))
                return;
            target.Add(t);
        }

        TryAdd(raw);
        foreach (var seg in IndexTermSplitter.ExpandSegmentsWithSharedPrefix(raw))
            TryAdd(seg);
    }

    private static readonly HashSet<string> NonDiseaseSingleCharRoots = new(StringComparer.Ordinal)
    {
        "单", "高", "低", "冷", "慢", "弱", "短", "黑", "蓝", "人", "副", "大", "小", "多", "少",
        "长", "宽", "硬", "软", "干", "湿", "左", "右", "上", "下", "前", "后", "内", "外", "中",
        "原", "继", "急", "新", "旧", "老", "轻", "重", "假", "真", "双", "全", "半", "异", "无",
        "非", "未", "不", "有", "伴", "病"
    };

    private static FrozenSet<string> BuildSingleCharDiseaseRoots(
        Dictionary<int, IndexNodeRuntime> nodesDict,
        Dictionary<int, List<IndexNodeRuntime>> childrenBuilder)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodesDict.Values)
        {
            if (node.Level != 0) continue;
            var segs = IndexTermSplitter.SplitCommaSegments(node.CleanNameZh);
            if (segs.Length == 0) continue;
            var head = segs[0];
            if (head.Length != 1) continue;
            var ch = head[0];
            if (ch < '\u4e00' || ch > '\u9fff') continue;
            if (NonDiseaseSingleCharRoots.Contains(head)) continue;

            if (childrenBuilder.TryGetValue(node.SourceId, out var children) && children.Count >= 5)
            {
                set.Add(head);
            }
        }
        return set.ToFrozenSet(StringComparer.Ordinal);
    }

    private static (FrozenDictionary<string, ImmutableArray<int>> BigramMap, FrozenDictionary<int, InvertedIndexNodeEntry> CodedNodes)
        BuildCodedNodeInvertedIndex(Dictionary<int, IndexNodeRuntime> nodesDict)
    {
        var codedNodes = new Dictionary<int, InvertedIndexNodeEntry>(24000);
        var tempBigram = new Dictionary<string, List<int>>(32000, StringComparer.Ordinal);
        var pathParts = new List<string>(8);
        var hanChars = new HashSet<char>();
        var bigramsInNode = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in nodesDict.Values)
        {
            if (node.Codes.IsDefaultOrEmpty ||
                node.NodeType == IndexNodeType.RedirectOnly ||
                node.DataQualityStatus == "Blocked")
            {
                continue;
            }

            pathParts.Clear();
            var cur = node;
            var rootClean = node.CleanNameZh;
            var guard = 0;
            hanChars.Clear();
            while (cur is not null && guard++ < 12)
            {
                if (cur.Level == 0) rootClean = cur.CleanNameZh;
                if (cur.NodeType != IndexNodeType.RelationConnector &&
                    cur.CleanNameZh is not ("特指的" or "其他特指的" or "其他的" or "未特指"))
                {
                    pathParts.Add(cur.CleanNameZh);
                    if (!cur.ExpandedVariants.IsDefaultOrEmpty)
                    {
                        foreach (var v in cur.ExpandedVariants) pathParts.Add(v);
                    }
                    // 分母仅统计主名与基础括号变体，防止新增“单字基词干连续并列括号”可选变体（如 肌(腱)(筋膜) -> 肌筋膜）
                    // 稀释整棵祖先子树所有子节点的 pathPrec 精确率。
                    foreach (var ch in cur.CleanNameZh)
                    {
                        if (ch >= '\u4e00' && ch <= '\u9fff')
                            hanChars.Add(ch);
                    }
                    if (!cur.ExpandedVariants.IsDefaultOrEmpty)
                    {
                        var baseVariants = cur.Level >= 1
                            ? IndexTermSplitter.BuildBracketExpandedVariants(cur.OriginalNameZh, cur.CleanNameZh, allowChainedSingleCharStem: false)
                            : cur.ExpandedVariants;
                        foreach (var v in baseVariants)
                        {
                            foreach (var ch in v)
                            {
                                if (ch >= '\u4e00' && ch <= '\u9fff')
                                    hanChars.Add(ch);
                            }
                        }
                    }
                }
                if (cur.ParentSourceId == 0) break;
                nodesDict.TryGetValue(cur.ParentSourceId, out cur);
            }

            pathParts.Reverse();
            var cleanPathText = string.Join(" ", pathParts);

            if (hanChars.Count < 2) continue;

            codedNodes[node.SourceId] = new InvertedIndexNodeEntry(
                node.SourceId,
                node.Level,
                cleanPathText,
                hanChars.ToImmutableArray(),
                rootClean);

            bigramsInNode.Clear();
            foreach (var p in pathParts)
            {
                var prevHan = '\0';
                foreach (var ch in p)
                {
                    if (ch >= '\u4e00' && ch <= '\u9fff')
                    {
                        if (prevHan != '\0')
                        {
                            var bg = string.Create(2, (prevHan, ch), (span, pair) =>
                            {
                                span[0] = pair.prevHan;
                                span[1] = pair.ch;
                            });
                            bigramsInNode.Add(bg);
                        }
                        prevHan = ch;
                    }
                    else if (ch is '-' or '－' or '·')
                    {
                        // 保留音译人名连字符两侧汉字的跨字 2-gram（如 沃-弗 -> 沃弗）
                    }
                    else
                    {
                        prevHan = '\0';
                    }
                }
            }

            foreach (var bg in bigramsInNode)
            {
                if (!tempBigram.TryGetValue(bg, out var list))
                {
                    list = new List<int>(8);
                    tempBigram[bg] = list;
                }
                list.Add(node.SourceId);
            }
        }

        // 过滤超高频停用 2-gram（文档频率 > 800 区分度极低）
        var pruned = new Dictionary<string, ImmutableArray<int>>(tempBigram.Count, StringComparer.Ordinal);
        foreach (var (bg, list) in tempBigram)
        {
            if (list.Count is >= 1 and <= 800)
                pruned[bg] = list.ToImmutableArray();
        }

        return (pruned.ToFrozenDictionary(StringComparer.Ordinal), codedNodes.ToFrozenDictionary());
    }

    private sealed class NodeRow
    {
        public int SourceId { get; init; }
        public int ParentSourceId { get; init; }
        public int Level { get; init; }
        public string OriginalNameZh { get; init; } = string.Empty;
        public string? OriginalNameEn { get; init; }
        public string CleanNameZh { get; init; } = string.Empty;
        public string? CleanNameEn { get; init; }
        public string? NonEssentialModifiersJson { get; init; }
        public string? BracketSynonymsJson { get; init; }
        public string? RawCode { get; init; }
        public byte NodeType { get; init; }
        public byte RedirectType { get; init; }
        public string? RedirectTargetText { get; init; }
        public bool HasNec { get; init; }
        public bool HasNos { get; init; }
        public bool IsLeaf { get; init; }
        public string DataQualityStatus { get; init; } = "Normal";
    }

    private sealed class CodeRow
    {
        public int SourceId { get; init; }
        public int GroupNo { get; init; }
        public string RawGroupCode { get; init; } = string.Empty;
        public byte CodeForm { get; init; }
        public string PrimaryCode { get; init; } = string.Empty;
        public string? SecondaryCode { get; init; }
        public string Category3Prefix { get; init; } = string.Empty;
        public string SubcategoryPrefix { get; init; } = string.Empty;
        public bool IsIncomplete { get; init; }
    }

    private sealed class RedirectRow
    {
        public long Id { get; init; }
        public int SourceId { get; init; }
        public byte RedirectType { get; init; }
        public string RawTargetText { get; init; } = string.Empty;
        public string? TargetPathTokensJson { get; init; }
        public string TargetKind { get; init; } = string.Empty;
        public int? TargetSourceId { get; init; }
        public string? TargetExternalTable { get; init; }
        public string ResolutionStatus { get; init; } = string.Empty;
        public string ReviewStatus { get; init; } = string.Empty;
    }

    private sealed class TagRow
    {
        public int SourceId { get; init; }
        public string TagCategory { get; init; } = string.Empty;
        public string TagValue { get; init; } = string.Empty;
        public string EvidenceText { get; init; } = string.Empty;
    }

    private sealed class ClinicalRow
    {
        public string FullDiagnosisCode { get; init; } = string.Empty;
        public string PrimaryCode { get; init; } = string.Empty;
        public string? SecondaryCode { get; init; }
        public bool IsDaggerStar { get; init; }
        public string Category3Prefix { get; init; } = string.Empty;
        public string SubcategoryPrefix { get; init; } = string.Empty;
        public string DiseaseName { get; init; } = string.Empty;
        public string CleanDiseaseName { get; init; } = string.Empty;
        public string? ExtractedTokensJson { get; init; }
    }

    private sealed class TermRow
    {
        public string CanonicalConceptId { get; init; } = string.Empty;
        public string CanonicalName { get; init; } = string.Empty;
        public string SurfaceText { get; init; } = string.Empty;
        public string TermCategory { get; init; } = string.Empty;
        public string SurfaceType { get; init; } = string.Empty;
        public string? ContextConstraint { get; init; }
        public int Priority { get; init; }
    }

    private sealed class TermMappingRow
    {
        public string CanonicalConceptId { get; init; } = string.Empty;
        public string MappingType { get; init; } = string.Empty;
        public string TargetIndexText { get; init; } = string.Empty;
        public decimal ConfidenceWeight { get; init; }
    }

    // R6.5 从带码根和直接父子边生成规范语序。多种原码对应同一表述时不自动选择。
    private static FrozenDictionary<string, int> BuildNormalizedExpressions(TreeDataBundle tree, IEnumerable<(string Term, string Path, string Source, bool BroaderOnly, string? Note)> terms, out FrozenDictionary<string, int> broader,
        out FrozenDictionary<string, int> verifiedExpressions, out FrozenDictionary<string, string> reviewNotes)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(string phrase, IndexNodeRuntime node)
        {
            var key = IndexExpression.Normalize(phrase);
            if (key.Length < 2) return;
            if (!map.TryGetValue(key, out var previous)) map.Add(key, node.SourceId);
            else if (previous != 0)
                map[key] = tree.NodesBySourceId[previous].RawCode == node.RawCode ? Math.Min(previous, node.SourceId) : 0;
        }

        // 保留原始限定和括注。多个不同来源节点指向同一名称时不自动选择。
        var whole = new Dictionary<string, int>(StringComparer.Ordinal);
        void AddWhole(string text, IndexNodeRuntime node)
        {
            if (!whole.TryAdd(text, node.SourceId) && whole[text] != node.SourceId)
                whole[text] = 0;
        }

        var verified = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var specified = new List<(string Head, IndexNodeRuntime Leaf)>();
        var general = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var limited = new Dictionary<string, int>(StringComparer.Ordinal);
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (term, path, source, broaderOnly, note) in terms)
        {
            if (term.Trim().Length < 2 || path.Split('>').Any(string.IsNullOrWhiteSpace) ||
                !Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("术语条目缺少名称、路径或来源");
            var table = broaderOnly ? general : verified;
            if (!table.TryGetValue(path, out var names)) table[path] = names = [];
            // 和解析器保持全半角逗号一致，不删除限定文字。
            var name = term.Replace('，', ',');
            names.Add(name);
            if (!string.IsNullOrWhiteSpace(note) && !notes.TryAdd(name, note.Trim()) && notes[name] != note.Trim())
                throw new InvalidDataException($"术语复核提示冲突：{name}");
        }
        static string English(IndexNodeRuntime node)
        {
            var value = node.OriginalNameEn?.Trim().TrimStart('－', '-').Trim() ?? "";
            if (!string.IsNullOrEmpty(node.RawCode) && value.EndsWith(" " + node.RawCode, StringComparison.Ordinal))
                value = value[..^node.RawCode.Length].TrimEnd();
            return value;
        }
        foreach (var leaf in tree.NodesBySourceId.Values)
        {
            if (leaf.Level < 0 || leaf.DataQualityStatus != "Normal" || leaf.NodeType == IndexNodeType.RedirectOnly ||
                leaf.Codes.IsDefaultOrEmpty || leaf.Codes.Any(c => c.IsIncomplete)) continue;
            // 层级严格递减，断链、转引和空译名均不能跳过。
            var current = leaf;
            var key = English(current);
            while (current.Level > 0 && key.Length > 0)
            {
                if (!tree.NodesBySourceId.TryGetValue(current.ParentSourceId, out var parentNode) ||
                    parentNode.Level != current.Level - 1 || parentNode.DataQualityStatus != "Normal" ||
                    parentNode.NodeType == IndexNodeType.RedirectOnly || English(parentNode).Length == 0) break;
                key = English(parentNode) + ">" + key;
                current = parentNode;
            }
            if (current.Level != 0) continue;
            // 同一上位词若指向多个节点，保留歧义并拒绝回查。
            if (general.TryGetValue(key, out var narrower))
                foreach (var term in narrower)
                    if (!limited.TryAdd(term, leaf.SourceId)) limited[term] = 0;
            if (verified.TryGetValue(key, out var names))
                foreach (var name in names) AddWhole(name, leaf);
            // 只收集显式特指子边。父节点未独立核准或存在歧义时不生成派生表达。
            if (leaf.Level > 0 && English(leaf) is "specified NEC" or "specified type NEC" &&
                verified.TryGetValue(key[..key.LastIndexOf('>')], out var heads))
                foreach (var head in heads) specified.Add((head, leaf));
        }

        // 同一根的所有直接子节点共用一次分词，根本身可以没有完整编码。
        foreach (var parent in tree.NodesBySourceId.Values)
        {
            if (parent.Level != 0 || parent.DataQualityStatus != "Normal") continue;
            if (parent.NodeType != IndexNodeType.RedirectOnly && !parent.Codes.IsDefaultOrEmpty &&
                !parent.Codes.Any(c => c.IsIncomplete))
            {
                Add(parent.CleanNameZh, parent);
                // 从中英文同一带码根提取人名，必须有明确的英文所有格及对应名称类型。
                // 不猜测音译，不从临床评测表反查。不同原码共用同一英文键时由 Add 剔除。
                var english = parent.OriginalNameEn?.Replace('’', '\'');
                if (english?.Split("'s ", 2) is [var person, var kind] &&
                    person.Length >= 3 && char.IsAsciiLetterUpper(person[0]) &&
                    person.All(c => char.IsAsciiLetter(c) || c == '-'))
                {
                    var title = kind.Split(' ', 2)[0];
                    if (title == "disease" && parent.CleanNameZh.Contains('病')) Add(person + "病", parent);
                    if (title == "syndrome" && parent.CleanNameZh.Contains("综合征", StringComparison.Ordinal))
                        Add(person + "综合征", parent);
                }
                // 部位的全称已列在括号内时，可展开根词末尾的简称，保留前面的性质词。
                var name = parent.CleanNameZh;
                // 只有同一带码根显式并列的完整名称才可拆开。共享起始部位，排除仅有后缀的短项。
                if (!parent.HasNec && name.Split('或') is [var leftName, var rightName] &&
                    leftName.Length >= 2 && rightName.Length >= 2 && leftName[0] == rightName[0] &&
                    leftName.All(char.IsLetter) && rightName.All(char.IsLetter))
                {
                    Add(leftName, parent);
                    Add(rightName, parent);
                }
                // 毛发类根仅展开同节点明确列出的部位，保留颜色或形态。
                if (name.Length == 2 && name.EndsWith('发'))
                    foreach (var hair in parent.NonEssentialModifiers)
                        if (hair is "眉毛" or "睫毛" or "头发" or "体毛") Add(name[0] + hair, parent);
                // 指趾同列的方括号是字位替换。并列两项可交换顺序，但不得省略任何一项。
                if (parent.OriginalNameZh.Contains("指[趾]", StringComparison.Ordinal) &&
                    name.Count(c => c == '指') == parent.BracketSynonyms.Count(s => s == "趾"))
                {
                    var alternate = name.Replace('指', '趾');
                    Add(alternate, parent);
                    if (alternate.Split('和') is [var left, var right] && left.EndsWith('趾') && right.EndsWith('趾'))
                        Add(right + "和" + left, parent);
                }
                foreach (var site in parent.NonEssentialModifiers)
                    if (site.Length == 2 && site[0] is '双' or '左' or '右' && "眼耳手足".Contains(site[1]))
                        Add(name + "," + site, parent);
                // 牙合为合字展开形式。只从根自身的括注派生，程度词也必须明确列在同一节点。
                if (name.Length == 1 && parent.NonEssentialModifiers.Contains("牙合"))
                {
                    Add(name + "咬合", parent);
                    foreach (var degree in parent.NonEssentialModifiers)
                        if (degree is "深" or "浅" or "过度") Add(degree + name + "合", parent);
                        else if (degree is "前" or "后") Add(degree + "牙" + name + "合", parent);
                }
                if (name.Length >= 2 && name.All(char.IsLetter))
                    foreach (var modifier in parent.NonEssentialModifiers)
                        if (modifier.Length == 2 && modifier[0] is '上' or '下' or '左' or '右' && modifier[1] == name[^1])
                            Add(name[..^1] + modifier, parent);
            }
            if (!tree.ChildrenByParentId.TryGetValue(parent.SourceId, out var children)) continue;
            var root = parent.CleanNameZh.Split(" - ", 2)[0];
            // 只修复清洗后残留的孤立尾括号，原始路径保留供复核。
            if (root.EndsWith(" )", StringComparison.Ordinal) && !root.Contains('('))
                root = root[..^2].TrimEnd();
            foreach (var head in root.Split('，', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                // 仅采用快照中确实指向该根的分词，不能把倒装限定词当独立根。
                if (head != root && (!tree.RootNodesByTerm.TryGetValue(head, out var hits) ||
                    !hits.Any(hit => hit.SourceId == parent.SourceId))) continue;
                foreach (var node in children)
                {
                    // 先天属性必须来自真实子分支或同节点括注。无器官表示缺失，不能改成否定整句。
                    if (node.Level == 1 && node.DataQualityStatus == "Normal" && node.NodeType != IndexNodeType.RedirectOnly &&
                        node.CleanNameZh.Length > 0 && !node.HasNec &&
                        tree.ChildrenByParentId.TryGetValue(node.SourceId, out var conditions))
                        foreach (var condition in conditions)
                        {
                            if (condition.CleanNameZh != "先天性" || condition.DataQualityStatus != "Normal" ||
                                condition.NodeType == IndexNodeType.RedirectOnly || condition.Codes.IsDefaultOrEmpty ||
                                condition.Codes.Any(c => c.IsIncomplete)) continue;
                            Add("先天性" + head + node.CleanNameZh, condition);
                            if (head == "缺失") Add("先天性无" + node.CleanNameZh, condition);
                            if (head == "扁平") Add("先天性平" + node.CleanNameZh, condition);
                        }
                    if (node.Level != 1 || node.DataQualityStatus != "Normal" || node.NodeType == IndexNodeType.RedirectOnly ||
                        node.Codes.IsDefaultOrEmpty || node.Codes.Any(c => c.IsIncomplete)) continue;
                    if (head == "缺失" && node.NonEssentialModifiers.Contains("先天性"))
                        Add("先天缺" + node.CleanNameZh, node);
                    // 同一解剖名称的合字和简称，异码冲突由 Add 统一剔除。
                    if (node.CleanNameZh == "脚趾") Add(head + "趾", node);
                    if (node.CleanNameZh == "踇趾") Add(head + "足母趾", node);
                    if (head.Length == 2 && head.EndsWith('状') && node.CleanNameZh.Length == 1 &&
                        "鼻耳眼口唇舌牙手足指趾胸背".Contains(node.CleanNameZh[0]))
                        Add(head[..1] + node.CleanNameZh, node);
                    Add(head + node.CleanNameZh, node);
                    Add(node.CleanNameZh + head, node);
                    // 逗号倒装必须保留先天限定。部位异体字只在完整缺失路径中展开。
                    if (head == "缺失" && node.CleanNameZh.Split('，') is [var location, "先天性"])
                        Add("先天性无" + location.Replace("耳廓", "耳郭"), node);
                    if (head == "副" && node.CleanNameZh.Length == 1 && node.NonEssentialModifiers.Contains("廓"))
                        Add(head + node.CleanNameZh + "郭", node);
                    // 疾病词尾仅在原文属性和部位同时命中同一分支时互换。
                    if (head.Length >= 3 && head.EndsWith('病') && node.CleanNameZh.Length >= 2)
                        foreach (var attribute in node.NonEssentialModifiers)
                            if (attribute is "遗传性" or "先天性" or "后天性")
                                Add(attribute + node.CleanNameZh + head[..^1] + "症", node);
                    // 仅在带有真实 NEC 叶时允许属性词尾省略，完整保留“其他特指的”。
                    if (head.Length >= 3 && head.EndsWith('性') && node.CleanNameZh.Length >= 2 &&
                        tree.ChildrenByParentId.TryGetValue(node.SourceId, out var qualifiers))
                        foreach (var qualifier in qualifiers)
                            if (qualifier.HasNec && qualifier.CleanNameZh == "特指的" &&
                                qualifier.DataQualityStatus == "Normal" && qualifier.NodeType != IndexNodeType.RedirectOnly &&
                                !qualifier.Codes.IsDefaultOrEmpty && qualifier.Codes.All(c => !c.IsIncomplete))
                                Add(head[..^1] + node.CleanNameZh + ",其他特指的", qualifier);
                    // 仅对直接子项展开年龄属格及部位简称，保留完整性质词。
                    if (head.EndsWith("儿的", StringComparison.Ordinal))
                        Add(head[..^1] + node.CleanNameZh, node);
                    if (head.Length >= 2 && node.CleanNameZh is [var organ, '部'] && "头颈胸腹腰背手足".Contains(organ))
                        Add(organ + head, node);
                    // 同一别名可能分属不同层级。只收录根下直接别名与其限定词组成的完整短语，
                    // 不允许把更深路径中的必要前提省略。异码冲突仍由 Add 剔除。
                    foreach (var alias in node.BracketSynonyms)
                    {
                        if (alias.Length < 2) continue;
                        if (parent.RawCode == node.RawCode)
                            foreach (var modifier in parent.NonEssentialModifiers)
                                if (modifier.Length >= 2 && modifier.All(char.IsLetter) &&
                                    !modifier.StartsWith('另') && !modifier.StartsWith('见'))
                                    Add(modifier + alias, node);
                        if (!tree.ChildrenByParentId.TryGetValue(node.SourceId, out var details)) continue;
                        foreach (var detail in details)
                            if (detail.CleanNameZh.Length >= 2 && !detail.HasNec && detail.DataQualityStatus == "Normal" &&
                                !detail.Codes.IsDefaultOrEmpty && detail.Codes.All(c => !c.IsIncomplete) &&
                                detail.NodeType != IndexNodeType.RedirectOnly)
                                Add(detail.CleanNameZh + alias, detail);
                    }
                    // 根名含曾译名说明时，只拆分子节点明确并列的名称类型。
                    if (parent.CleanNameZh.Contains("曾译名", StringComparison.Ordinal) &&
                        node.CleanNameZh.Split('或') is [var first, var second] &&
                        first is "病" or "综合征" && second is "病" or "综合征")
                    {
                        Add(head + first, node);
                        Add(head + second, node);
                    }
                    // 感知类短语可省略“觉”，必须有独立单字感官分支，且根本身带码。
                    if (head.Length == 2 && head.EndsWith('觉') && !parent.Codes.IsDefaultOrEmpty &&
                        node.CleanNameZh is "听" or "视" or "触" or "味" or "嗅")
                        Add(head[..1] + node.CleanNameZh, node);
                    // 单字分支可带一个可选的单字后缀，限定为原文中紧邻的括注。
                    if (node.CleanNameZh.Length == 1 && node.NonEssentialModifiers is [var suffix] &&
                        suffix.Length == 1 && node.OriginalNameZh.TrimStart('－', '-').StartsWith(
                            node.CleanNameZh + "(" + suffix + ")", StringComparison.Ordinal))
                        Add(node.CleanNameZh + suffix + head, node);
                }
            }
        }
        // 先固定独立核准、未与上位关系或普通索引冲突的名称，避免派生词继续派生。
        // 带独立排除条件的术语不得派生成无提示的组合词。
        reviewNotes = notes.ToFrozenDictionary(StringComparer.Ordinal);
        var eligible = whole.Where(p => p.Value != 0 && !notes.ContainsKey(p.Key) && !limited.ContainsKey(p.Key) &&
            (!map.TryGetValue(IndexExpression.Normalize(p.Key), out var other) ||
             other != 0 && tree.NodesBySourceId[other].RawCode == tree.NodesBySourceId[p.Value].RawCode))
            .ToDictionary(StringComparer.Ordinal);
        // 并列英文入口可能只有一个中文译名，禁止据共用节点合成同义括注。
        foreach (var group in eligible.Where(p => !English(tree.NodesBySourceId[p.Value]).Contains(',')).GroupBy(p => p.Value))
            foreach (var name in group)
                foreach (var alias in group)
                    if (name.Key != alias.Key)
                        AddWhole($"{name.Key}[{alias.Key}]", tree.NodesBySourceId[group.Key]);
        foreach (var (head, leaf) in specified)
            if (eligible.TryGetValue(head, out var parentId) && parentId == leaf.ParentSourceId)
            {
                AddWhole(head + ",其他特指的", leaf);
                AddWhole("其他特指的" + head, leaf);
            }

        // 仅为独立核准的单组尾括注补成对转义写法，不拆出别名，不递归扩展。
        foreach (var (name, id) in eligible)
        {
            var start = name.IndexOf('[');
            if (start > 0 && start < name.Length - 2 && name.EndsWith(']') &&
                name.LastIndexOf('[') == start && name.IndexOf(']') == name.Length - 1 && !name.Contains('\\'))
                AddWhole(name.Insert(name.Length - 1, "\\").Insert(start, "\\"), tree.NodesBySourceId[id]);
        }

        // 异码冲突双向拒配。已由独立索引规则生成的同码规范词保留原有行为。
        foreach (var (text, id) in whole)
        {
            var norm = IndexExpression.Normalize(text);
            if (map.TryGetValue(norm, out var other) && (id == 0 || other == 0 ||
                tree.NodesBySourceId[id].RawCode != tree.NodesBySourceId[other].RawCode))
                map[norm] = 0;
        }
        verifiedExpressions = whole.Where(p => p.Value != 0 && !limited.ContainsKey(p.Key) &&
                map.GetValueOrDefault(IndexExpression.Normalize(p.Key), -1) != 0)
            .ToFrozenDictionary(StringComparer.Ordinal);
        broader = limited.Where(p => p.Value != 0 && !whole.ContainsKey(p.Key) && !map.ContainsKey(IndexExpression.Normalize(p.Key)))
            .ToFrozenDictionary(StringComparer.Ordinal);
        return map.Where(p => p.Value != 0).ToFrozenDictionary(StringComparer.Ordinal);
    }

    // 按主导词隔离末级倒排。断链、环和层级跳跃均不入表，运行时仍须逐层核实限定。
    private static FrozenDictionary<(int, char), ImmutableArray<int>> BuildCodedEnds(TreeDataBundle tree)
    {
        var groups = new Dictionary<(int, char), List<int>>();
        foreach (var end in tree.NodesBySourceId.Values)
        {
            if (end.Level < 1 || end.CleanNameZh.Length == 0 ||
                end.Codes is not [{ CodeForm: IcdCodeForm.Single, IsIncomplete: false }]) continue;
            var root = end;
            while (root.Level > 0 && tree.NodesBySourceId.TryGetValue(root.ParentSourceId, out var parent)
                   && parent.Level == root.Level - 1)
                root = parent;
            if (root.Level != 0 || root.ParentSourceId != 0) continue;
            var key = (root.SourceId, end.CleanNameZh[0]);
            if (!groups.TryGetValue(key, out var ids)) groups[key] = ids = [];
            ids.Add(end.SourceId);
        }
        return groups.ToFrozenDictionary(p => p.Key, p => p.Value.Order().ToImmutableArray());
    }

    // R6.4 仅从真实索引构建别名、倒装和短路径，避免对每次请求遍历全库。
    private static FrozenDictionary<string, int> BuildExactExpressions(TreeDataBundle tree)
    {
        var nodes = tree.NodesBySourceId;
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(string text, IndexNodeRuntime node)
        {
            if (map.TryGetValue(text, out var id))
            {
                if (id == 0 || nodes[id].RawCode != node.RawCode) map[text] = 0;
                else map[text] = Math.Min(id, node.SourceId);
            }
            else map[text] = node.SourceId;
        }

        foreach (var node in nodes.Values)
        {
            // 独立的“又称”说明行没有编码，必须回到同名的有编码根。仅接受完整别名。
            if (node.Level == 0 && node.DataQualityStatus == "Normal" &&
                node.CleanNameZh.Split(" - 又称 ", 2) is [var canonical, var alternate] &&
                alternate.Length >= 2 && tree.RootNodesByTerm.TryGetValue(canonical, out var targets))
            {
                foreach (var target in targets)
                    if (target.CleanNameZh == canonical && !target.Codes.IsDefaultOrEmpty &&
                        target.NodeType != IndexNodeType.RedirectOnly && target.Codes.All(c => !c.IsIncomplete))
                        Add(alternate, target);
            }
            if (node.Codes.IsDefaultOrEmpty || node.NodeType == IndexNodeType.RedirectOnly ||
                node.DataQualityStatus != "Normal" || node.Codes.Any(c => c.IsIncomplete)) continue;
            var word = node.CleanNameZh;
            if (node.Level == 0 && word.Length == 1) Add(word, node);
            foreach (var alias in node.BracketSynonyms)
                if (alias.Length >= 2) Add(alias, node);
            var comma = word.IndexOf('，');
            if (comma > 0 && comma == word.LastIndexOf('，') && comma < word.Length - 1)
                Add(word[(comma + 1)..] + word[..comma], node);

            // 两个单字之间不存在节点内二元组，必须从真实父子边构造。
            if (node.Level != 1 || word.Length != 1 || !nodes.TryGetValue(node.ParentSourceId, out var parent))
                continue;
            var root = parent.CleanNameZh.Split(" - ", 2)[0];
            if (root.Length != 1) continue;
            Add(root + word, node);
            Add(word + root, node);
        }
        return map.Where(p => p.Value != 0).ToFrozenDictionary(StringComparer.Ordinal);
    }

    private sealed class TreeDataBundle
    {
        public required FrozenDictionary<int, IndexNodeRuntime> NodesBySourceId { get; init; }
        public required FrozenDictionary<int, ImmutableArray<IndexNodeRuntime>> ChildrenByParentId { get; init; }
        public required FrozenDictionary<string, ImmutableArray<IndexNodeRuntime>> RootNodesByTerm { get; init; }
        public required FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>> RedirectEdgesBySourceId { get; init; }
        public required FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>> SemanticTagsBySourceId { get; init; }
        public required FrozenDictionary<int, FrozenSet<string>> SubtreeModifierTermsByRootId { get; init; }
        public required FrozenSet<string> SingleCharDiseaseRoots { get; init; }
        public required FrozenDictionary<string, ImmutableArray<int>> BigramToCodedNodeIds { get; init; }
        public required FrozenDictionary<int, InvertedIndexNodeEntry> CodedNodesForInverted { get; init; }
        public required FrozenSet<int> ParentIdsWithSuspectChild { get; init; }
    }

    private static async Task<TreeDataBundle> LoadTreeDataAsync(SqlConnection conn, long versionId)
    {
        var codesRows = await conn.QueryAsync<CodeRow>(
            @"SELECT SourceId, GroupNo, RawGroupCode, CodeForm, PrimaryCode, SecondaryCode, Category3Prefix, SubcategoryPrefix, IsIncomplete
              FROM dbo.IcdIndexNodeCode WHERE DatasetVersionId = @VerId;",
            new { VerId = versionId });

        var codesBySource = codesRows
            .GroupBy(c => c.SourceId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var groupList = g.OrderBy(x => x.GroupNo).ToList();
                    var atRow = groupList.LastOrDefault(x =>
                        (!string.IsNullOrWhiteSpace(x.RawGroupCode) && x.RawGroupCode.Contains('@', StringComparison.Ordinal)) ||
                        (!string.IsNullOrWhiteSpace(x.PrimaryCode) && x.PrimaryCode.Contains('@', StringComparison.Ordinal)));
                    if (atRow is not null)
                    {
                        var rawWithAt = !string.IsNullOrWhiteSpace(atRow.RawGroupCode) && atRow.RawGroupCode.Contains('@', StringComparison.Ordinal)
                            ? atRow.RawGroupCode
                            : atRow.PrimaryCode;
                        var parsedAt = IndexCodeSplitter.SplitIndexCodes(0, g.Key, rawWithAt);
                        if (parsedAt.Count > 0)
                        {
                            return parsedAt.Select((pr, idx) => new IndexNodeCodeRuntime(
                                idx + 1, rawWithAt, pr.CodeForm,
                                pr.PrimaryCode, pr.SecondaryCode, pr.Category3Prefix, pr.SubcategoryPrefix, pr.IsIncomplete))
                                .ToImmutableArray();
                        }
                    }

                    var list = new List<IndexNodeCodeRuntime>();
                    foreach (var c in groupList)
                    {
                        // 热兼容：清洗历史导入库中的 "M9120/0:D18.0" 与纯形态学码 "M8010/3"
                        var rawGrp = (c.RawGroupCode ?? string.Empty).Trim();
                        // 历史导入可能把独立剑号保存成表现码，仅凭该组原文重拆，不回写数据库。
                        if (c.SecondaryCode == "+" &&
                            IndexCodeSplitter.SplitIndexCodes(0, c.SourceId, rawGrp) is
                                [{ CodeForm: IcdCodeForm.DaggerStarPair, SecondaryCode.Length: > 1 } pair] &&
                            pair.PrimaryCode == c.PrimaryCode)
                        {
                            list.Add(new IndexNodeCodeRuntime(c.GroupNo, rawGrp, pair.CodeForm,
                                pair.PrimaryCode, pair.SecondaryCode, pair.Category3Prefix, pair.SubcategoryPrefix, pair.IsIncomplete));
                            continue;
                        }
                        if (rawGrp.Length > 0 && (rawGrp[0] == 'M' || rawGrp[0] == 'm') && rawGrp.Contains('/', StringComparison.Ordinal))
                        {
                            var colonIdx = rawGrp.IndexOf(':');
                            if (colonIdx < 0)
                                continue; // 跳过纯形态学 M 码（防止污染 M80-M99 肌肉骨骼疾病）

                            var fixedRight = rawGrp[(colonIdx + 1)..].Trim();
                            var parsedRight = IndexCodeSplitter.SplitIndexCodes(0, c.SourceId, fixedRight);
                            foreach (var pr in parsedRight)
                            {
                                list.Add(new IndexNodeCodeRuntime(
                                    c.GroupNo, rawGrp, pr.CodeForm,
                                    pr.PrimaryCode, pr.SecondaryCode, pr.Category3Prefix, pr.SubcategoryPrefix, pr.IsIncomplete));
                            }
                            continue;
                        }

                        list.Add(new IndexNodeCodeRuntime(
                            c.GroupNo, rawGrp, (IcdCodeForm)c.CodeForm,
                            c.PrimaryCode, c.SecondaryCode, c.Category3Prefix, c.SubcategoryPrefix, c.IsIncomplete));
                    }
                    return list.ToImmutableArray();
                });

        var nodeRows = await conn.QueryAsync<NodeRow>(
            @"SELECT SourceId, ParentSourceId, [Level], OriginalNameZh, OriginalNameEn, CleanNameZh, CleanNameEn,
                     NonEssentialModifiersJson, BracketSynonymsJson, RawCode, NodeType, RedirectType, RedirectTargetText,
                     HasNec, HasNos, IsLeaf, DataQualityStatus
              FROM dbo.IcdIndexNode WHERE DatasetVersionId = @VerId;",
            new { VerId = versionId });

        var nodesDict = new Dictionary<int, IndexNodeRuntime>(52000);
        var childrenBuilder = new Dictionary<int, List<IndexNodeRuntime>>(15000);
        var rootTermsBuilder = new Dictionary<string, List<IndexNodeRuntime>>(StringComparer.OrdinalIgnoreCase);
        var pendingCodeAsNodes = new List<(int SourceId, string RawBase, string TargetTerm)>();
        var suspectParentsBuilder = new HashSet<int>();

        foreach (var r in nodeRows)
        {
            var mods = DeserializeArray(r.NonEssentialModifiersJson);
            var syns = DeserializeArray(r.BracketSynonymsJson);
            var cleanZh = r.CleanNameZh;
            var redirType = (RedirectType)r.RedirectType;
            var redirTargetText = r.RedirectTargetText;
            // 热兼容 U+2013 短破折号「– 见 / – 另见 / – 现译名」（全库 34 处，如「撕裂，撕裂伤 – 另见 伤口，开放性」「损伤->开放性 – 见 伤口」）
            if (redirType == RedirectType.None && cleanZh.Contains('–', StringComparison.Ordinal))
            {
                var enDashIdx = cleanZh.IndexOf('–');
                var tailPart = cleanZh[(enDashIdx + 1)..].Trim();
                var basePart = cleanZh[..enDashIdx].Trim();
                if (basePart.Length > 0)
                {
                    if (tailPart.StartsWith("另见 ", StringComparison.Ordinal))
                    {
                        var seeAlsoTarget = tailPart["另见 ".Length..].Trim();
                        // 「撕裂，撕裂伤 – 另见 伤口，开放性」仅将其主干词段补注册进 RootNodesByTerm 供「裂伤->撕裂伤」解析，
                        // 保留原 CleanNameZh 与 RedirectType 不动，防止 400+ 伤口词污染切词（如 R22124/R28493/R28494/R19254）。
                        if (seeAlsoTarget != "伤口，开放性")
                        {
                            cleanZh = basePart;
                            redirType = RedirectType.SeeAlso;
                            redirTargetText = seeAlsoTarget;
                        }
                    }
                    else if (tailPart.StartsWith("见 ", StringComparison.Ordinal))
                    {
                        var seeTarget = tailPart["见 ".Length..].Trim();
                        // 跳过 L1+ 指向泛化「伤口」根的转引（如 损伤->开放性 – 见 伤口），避免 T14.1 默认根码压扁已有特指部位损伤码（S06.9/S27.5/S36.9/S37.8）
                        if (r.Level == 0 || seeTarget != "伤口")
                        {
                            cleanZh = basePart;
                            redirType = RedirectType.See;
                            redirTargetText = seeTarget;
                        }
                    }
                    else if (tailPart.StartsWith("现译名 ", StringComparison.Ordinal))
                    {
                        cleanZh = basePart;
                        redirType = RedirectType.CurrentTranslation;
                        redirTargetText = tailPart["现译名 ".Length..].Trim();
                    }
                    else if (tailPart.StartsWith("又译名 ", StringComparison.Ordinal))
                    {
                        cleanZh = basePart;
                        redirType = RedirectType.CurrentTranslation;
                        redirTargetText = tailPart["又译名 ".Length..].Trim();
                    }
                    else if (tailPart.StartsWith("曾译名 ", StringComparison.Ordinal))
                    {
                        cleanZh = basePart;
                        redirType = RedirectType.CurrentTranslation;
                        redirTargetText = tailPart["曾译名 ".Length..].Trim();
                    }
                }
            }
            if (r.Level == 0 &&
                IndexTextCleaningParser.TryStripTrailingBareSeeCondition(cleanZh, out var bareBase) &&
                bareBase is "后遗症" or "晚期效应")
            {
                cleanZh = bareBase;
                if (redirType == RedirectType.None)
                    redirType = RedirectType.SeeCondition;
            }
            // 规范旧异体字（如整棵 [7105] 癫癎树 U+764E -> 现代规范字 癫痫 U+75EB），保留 OriginalNameZh 原貌不动供审核。
            if (cleanZh.Contains('癎'))
                cleanZh = cleanZh.Replace('癎', '痫');
            if (!mods.IsDefaultOrEmpty)
            {
                var hasVariant = false;
                for (var mi = 0; mi < mods.Length; mi++)
                {
                    if (mods[mi].Contains('癎')) { hasVariant = true; break; }
                }
                if (hasVariant)
                {
                    var builder = ImmutableArray.CreateBuilder<string>(mods.Length);
                    for (var mi = 0; mi < mods.Length; mi++)
                        builder.Add(mods[mi].Contains('癎') ? mods[mi].Replace('癎', '痫') : mods[mi]);
                    mods = builder.MoveToImmutable();
                }
            }
            if (!syns.IsDefaultOrEmpty)
            {
                var hasVariant = false;
                for (var si = 0; si < syns.Length; si++)
                {
                    if (syns[si].Contains('癎')) { hasVariant = true; break; }
                }
                if (hasVariant)
                {
                    var builder = ImmutableArray.CreateBuilder<string>(syns.Length);
                    for (var si = 0; si < syns.Length; si++)
                        builder.Add(syns[si].Contains('癎') ? syns[si].Replace('癎', '痫') : syns[si]);
                    syns = builder.MoveToImmutable();
                }
            }
            var variants = IndexTermSplitter.BuildBracketExpandedVariants(r.OriginalNameZh, cleanZh, allowChainedSingleCharStem: r.Level >= 1);
            var nodeCodes = codesBySource.TryGetValue(r.SourceId, out var cArr) ? cArr : ImmutableArray<IndexNodeCodeRuntime>.Empty;

            var runtime = new IndexNodeRuntime(
                r.SourceId, r.ParentSourceId, r.Level, r.OriginalNameZh, r.OriginalNameEn,
                cleanZh, r.CleanNameEn, mods, syns, r.RawCode,
                (IndexNodeType)r.NodeType, redirType, redirTargetText,
                r.HasNec, r.HasNos, r.IsLeaf, r.DataQualityStatus, nodeCodes, variants);

            nodesDict[runtime.SourceId] = runtime;

            if (runtime.ParentSourceId > 0 && string.Equals(runtime.DataQualityStatus, "Suspect", StringComparison.OrdinalIgnoreCase))
                suspectParentsBuilder.Add(runtime.ParentSourceId);

            AddToGroup(childrenBuilder, runtime.ParentSourceId, runtime);

            if (runtime.RedirectType == RedirectType.None &&
                string.IsNullOrWhiteSpace(runtime.RawCode) &&
                runtime.CleanNameZh.Contains("作为", StringComparison.Ordinal) &&
                runtime.CleanNameZh.Contains("编码", StringComparison.Ordinal) &&
                IndexTextCleaningParser.TryParseCodeAsBySiteRedirect(runtime.CleanNameZh, out var codeAsBase, out var codeAsTarget))
            {
                pendingCodeAsNodes.Add((runtime.SourceId, codeAsBase, codeAsTarget));
            }

            if (runtime.Level == 0)
            {
                RegisterRootTermSegments(rootTermsBuilder, runtime.CleanNameZh, runtime);
                // 兼容未剥离 U+2013「– 另见」后缀的 L0 引导根（如「撕裂，撕裂伤 – 另见 伤口，开放性」），确保「裂伤 -> 撕裂伤」等转引边可解析。
                var enDashPos = runtime.CleanNameZh.IndexOf("– 另见 ", StringComparison.Ordinal);
                if (enDashPos > 0)
                    RegisterRootTermSegments(rootTermsBuilder, runtime.CleanNameZh[..enDashPos].Trim(), runtime);
                foreach (var syn in runtime.BracketSynonyms)
                    RegisterRootTermSegments(rootTermsBuilder, syn, runtime);
                foreach (var v in runtime.ExpandedVariants)
                    RegisterRootTermSegments(rootTermsBuilder, v, runtime);
            }
        }

        // 将其余无重名、非形容词、含直接子节点的 L0「X - 另见情况 / - 见情况」引导根（如 核型/瓣/残余/化脓/附件 等）
        // 剥离尾部并注册进主导词入口，避免只能通过硬编码白名单（如 后遗症/晚期效应）访问其直接子节点。
        var bareSeeRootIds = nodesDict.Values
            .Where(n => n.Level == 0 && n.Codes.IsDefaultOrEmpty)
            .Select(n => n.SourceId)
            .ToList();
        foreach (var sid in bareSeeRootIds)
        {
            var node = nodesDict[sid];
            if (!IndexTextCleaningParser.TryStripTrailingBareSeeCondition(node.CleanNameZh, out var bareBase))
                continue;
            if (bareBase.Length < 2 || bareBase.EndsWith('的') || bareBase.EndsWith('性'))
                continue;
            if (!childrenBuilder.TryGetValue(sid, out var chList) || chList.Count == 0)
                continue;
            // 仅放开含结构化数字编码子项的纯查表引导根（如「核型 - 另见情况 -> 45，X / 47，XXX」），
            // 防止将 细胞/甲状腺/脂肪/性 等通用词误注册为 L0 主导词劈断复合疾病。
            if (!chList.Any(c => c.CleanNameZh.Length >= 2 && char.IsAsciiDigit(c.CleanNameZh[0])))
                continue;
            var segs = IndexTermSplitter.SplitCommaSegments(bareBase).ToList();
            if (segs.Count == 0 || segs.Any(s => rootTermsBuilder.ContainsKey(s)))
                continue;

            var updated = node with
            {
                CleanNameZh = bareBase,
                RedirectType = node.RedirectType == RedirectType.None ? RedirectType.SeeCondition : node.RedirectType
            };
            nodesDict[sid] = updated;
            if (childrenBuilder.TryGetValue(updated.ParentSourceId, out var siblings))
            {
                var sIdx = siblings.FindIndex(x => x.SourceId == sid);
                if (sIdx >= 0) siblings[sIdx] = updated;
            }
            RegisterRootTermSegments(rootTermsBuilder, updated.CleanNameZh, updated);
        }

        var redirRows = await conn.QueryAsync<RedirectRow>(
            @"SELECT Id, SourceId, RedirectType, RawTargetText, TargetPathTokensJson, TargetKind, TargetSourceId, TargetExternalTable, ResolutionStatus, ReviewStatus
              FROM dbo.IcdIndexRedirectEdge
              WHERE DatasetVersionId = @VerId AND ReviewStatus <> 'Rejected';",
            new { VerId = versionId });

        var redirBuilder = redirRows
            .GroupBy(x => x.SourceId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(x => new RedirectEdgeRuntime(
                    x.Id, x.SourceId, (RedirectType)x.RedirectType, x.RawTargetText,
                    DeserializeArray(x.TargetPathTokensJson), x.TargetKind, x.TargetSourceId,
                    x.TargetExternalTable, x.ResolutionStatus, x.ReviewStatus)).ToList());

        foreach (var (sourceId, rawBase, targetTerm) in pendingCodeAsNodes)
        {
            if (!nodesDict.TryGetValue(sourceId, out var origNode))
                continue;
            if ((!rootTermsBuilder.TryGetValue(targetTerm, out var targetRoots) || targetRoots.Count == 0) &&
                !(targetTerm.EndsWith("病", StringComparison.Ordinal) &&
                  targetTerm.Length >= 3 &&
                  rootTermsBuilder.TryGetValue(targetTerm[..^1], out targetRoots) &&
                  targetRoots.Count > 0))
            {
                continue;
            }

            var targetRoot = targetRoots.FirstOrDefault(n => !n.IsLeaf) ?? targetRoots[0];
            var cleanedBase = IndexTextCleaningParser.Parse(
                rawBase,
                origNode.OriginalNameEn,
                null,
                origNode.Level,
                origNode.IsLeaf);

            var updatedNode = origNode with
            {
                CleanNameZh = cleanedBase.CleanNameZh,
                HasNec = origNode.HasNec || cleanedBase.HasNec,
                NonEssentialModifiers = cleanedBase.NonEssentialModifiers.Count > 0
                    ? cleanedBase.NonEssentialModifiers.ToImmutableArray()
                    : origNode.NonEssentialModifiers,
                BracketSynonyms = cleanedBase.BracketSynonyms.Count > 0
                    ? cleanedBase.BracketSynonyms.ToImmutableArray()
                    : origNode.BracketSynonyms,
                RedirectType = RedirectType.See,
                RedirectTargetText = targetTerm,
                NodeType = IndexNodeType.RedirectOnly
            };
            nodesDict[sourceId] = updatedNode;

            if (childrenBuilder.TryGetValue(origNode.ParentSourceId, out var siblings))
            {
                var idx = siblings.FindIndex(n => n.SourceId == sourceId);
                if (idx >= 0)
                    siblings[idx] = updatedNode;
            }

            redirBuilder.TryAdd(sourceId, new List<RedirectEdgeRuntime>());
            if (!redirBuilder[sourceId].Any(e => e.TargetSourceId == targetRoot.SourceId && e.RedirectType == RedirectType.See))
            {
                redirBuilder[sourceId].Add(new RedirectEdgeRuntime(
                    -sourceId,
                    sourceId,
                    RedirectType.See,
                    targetTerm,
                    ImmutableArray.Create(targetTerm),
                    "InternalNode",
                    targetRoot.SourceId,
                    null,
                    "Resolved",
                    "Auto"));
            }
        }

        // 将 U+2013 热兼容补解析出的转引边（如「损伤->开放性 – 见 伤口」）以及主干保留但需运行期转引的「– 另见 伤口，开放性」注入 redirBuilder，
        // 交由下方重解析自动补连；分词层已在 CollectActiveSubtreeTerms 对自有 >=20 直接子节点的大树禁用 SeeAlso 大树展开以防污染切词。
        foreach (var node in nodesDict.Values)
        {
            var effRedirType = node.RedirectType;
            var effRedirTarget = node.RedirectTargetText;
            if (effRedirType == RedirectType.None && node.Level == 0)
            {
                var enDashPos = node.CleanNameZh.IndexOf("– 另见 ", StringComparison.Ordinal);
                if (enDashPos > 0)
                {
                    effRedirType = RedirectType.SeeAlso;
                    effRedirTarget = node.CleanNameZh[(enDashPos + "– 另见 ".Length)..].Trim();
                }
            }
            if (effRedirType is not (RedirectType.See or RedirectType.SeeAlso or RedirectType.CurrentTranslation) ||
                string.IsNullOrWhiteSpace(effRedirTarget))
                continue;
            if (redirBuilder.TryGetValue(node.SourceId, out var existingEdges) && existingEdges.Count > 0)
                continue;
            var tokens = effRedirTarget
                .Split(['，', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToImmutableArray();
            if (tokens.IsDefaultOrEmpty) continue;
            redirBuilder[node.SourceId] =
            [
                new RedirectEdgeRuntime(
                    -1000000 - node.SourceId,
                    node.SourceId,
                    effRedirType,
                    effRedirTarget,
                    tokens,
                    "InternalNode",
                    null,
                    null,
                    "Unresolved",
                    "Auto")
            ];
        }

        // 热兼容重解析：对历史入库版本中因节点名含「或/和/及」（如「淋巴腺或淋巴结」）而处于 Unresolved 的多段内部转引边进行运行时精确补连
        foreach (var edgeList in redirBuilder.Values)
        {
            for (var i = 0; i < edgeList.Count; i++)
            {
                var edge = edgeList[i];
                if (!string.Equals(edge.ResolutionStatus, "Unresolved", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(edge.TargetKind, "InternalNode", StringComparison.OrdinalIgnoreCase) ||
                    edge.TargetPathTokens.IsDefaultOrEmpty ||
                    edge.TargetPathTokens.Length < 1)
                {
                    continue;
                }

                var matchedIds = ResolveSnapshotInternalTargetIds(edge.TargetPathTokens, rootTermsBuilder, childrenBuilder);
                if (matchedIds.Count == 0 && edge.TargetPathTokens.Length >= 2)
                {
                    // 兼容目标名本身含逗号的 L0 根节点（如「伤口，开放性」[34133]）：避免按逗号劈成父子段后查空
                    var joinedFull = string.Join("，", edge.TargetPathTokens);
                    var exactRoots = nodesDict.Values
                        .Where(n => n.Level == 0 && string.Equals(n.CleanNameZh, joinedFull, StringComparison.Ordinal))
                        .Select(n => n.SourceId)
                        .ToList();
                    if (exactRoots.Count == 1)
                        matchedIds = exactRoots;
                }
                if (matchedIds.Count == 1 && matchedIds[0] != edge.SourceId)
                {
                    edgeList[i] = edge with
                    {
                        TargetSourceId = matchedIds[0],
                        ResolutionStatus = "Resolved"
                    };
                }
            }
        }

        var redirDict = redirBuilder.ToFrozenDictionary(
            kv => kv.Key,
            kv => kv.Value.ToImmutableArray());

        var tagRows = await conn.QueryAsync<TagRow>(
            @"SELECT SourceId, TagCategory, TagValue, EvidenceText
              FROM dbo.IcdIndexNodeSemanticTag
              WHERE DatasetVersionId = @VerId AND ReviewStatus <> 'Rejected';",
            new { VerId = versionId });

        var tagDict = tagRows
            .GroupBy(x => x.SourceId)
            .ToFrozenDictionary(
                g => g.Key,
                g => g.Select(x => new NodeSemanticTagRuntime(x.SourceId, x.TagCategory, x.TagValue, x.EvidenceText)).ToImmutableArray());

        var subtreeTermsDict = BuildSubtreeModifierTerms(nodesDict, childrenBuilder, tagDict);
        var singleCharRoots = BuildSingleCharDiseaseRoots(nodesDict, childrenBuilder);
        var (bigramMap, codedInvertedNodes) = BuildCodedNodeInvertedIndex(nodesDict);

        return new TreeDataBundle
        {
            NodesBySourceId = nodesDict.ToFrozenDictionary(),
            ChildrenByParentId = childrenBuilder.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.OrderBy(n => n.SourceId).ToImmutableArray()),
            RootNodesByTerm = rootTermsBuilder.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.DistinctBy(n => n.SourceId).ToImmutableArray(), StringComparer.OrdinalIgnoreCase),
            RedirectEdgesBySourceId = redirDict,
            SemanticTagsBySourceId = tagDict,
            SubtreeModifierTermsByRootId = subtreeTermsDict,
            SingleCharDiseaseRoots = singleCharRoots,
            BigramToCodedNodeIds = bigramMap,
            CodedNodesForInverted = codedInvertedNodes,
            ParentIdsWithSuspectChild = suspectParentsBuilder.ToFrozenSet()
        };
    }

    private static async Task<bool> TableExistsAsync(SqlConnection conn, string tableName)
    {
        var id = await conn.ExecuteScalarAsync<int?>("SELECT OBJECT_ID(@TableName, N'U');", new { TableName = tableName });
        return id.HasValue;
    }

    private static List<int> ResolveSnapshotInternalTargetIds(
        ImmutableArray<string> tokens,
        Dictionary<string, List<IndexNodeRuntime>> rootTermsBuilder,
        Dictionary<int, List<IndexNodeRuntime>> childrenBuilder)
    {
        if (tokens.IsDefaultOrEmpty || tokens.Length < 1)
            return new List<int>();

        var leadToken = tokens[0];
        if ((!rootTermsBuilder.TryGetValue(leadToken, out var roots) || roots.Count == 0) &&
            !(leadToken.EndsWith("病", StringComparison.Ordinal) &&
              leadToken.Length >= 3 &&
              rootTermsBuilder.TryGetValue(leadToken[..^1], out roots) &&
              roots.Count > 0))
        {
            return new List<int>();
        }

        if (tokens.Length == 1)
        {
            var preferred = roots.Where(r => !r.IsLeaf).Select(r => r.SourceId).Distinct().ToList();
            return preferred.Count > 0 ? preferred : roots.Select(r => r.SourceId).Distinct().ToList();
        }

        var currentNodes = roots;
        for (var i = 1; i < tokens.Length; i++)
        {
            var subToken = tokens[i];
            var nextNodes = new List<IndexNodeRuntime>();

            foreach (var cur in currentNodes)
            {
                if (!childrenBuilder.TryGetValue(cur.SourceId, out var chList))
                    continue;
                foreach (var ch in chList)
                {
                    if (IsSnapshotTokenMatch(ch.CleanNameZh, subToken))
                        nextNodes.Add(ch);
                }
            }

            if (nextNodes.Count == 0)
            {
                foreach (var cur in currentNodes)
                {
                    if (!childrenBuilder.TryGetValue(cur.SourceId, out var chList))
                        continue;
                    foreach (var mid in chList.Where(m => m.NodeType == IndexNodeType.RelationConnector))
                    {
                        if (!childrenBuilder.TryGetValue(mid.SourceId, out var grandList))
                            continue;
                        foreach (var g in grandList)
                        {
                            if (IsSnapshotTokenMatch(g.CleanNameZh, subToken))
                                nextNodes.Add(g);
                        }
                    }
                }
            }

            if (nextNodes.Count == 0)
                return new List<int>();

            currentNodes = nextNodes;
        }

        return currentNodes.Select(n => n.SourceId).Distinct().ToList();
    }

    private static bool IsSnapshotTokenMatch(string cleanName, string token)
    {
        if (cleanName.Equals(token, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var part in cleanName.Split(new[] { '，', ',', '、' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var seg in IndexTermSplitter.ExpandSegmentsWithSharedPrefix(cleanName))
        {
            if (seg.Equals(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static async Task<(
        string VersionCode,
        FrozenDictionary<int, NeoplasmEntryRuntime> ByRow,
        FrozenDictionary<int, ImmutableArray<NeoplasmEntryRuntime>> ChildrenByParent,
        FrozenDictionary<string, ImmutableArray<int>> NameToRows,
        FrozenDictionary<string, ImmutableArray<int>> BigramToRows)> LoadNeoplasmAsync(SqlConnection conn)
    {
        if (!await TableExistsAsync(conn, "dbo.IcdNeoplasmEntry"))
            return ("NONE", FrozenDictionary<int, NeoplasmEntryRuntime>.Empty, FrozenDictionary<int, ImmutableArray<NeoplasmEntryRuntime>>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty);

        var ver = await conn.QuerySingleOrDefaultAsync<(long Id, string VersionCode)?>(
            "SELECT TOP 1 Id, VersionCode FROM dbo.IcdDatasetVersion WHERE DatasetType = 'NEOPLASM_INDEX' AND IsActive = 1 ORDER BY Id DESC;");
        if (!ver.HasValue)
            return ("NONE", FrozenDictionary<int, NeoplasmEntryRuntime>.Empty, FrozenDictionary<int, ImmutableArray<NeoplasmEntryRuntime>>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty);

        var rows = await conn.QueryAsync<NeoplasmRow>(
            @"SELECT RowSeq, ParentRowSeq, [Level], RawSiteNameZh, CleanSiteNameZh, FullSitePath, AliasesJson,
                     RedirectTargetText, MalignantPrimaryCode, MalignantSecondaryCode, InSituCode, BenignCode, UncertainCode
              FROM dbo.IcdNeoplasmEntry WHERE DatasetVersionId = @VerId;",
            new { VerId = ver.Value.Id });

        var byRow = new Dictionary<int, NeoplasmEntryRuntime>(1600);
        var children = new Dictionary<int, List<NeoplasmEntryRuntime>>(500);

        foreach (var r in rows.OrderBy(x => x.RowSeq))
        {
            var rt = new NeoplasmEntryRuntime(
                r.RowSeq, r.ParentRowSeq, r.Level, r.RawSiteNameZh, r.CleanSiteNameZh,
                r.FullSitePath, DeserializeArray(r.AliasesJson), r.RedirectTargetText,
                r.MalignantPrimaryCode, r.MalignantSecondaryCode, r.InSituCode, r.BenignCode, r.UncertainCode);
            byRow[rt.RowSeq] = rt;
            children.TryAdd(rt.ParentRowSeq, new List<NeoplasmEntryRuntime>());
            children[rt.ParentRowSeq].Add(rt);
        }

        var nameToRows = new Dictionary<string, List<int>>(4000, StringComparer.OrdinalIgnoreCase);
        var bigramToRows = new Dictionary<string, List<int>>(8000, StringComparer.Ordinal);

        foreach (var e in byRow.Values)
        {
            var termsForIndex = new List<string> { e.CleanSiteNameZh };
            foreach (var seg in IndexTermSplitter.SplitCommaSegments(e.CleanSiteNameZh))
                termsForIndex.Add(seg);
            foreach (var al in e.Aliases)
            {
                termsForIndex.Add(al);
                foreach (var seg in IndexTermSplitter.SplitCommaSegments(al))
                    termsForIndex.Add(seg);
            }

            if (e.ParentRowSeq > 0 && byRow.TryGetValue(e.ParentRowSeq, out var p) && p.CleanSiteNameZh != "肿瘤，肿瘤性")
            {
                var pHead = IndexTermSplitter.SplitCommaSegments(p.CleanSiteNameZh).FirstOrDefault() ?? p.CleanSiteNameZh;
                var cHead = IndexTermSplitter.SplitCommaSegments(e.CleanSiteNameZh).FirstOrDefault() ?? e.CleanSiteNameZh;
                termsForIndex.Add(pHead + cHead);
                termsForIndex.Add(cHead + pHead);
                foreach (var al in e.Aliases)
                {
                    if (al.Length is >= 1 and <= 6)
                    {
                        termsForIndex.Add(pHead + al);
                        termsForIndex.Add(al + pHead);
                    }
                }
            }

            foreach (var term in termsForIndex.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                nameToRows.TryAdd(term, new List<int>());
                if (!nameToRows[term].Contains(e.RowSeq))
                    nameToRows[term].Add(e.RowSeq);
                AddHanBigrams(bigramToRows, term, e.RowSeq);
            }
            AddHanBigrams(bigramToRows, e.FullSitePath, e.RowSeq);
        }

        return (
            ver.Value.VersionCode,
            byRow.ToFrozenDictionary(),
            children.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray()),
            nameToRows.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase),
            bigramToRows.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.Distinct().ToImmutableArray(), StringComparer.Ordinal));
    }

    private static async Task<(string VersionCode, ImmutableArray<MorphologyTermRuntime> Terms)> LoadMorphologyAsync(SqlConnection conn)
    {
        if (!await TableExistsAsync(conn, "dbo.IcdMorphologyTerm"))
            return ("NONE", ImmutableArray<MorphologyTermRuntime>.Empty);

        var ver = await conn.QuerySingleOrDefaultAsync<(long Id, string VersionCode)?>(
            "SELECT TOP 1 Id, VersionCode FROM dbo.IcdDatasetVersion WHERE DatasetType = 'MORPHOLOGY_DICT' AND IsActive = 1 ORDER BY Id DESC;");
        if (!ver.HasValue)
            return ("NONE", ImmutableArray<MorphologyTermRuntime>.Empty);

        var rows = await conn.QueryAsync<MorphologyRow>(
            "SELECT MorphologyCode, BehaviorDigit, TermNameZh, CleanTermNameZh FROM dbo.IcdMorphologyTerm WHERE DatasetVersionId = @VerId;",
            new { VerId = ver.Value.Id });

        var list = rows
            .Select(r => new MorphologyTermRuntime(r.MorphologyCode, r.BehaviorDigit, r.TermNameZh, r.CleanTermNameZh))
            .OrderByDescending(r => r.CleanTermNameZh.Length)
            .ToImmutableArray();

        return (ver.Value.VersionCode, list);
    }

    private static async Task<(
        string VersionCode,
        FrozenDictionary<int, DrugChemicalEntryRuntime> ByRow,
        FrozenDictionary<string, ImmutableArray<int>> NameToRows,
        FrozenDictionary<string, ImmutableArray<int>> BigramToRows)> LoadDrugsAsync(SqlConnection conn)
    {
        if (!await TableExistsAsync(conn, "dbo.IcdDrugChemicalEntry"))
            return ("NONE", FrozenDictionary<int, DrugChemicalEntryRuntime>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty);

        var ver = await conn.QuerySingleOrDefaultAsync<(long Id, string VersionCode)?>(
            "SELECT TOP 1 Id, VersionCode FROM dbo.IcdDatasetVersion WHERE DatasetType = 'DRUG_TABLE' AND IsActive = 1 ORDER BY Id DESC;");
        if (!ver.HasValue)
            return ("NONE", FrozenDictionary<int, DrugChemicalEntryRuntime>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty, FrozenDictionary<string, ImmutableArray<int>>.Empty);

        var rows = await conn.QueryAsync<DrugRow>(
            @"SELECT RowSeq, ParentRowSeq, [Level], RawNameZh, CleanNameZh, FullPathText, AliasesJson, NameEn,
                     PoisoningCode, AccidentalCode, SelfHarmCode, UndeterminedCode, AdverseEffectCode
              FROM dbo.IcdDrugChemicalEntry WHERE DatasetVersionId = @VerId;",
            new { VerId = ver.Value.Id });

        var byRow = new Dictionary<int, DrugChemicalEntryRuntime>(5700);
        foreach (var r in rows.OrderBy(x => x.RowSeq))
        {
            var rt = new DrugChemicalEntryRuntime(
                r.RowSeq, r.ParentRowSeq, r.Level, r.RawNameZh, r.CleanNameZh,
                r.FullPathText, DeserializeArray(r.AliasesJson), r.NameEn,
                r.PoisoningCode, r.AccidentalCode, r.SelfHarmCode, r.UndeterminedCode, r.AdverseEffectCode);
            byRow[rt.RowSeq] = rt;
        }

        var nameToRows = new Dictionary<string, List<int>>(12000, StringComparer.OrdinalIgnoreCase);
        var bigramToRows = new Dictionary<string, List<int>>(16000, StringComparer.Ordinal);

        foreach (var d in byRow.Values)
        {
            var terms = new List<string> { d.CleanNameZh };
            foreach (var seg in IndexTermSplitter.SplitCommaSegments(d.CleanNameZh))
                terms.Add(seg);
            foreach (var al in d.Aliases)
            {
                terms.Add(al);
                foreach (var seg in IndexTermSplitter.SplitCommaSegments(al))
                    terms.Add(seg);
            }
            if (!string.IsNullOrWhiteSpace(d.NameEn))
                terms.Add(d.NameEn);
            if (d.ParentRowSeq > 0 && byRow.TryGetValue(d.ParentRowSeq, out var p))
                terms.Add(p.CleanNameZh + d.CleanNameZh);

            foreach (var term in terms.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                nameToRows.TryAdd(term, new List<int>());
                if (!nameToRows[term].Contains(d.RowSeq))
                    nameToRows[term].Add(d.RowSeq);
                AddHanBigrams(bigramToRows, term, d.RowSeq);
            }
            AddHanBigrams(bigramToRows, d.FullPathText, d.RowSeq);
        }

        return (
            ver.Value.VersionCode,
            byRow.ToFrozenDictionary(),
            nameToRows.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray(), StringComparer.OrdinalIgnoreCase),
            bigramToRows.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.Distinct().ToImmutableArray(), StringComparer.Ordinal));
    }

    private static async Task<(string VersionCode, ImmutableArray<AbortionEntryRuntime> Entries)> LoadAbortionAsync(SqlConnection conn)
    {
        if (!await TableExistsAsync(conn, "dbo.IcdAbortionEntry"))
            return ("NONE", ImmutableArray<AbortionEntryRuntime>.Empty);

        var ver = await conn.QuerySingleOrDefaultAsync<(long Id, string VersionCode)?>(
            "SELECT TOP 1 Id, VersionCode FROM dbo.IcdDatasetVersion WHERE DatasetType = 'ABORTION_INDEX' AND IsActive = 1 ORDER BY Id DESC;");
        if (!ver.HasValue)
            return ("NONE", ImmutableArray<AbortionEntryRuntime>.Empty);

        var rows = await conn.QueryAsync<AbortionRow>(
            @"SELECT RowSeq, ParentRowSeq, [Level], RawNameZh, CleanNameZh, FullPathText, AliasesJson,
                     CompleteSuffix, IncompleteSuffix, SubsequentO08Suffix
              FROM dbo.IcdAbortionEntry WHERE DatasetVersionId = @VerId;",
            new { VerId = ver.Value.Id });

        var entries = rows.OrderBy(x => x.RowSeq).Select(r => new AbortionEntryRuntime(
            r.RowSeq, r.ParentRowSeq, r.Level, r.RawNameZh, r.CleanNameZh,
            r.FullPathText, DeserializeArray(r.AliasesJson),
            r.CompleteSuffix, r.IncompleteSuffix, r.SubsequentO08Suffix)).ToImmutableArray();

        return (ver.Value.VersionCode, entries);
    }

    private static void AddHanBigrams(Dictionary<string, List<int>> dict, string text, int rowSeq)
    {
        var prevHan = '\0';
        foreach (var ch in text)
        {
            if (ch >= '\u4e00' && ch <= '\u9fff')
            {
                if (prevHan != '\0')
                {
                    var bg = string.Create(2, (prevHan, ch), (span, pair) =>
                    {
                        span[0] = pair.prevHan;
                        span[1] = pair.ch;
                    });
                    if (!dict.TryGetValue(bg, out var list))
                    {
                        list = new List<int>(8);
                        dict[bg] = list;
                    }
                    list.Add(rowSeq);
                }
                prevHan = ch;
            }
            else if (ch is '-' or '－' or '·')
            {
            }
            else
            {
                prevHan = '\0';
            }
        }
    }

    private sealed class NeoplasmRow
    {
        public int RowSeq { get; init; }
        public int ParentRowSeq { get; init; }
        public int Level { get; init; }
        public string RawSiteNameZh { get; init; } = string.Empty;
        public string CleanSiteNameZh { get; init; } = string.Empty;
        public string FullSitePath { get; init; } = string.Empty;
        public string? AliasesJson { get; init; }
        public string? RedirectTargetText { get; init; }
        public string? MalignantPrimaryCode { get; init; }
        public string? MalignantSecondaryCode { get; init; }
        public string? InSituCode { get; init; }
        public string? BenignCode { get; init; }
        public string? UncertainCode { get; init; }
    }

    private sealed class MorphologyRow
    {
        public string MorphologyCode { get; init; } = string.Empty;
        public string BehaviorDigit { get; init; } = string.Empty;
        public string TermNameZh { get; init; } = string.Empty;
        public string CleanTermNameZh { get; init; } = string.Empty;
    }

    private sealed class DrugRow
    {
        public int RowSeq { get; init; }
        public int ParentRowSeq { get; init; }
        public int Level { get; init; }
        public string RawNameZh { get; init; } = string.Empty;
        public string CleanNameZh { get; init; } = string.Empty;
        public string FullPathText { get; init; } = string.Empty;
        public string? AliasesJson { get; init; }
        public string? NameEn { get; init; }
        public string? PoisoningCode { get; init; }
        public string? AccidentalCode { get; init; }
        public string? SelfHarmCode { get; init; }
        public string? UndeterminedCode { get; init; }
        public string? AdverseEffectCode { get; init; }
    }

    private sealed class AbortionRow
    {
        public int RowSeq { get; init; }
        public int ParentRowSeq { get; init; }
        public int Level { get; init; }
        public string RawNameZh { get; init; } = string.Empty;
        public string CleanNameZh { get; init; } = string.Empty;
        public string FullPathText { get; init; } = string.Empty;
        public string? AliasesJson { get; init; }
        public string? CompleteSuffix { get; init; }
        public string? IncompleteSuffix { get; init; }
        public string? SubsequentO08Suffix { get; init; }
    }
}
