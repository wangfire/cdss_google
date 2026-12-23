# ICD-10 多策略多路径智能匹配引擎 — 整体架构设计文档（V2.2）

> 文档版本：V2.2（对应 Phase 2 多策略引擎上线与泛化修复完成版；最近增量更新：**2026-12-20**，状态固定至 R6.15.33）  
> 工程根目录：`D:\CDSS_Google`  
> 解决方案：[ICD.MultiPathEngine.slnx](file:///D:/CDSS_Google/ICD.MultiPathEngine.slnx)  
> 专项演进记录：[2026-12-08 阶段二记录](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_阶段二与泛化修复详细记录_20261208.md) · [2026-12-14 专项工作记录](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_专项改造与泛化优化工作记录_20261214.md) · [2026-12-15 专项工作记录](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_专项改造与泛化优化工作记录_20261215.md) · [2026-12-16 专项工作记录](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_专项改造与泛化优化工作记录_20261216.md) · [2026-12-17 ~ 12-20 专项工作记录（R5 ~ R6.15.33）](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_专项改造与泛化优化工作记录_20261217.md)  

---

## 一、系统设计原则与演进定位

ICD-10 多策略多路径智能匹配引擎旨在严格依据 **ICD-10 诊断索引树与专业附表（肿瘤、形态学、药物与化学制剂、妊娠流产、损伤外部原因）**，结合《国家临床版 2.0 疾病诊断编码》，实现**可解释、可追溯、可多路径融合、零幻觉**的临床诊断编码辅助匹配。

核心设计原则如下：

1. **真实索引证据优先（Zero-Hallucination Evidence）**：所有推荐结果必须能够追溯至真实数据库节点 `SourceId`、父子路径链路或附表条目，禁止脱离索引体系直接凭模型猜测编码。
2. **多策略并行路由与主树兜底（Multi-Strategy Routing with Common Fallback）**：按照诊断语义特征将输入路由至五大专用/通用策略（流产、药物中毒、肿瘤、损伤外因、普通 ICD 索引树），并在专用策略未命中或主树存在明确非中毒 L0 病名主导词时平滑回退至普通 ICD 主索引树。
3. **空编码中间节点穿透与多路径保真**：对于父子路径中的空编码过渡节点（如“链球菌（性） → 族 → A”中的 `族`），必须继续向下穿透直至末级编码节点；同一目标编码的多个合法入口（如“肺炎链球菌性败血症”同时对应 `902 -> 913` 与 `902 -> 924 -> 925`）保留完整证据链并聚合同码推荐。
4. **不可变内存快照与零锁高并发检索**：将数据库 8 个激活数据集预构建为基于只读冻结字典（Frozen/Immutable Dictionaries）与 2-gram 倒排索引的 `IcdKnowledgeSnapshot`，支持热刷新与高并发无锁查询（35,867 条全量并发评测匹配耗时约 14.19 秒，P50 延迟 1ms，2026-12-20 R6.15.33 基线）。
5. **可审计性与端到端回归闭环**：保留完整命中链路、缺失维度、冲突维度与分类规则状态，并通过 123 项自动化测试与国家临床版 V2.0 全量 35,867 条基准评测持续验证。

---

## 二、解决方案分层架构（9 个源码工程 + 4 个测试工程）

整个解决方案采用清晰的整洁架构（Clean Architecture）与管道化职责拆分：

```mermaid
flowchart TD
    Client["REST API / Swagger / CLI 评测工具"] --> Api["ICD.Engine.Api / ICD.Engine.ImportCli"]
    Api --> App["ICD.Engine.Application\n(Orchestrator / Interfaces / Snapshot Model / Seed)"]
    App --> Parsing["ICD.Engine.Parsing\n(P1-P6 诊断解析与词典扩展)"]
    App --> Matching["ICD.Engine.Matching\n(StrategyRouter + 5大匹配策略 + 校验/下钻/排序)"]
    App --> Rules["ICD.Engine.Rules\n(分类规则验证与 JSON Rule DSL)"]
    App --> AI["ICD.Engine.AI\n(NullExternalSemanticAssistClient 语义增强扩展点)"]
    Api --> Infra["ICD.Engine.Infrastructure\n(EF Core / 17张SQL表 / Importers / SnapshotProvider)"]
    Parsing --> Domain["ICD.Engine.Domain\n(17个领域实体 / 核心枚举)"]
    Matching --> Domain
    Rules --> Domain
    Infra --> Domain
```

### 2.1 源码工程清单（9 个）

| 工程名称 | 路径 | 核心职责 |
| :--- | :--- | :--- |
| **ICD.Engine.Domain** | [KnowledgeEntities.cs](file:///D:/CDSS_Google/src/ICD.Engine.Domain/Entities/KnowledgeEntities.cs) | 定义 17 个核心持久化实体及核心枚举（`EngineEnums.cs`） |
| **ICD.Engine.Application** | [ICDMatchingOrchestrator.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Services/ICDMatchingOrchestrator.cs) | 核心接口契约、DTO、`IcdKnowledgeSnapshot`、`DefaultMedicalDictionarySeed`、[TestEvidenceExtractor.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Services/TestEvidenceExtractor.cs)、[AnatomicalSiteHierarchy.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Services/AnatomicalSiteHierarchy.cs)、端到端编排器 |
| **ICD.Engine.Parsing** | [RuleAndDictionaryDiagnosisParser.cs](file:///D:/CDSS_Google/src/ICD.Engine.Parsing/RuleAndDictionaryDiagnosisParser.cs) | P1-P6 诊断文本归一化、实体切分、复合词扩展、修饰词识别与缺失维度补全 |
| **ICD.Engine.Matching** | [StrategyRouter.cs](file:///D:/CDSS_Google/src/ICD.Engine.Matching/StrategyRouter.cs) | 5 大策略路由、主导词生成、多路径树检索、语义验证、临床 V2.0 下钻与 5 桶排序 |
| **ICD.Engine.Rules** | `src/ICD.Engine.Rules` | 分类规则验证器（`ClassificationRuleValidator`）与 `JsonRuleDslEvaluator` |
| **ICD.Engine.Infrastructure** | [IcdEngineDbContext.cs](file:///D:/CDSS_Google/src/ICD.Engine.Infrastructure/Persistence/IcdEngineDbContext.cs) | SQL Server 持久化、Excel 导入器、快照热加载、质量审计、冷启动草稿导出、术语幂等同步 |
| **ICD.Engine.AI** | `src/ICD.Engine.AI` | 外部语义辅助接口默认空实现（`NullExternalSemanticAssistClient`），预留扩展插槽；**截至 2026-12-20 尚无真实实现**（另有模板残留文件 `Class1.cs`） |
| **ICD.Engine.Api** | [Program.cs](file:///D:/CDSS_Google/src/ICD.Engine.Api/Program.cs) | ASP.NET Core Web API 宿主（匹配接口、数据集查询、知识库管理与静态页面） |
| **ICD.Engine.ImportCli** | [Program.cs](file:///D:/CDSS_Google/src/ICD.Engine.ImportCli/Program.cs) | 命令行导入（默认/Phase2）、单条 `--demo` 诊断调试与全量 Excel 基准评测导出 |

### 2.2 自动化测试工程清单（4 个，共 123 项测试；2026-12-20 Release 全量实测 123/123 通过）

- **ICD.Engine.UnitTests**（28 项）：涵盖索引编码拆分（如 `M码:ICD码` 与纯形态学码剥离）、文本清洗（「作为…按部位编码」转引识别与含连接词重定向解析）、数据质量检查及统一检验证据词法/括号复合文法抽取等单元测试，代表文件：[IndexParsingAndQualityTests.cs](file:///D:/CDSS_Google/tests/ICD.Engine.UnitTests/IndexParsingAndQualityTests.cs)、[TestEvidenceExtractorTests.cs](file:///D:/CDSS_Google/tests/ICD.Engine.UnitTests/TestEvidenceExtractorTests.cs)。
- **ICD.Engine.RuleTests**（3 项）：分类规则 DSL 解析与校验测试。
- **ICD.Engine.IntegrationTests**（90 项，含 1 项 15 标杆组合回归用例与 89 项专项用例；R6 系列新增病原体属种 / 否定范围 / 布氏菌分型 / 损伤水平与组织限定等用例）：端到端诊断回归测试，覆盖 `结核性大咯血`、`肉毒中毒`、`卡波西水疱样疹`、`TC-SEP-001 ~ TC-SEP-005`、未单列病原体 NEC 跨章节泛化、结核病形态/耐药/证实状态/药敏/支气管淋巴瘘、骨关节脊柱多路径、气管支气管狭窄病因优先、泌尿生殖系统路径隔离与器官优先及各类专科附表案例，代表文件：[EndToEndCaseRegressionTests.cs](file:///D:/CDSS_Google/tests/ICD.Engine.IntegrationTests/EndToEndCaseRegressionTests.cs)、[TuberculosisMultiSiteAndMultiPathTests.cs](file:///D:/CDSS_Google/tests/ICD.Engine.IntegrationTests/TuberculosisMultiSiteAndMultiPathTests.cs)。
- **ICD.Engine.PerformanceTests**（2 项）：多并发匹配吞吐与延迟验证测试。

---

## 三、数据库物理模型（21 张 SQL 表与 8 个激活数据集）

底层持久化基于 SQL Server（`localhost\MSSQLSERVER2019`，库名 `IcdMatchingEngine`），通过 [IcdEngineDbContext.cs](file:///D:/CDSS_Google/src/ICD.Engine.Infrastructure/Persistence/IcdEngineDbContext.cs) 映射至 `dbo` 架构下的 **21 张数据表**（17 张原有表 + 4 张已核准术语证据表）。增量结构与术语变更统一存放于 [db/migrations](file:///D:/CDSS_Google/db/migrations)（`001` ~ `031`，均为幂等脚本，复跑新增 0 行）。

### 3.1 数据表清单（13 张基础表 + 4 张 Phase 2 专业附表 + 4 张已核准术语证据表）

#### 基础核心与审计表（13 张）
1. `IcdDatasetVersion`：数据集版本控制与激活状态管理（支持多数据集并存与版本热切换）
2. `IcdIndexNode`：索引树节点主表（同时承载 `COMMON_INDEX` 与 `EXTERNAL_CAUSE_INDEX`，通过 `DatasetType` / 版本区分）
3. `IcdIndexNodeCode`：索引节点拆分编码表（保存主码、附加星剑码等标准化编码）
4. `IcdIndexNodeClosure`：索引树闭包表（祖先-后代深度与路径关系，加速多级剪枝与路径构建）
5. `IcdIndexRedirectEdge`：“见/另见”重定向边表（支持 `Resolved` 跨枝与同树重定向跳转）
6. `IcdIndexNodeSemanticTag`：节点自动/人工语义标签表
7. `IndexDataQualityIssue`：导入期索引质量问题审计表
8. `IcdClinicalCode`：国家临床版 2.0 疾病诊断编码主表（35,867 条，含 35,856 条编码与 11 条类目头）
9. `IcdClassificationRule`：ICD 分类校验规则存储表
10. `MedicalTerm`：医学标准术语与词性分类主表
11. `MedicalTermMapping`：术语同义词、主导词别名、复合词扩展、条件节点及病原体词干映射表
12. `MatchAuditRecord`：线上匹配请求与结果审计日志表
13. `ManualReviewRecord`：人工复核与待确认队列记录表

#### Phase 2 新增专业附表（4 张）
由 [SpecializedKnowledgeImporter.cs](file:///D:/CDSS_Google/src/ICD.Engine.Infrastructure/Importers/SpecializedKnowledgeImporter.cs) 中的 `EnsureSchemaAsync` 自动创建并导入：
14. `IcdNeoplasmEntry`：肿瘤索引表（部位主导词 + 良性/恶性原发/继发/原位/动态未定/性质未特指 6 列编码映射）
15. `IcdMorphologyTerm`：肿瘤形态学编码表（`M码` 与形态学组织病理名称）
16. `IcdDrugChemicalEntry`：药物、药剂与化学制剂中毒及不良反应表（中毒、意外、故意自害、意图未定、治疗应用不良效应多列编码）
17. `IcdAbortionEntry`：妊娠流产结局与并发症交叉表

#### 已核准术语证据表（4 张，R6 系列由迁移脚本创建）
18. `VerifiedIndexTerm`（[002](file:///D:/CDSS_Google/db/migrations/002_VerifiedIndexTerm.sql)，当前 71 行）：经人工核准的索引术语、译名、双语父链与限定证据（`003` ~ `028` 迁移持续扩充）
19. `VerifiedTissueTerm`（[029](file:///D:/CDSS_Google/db/migrations/029_ScopedTissueTerms.sql)，9 行）：按组织分支 + 中文节点 + 英文词头三键限定的损伤组织术语映射
20. `VerifiedOtherScope`（[030](file:///D:/CDSS_Google/db/migrations/030_VerifiedOtherScope.sql)，19 行）：由第一卷 SSS 表生成的“其他”范围证据
21. `VerifiedLevelComponent`（[031](file:///D:/CDSS_Google/db/migrations/031_VerifiedLevelComponent.sql)，160 行）：损伤“水平/区域”分解证据

> 以上证据表均不含目标编码，只核实限定条件，最终编码仍须经第三卷真实父链得出。

### 3.2 当前激活数据集规模统计（8 个激活数据集）

| DatasetType | 激活版本编码 | 数据规模与特征 |
| :--- | :--- | :--- |
| `CLINICAL_V2` | `CLIN-V2.0-2022`（Id=11） | **35,867** 行（35,856 条可编码临床诊断 + 11 条类目头） |
| `COMMON_INDEX` | `IDX-COMMON-V2.1`（Id=12） | **51,268** 个索引树节点 |
| `TERM_DICT` | `TERM-DICT-V1.0`（Id=13） | **251** 条 `MedicalTerm` + **412** 条 `MedicalTermMapping`（2026-12-20 实查） |
| `NEOPLASM_INDEX` | `NEO-V2.0` | **1,533** 条肿瘤部位与行为编码记录 |
| `MORPHOLOGY_DICT` | `MORPH-V2.0` | **1,427** 条肿瘤形态学编码词条 |
| `DRUG_TABLE` | `DRUG-V2.0` | **5,571** 条药物与化学制剂中毒条目 |
| `ABORTION_INDEX` | `ABORT-V2.0` | **67** 条流产索引交叉条目 |
| `EXTERNAL_CAUSE_INDEX` | `EXT-CAUSE-V2.0` | **2,880** 节点、**2,565** 拆分编码、**8,487** 闭包边、**429** 重定向边（其中 **259** 条为 `Resolved`） |

---

## 四、不可变内存快照与多级倒排索引（`IcdKnowledgeSnapshot`）

在服务启动或热更新时，[KnowledgeSnapshotProvider.cs](file:///D:/CDSS_Google/src/ICD.Engine.Infrastructure/Snapshots/KnowledgeSnapshotProvider.cs) 从 SQL Server 加载全部 8 个激活数据集，构建为只读、线程安全的内存快照对象 [IcdKnowledgeSnapshot.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Models/IcdKnowledgeSnapshot.cs)。

### 4.1 快照核心结构设计

- **通用加载内核复用（`LoadTreeDataAsync`）**：`COMMON_INDEX`（9 列结构）与 `EXTERNAL_CAUSE_INDEX`（8 列外部原因索引表结构）共享同一套树形加载与内存构建逻辑，外因索引独立封装于 `IcdKnowledgeSnapshot.ExternalCauseSnapshot`。
- **只读高频查找结构**：使用不可变集合与冻结字典存放节点主键映射、父子邻接表、重定向图、节点编码表及术语映射表，避免运行时并发竞争与 GC 抖动。
- **多级 2-gram 倒排索引**：针对主导词、索引全称及临床编码名称建立字符 2-gram 倒排索引，支撑高频候选快速召回与模糊复合词片段匹配。
- **国临 V2.0 检验画像预解析**：加载 `CLINICAL_V2` 时对全部 35,867 条 `ClinicalCodeRuntime` 预执行 `TestEvidenceExtractor.Extract` 并缓存至 `TestEvidences`，支撑 Stage 2 下钻时零正则开销的双向检验画像比对。
- **大表排序下沉内存优化**：将 `IcdIndexNodeCode`、`IcdNeoplasmEntry`、`IcdDrugChemicalEntry`、`IcdAbortionEntry` 等全量读取的 `ORDER BY` 下沉至 C# 内存执行，根治 SQL Server `RESOURCE_SEMAPHORE` 内存授信等待超时。
- **幂等增量术语同步**：[MedicalTermSeedService.cs](file:///D:/CDSS_Google/src/ICD.Engine.Infrastructure/Services/MedicalTermSeedService.cs) 在每次启动或导入时执行 `SyncMissingSeedTermsAsync`，将 [DefaultMedicalDictionarySeed.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Models/DefaultMedicalDictionarySeed.cs) 中新增的词条与 5 类映射（`IndexSynonym`、`LeadTermAlias`、`CompoundExpand`、`ConditionalNode`、`PathogenStemAlias`）增量同步至线上库，确保代码字典更新即刻生效而不破坏人工维护词条。

---

## 五、端到端智能匹配流水线（Pipeline Architecture）

每一次诊断匹配均由 `ICDMatchingOrchestrator` 驱动，贯穿“解析 → 策略路由 → 多路径匹配/附表检索 → 语义验证与规则校验 → 临床版 V2.0 下钻 → 5 桶排序与状态判定”六个核心环节：

```mermaid
flowchart TD
    In["输入诊断文本 MatchRequestDto"] --> P["1. 诊断解析 P1-P6\n(RuleAndDictionaryDiagnosisParser)"]
    P --> R{"2. 策略路由\n(StrategyRouter)"}
    R --> S1["ABORTION\nAbortionStrategy"]
    R --> S2["DRUG_POISONING\nDrugPoisoningStrategy"]
    R --> S3["NEOPLASM\nNeoplasmStrategy"]
    R --> S4["EXTERNAL_CAUSE\nExternalCauseStrategy"]
    R --> S5["COMMON_ICD\nCommonIcdStrategy"]
    S1 -.->|"未命中回退"| S5
    S2 -.->|"非中毒L0保护 / 未命中回退"| S5
    S3 -.->|"未命中回退"| S5
    S4 -.->|"未命中回退"| S5
    S5 --> L["主导词生成 LeadTermGenerator\n-> 树匹配 IndexTreeMatcher\n(含同树See重定向/空节点穿透/倒置覆盖)"]
    L --> V["3. 路径语义验证\nPathSemanticValidator"]
    S1 & S2 & S3 & S4 --> V
    V --> Rule["4. 分类规则验证\nClassificationRuleValidator"]
    Rule --> Drill["5. 临床V2.0编码下钻\nClinicalCodeDrillDownService"]
    Drill --> Rank["6. 5桶排序与状态判定\nCandidateRanker & DetermineRequestStatus"]
    Rank --> Out["输出 MatchResponseDto\n(SubcategoryCandidateGroup + 证据链)"]
```

### 5.1 诊断解析流水线 P1–P6（`ICD.Engine.Parsing`）

1. **P1 字符与格式归一化**：全角转半角、去除冗余空白、剥离临床括号修饰与无意义连接词。
2. **P2 复合词扩展、统一检验证据抽取与防劈裂切分**：
   - **P2.1 统一检验证据抽取（[TestEvidenceExtractor.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Services/TestEvidenceExtractor.cs)）**：以 `TestEvidenceTaxonomy` 为单一事实来源抽取 `Microscopy / Culture / HistologyCytology / BacteriologyBroad / GeneralConfirmed` 5 大类证据，支持通用括号复合文法（如 `细胞学(组织学)(-)`）及无括号直陈写法（`痰涂片阳性/阴性`、`痰培养阳性/阴性`），并隔离泛化自由文本（如 `检查阴性`）；
   - **P2.2 / P2.32 短解剖词让渡带码 L0 与孤立复合叶根双轨拆解**：`ShouldDeferSiteToLongerRootNode` 防止 `<=3` 字且无同义词依赖的解剖词抢切后续带码 L0 完整疾病词；`TryDecomposeCompositeLeafRoots`（`P2.32`）对同分句存在前置病因/修饰且通过真实索引双锚定的孤立复合 L0 叶根（如 `气管狭窄`/`支气管狭窄`）保留原叶根作辅助参照同时派生 `部位 + 核心词` 双轨候选；
   - **P2.3 / P2.4 / P2.405b 最长子树覆盖保护、系统词防腰斩与尾字主导词补齐**：基于 `MedicalTermMapping`（`CompoundExpand`、`PathogenStemAlias`）切分实体并注册 `DrugSusceptibility`（药敏状态）；禁止短 L0 根词把更长真实子树词劈出孤立单字残片；`HasLongerUnmatchedSystemSiteAt` 保护 `XX系统` 不被短系统词截断；`P2.405b` 对前部已消费的复合诊断保留尾字独立中心主导词（如 `瘘`）。
3. **P3 语义角色标注与词性吸收**：划分主导词候选、解剖部位、病原体、病理性质、严重程度（含 `Severity` 单字前缀保护如“大”咯血中的“大”）、合并症/并发症与修饰后缀（包含“性”字后缀吸收逻辑）。
4. **P4 主导词与修饰要素结构化**：构建 `StructuredDiagnosisProfile`，分离核心疾病词与剩余待消费 Token。
5. **P5 修饰词归一与同义替换**：对齐临床用语与索引树习惯用语。
6. **P6 缺失维度补全（`CompleteMissingDimensions`）**：按检验证据大类（区分证实状态与具体方法、`Bacteriology` 与 `Histology` 互不反推）识别隐含但索引树要求区分的维度，供后续生成 `ConditionalCandidate`、亚目分流与跨亚目告警使用。

### 5.2 五大策略路由与优先级防错保护（`StrategyRouter`）

[StrategyRouter.cs](file:///D:/CDSS_Google/src/ICD.Engine.Matching/StrategyRouter.cs) 严格按照特定语义优先级进行路由决策：

> 路由优先级：**`ABORTION` → `DRUG_POISONING` → `NEOPLASM` → `EXTERNAL_CAUSE` → `COMMON_ICD`**

为防止专用附表“误吸”普通内外科病名诊断，架构内建了多项防护机制：
- **L0 非中毒主导词优先保护**：若普通索引树 0 级（L0）存在高置信度的非 `T36–T65` 中毒类直接病名主导词（如 `33167 肉毒中毒 A05.1`、`20173 酒精中毒 F10.2` 等 15 类带“中毒”字样非药物中毒病名），优先拦截或抑制盲目路由至药物中毒表。
- **生物/细菌毒素及短 Token 防护**：防止 `DrugPoisoningStrategy` 仅靠局部短字匹配将生物毒素或传染病误配入化学药剂表。
- **无痛回退与二次外因兜底**：`ICDMatchingOrchestrator` 在专用策略未产生有效候选时自动回退至 `COMMON_ICD`；当所有常规路由返回 `NoMatch` 且满足外因特征阈值（`>= 0.78m`）时，可触发 `EXTERNAL_CAUSE` 兜底检索。

### 5.3 普通 ICD 树匹配核心机制（`CommonIcdStrategy` & `IndexTreeMatcher`）

1. **多入口主导词生成（`LeadTermGenerator`）**：结合结构化剖面、同义映射（`LeadTermAlias`）与复合词根，生成带优先级权重的主导词集合。
2. **索引树检索（`IndexTreeMatcher`）**：
   - **同树跨枝 `See` 重定向**：遇到索引节点为 `See` 参照条目时，追踪 `IcdIndexRedirectEdge` 跳转至目标真实分支（如“大咯血”等复合/修饰跳转），并设置逗号切分防漂移保护。
   - **空编码中间节点穿透**：遇到如 `930 族` 等空编码中间节点时不提前终止，持续遍历其子节点完成病原体族别/亚型匹配。
   - **复合剩余 Token 与倒置路径提升**：当局部子分支节点组合能同时消费更多残余诊断要素时（`TryMatchCompositeRemainingTokens`），通过 `PromoteFullCoverageInvertedPathsOverBareRoots` 提升高覆盖率倒置路径的排名（解决“卡波西水疱样疹”类仅匹配单字裸根而压制高消费路径的问题）。
3. **病原体属种词尾剥离与别名匹配**：支持常见属种修饰语（如 `pneumoniae` / `aureus` 等复合菌名）识别为病原体而非并发脏器炎症，确保精确穿透至病原体亚型叶子节点；同时按检验证据大类（`EvidenceCategory` + `IsSpecificMethod`）严格区分具体证实方法与 `UnspecifiedMethodConfirmed`。
4. **受控现译名多跳转引与交叉引用扩展融合**：在 `ExpandRedirectTriggers` 中仅对 `RedirectType.CurrentTranslation` 落地后仍为无码/纯转引节点的分支透传下一跳（保留 2 跳及以上完整 `RedirectChain` 如 `结核瘤 → 结核球 → 结核`），并在 `PathSemanticValidator.ApplyRedirectExtensionSuppression` 中融合交叉引用扩展路径，抑制残缺中间节点默认码。
5. **解剖部位精确优先 + 受控多级上位与系统级隔离（[AnatomicalSiteHierarchy.cs](file:///D:/CDSS_Google/src/ICD.Engine.Application/Services/AnatomicalSiteHierarchy.cs)）**：精确解剖子部位及同级兄弟节点始终优先；仅当均未命中时，经 `TryMatchAnatomicalParentSite` 尝试受控多级上位容器（如 `颈椎→脊柱→骨`）及严格隔离的解剖系统映射（如 `泌尿生殖系统→泌尿生殖道`、`生殖系统→生殖器官`、`泌尿系统→泌尿器官`），对性别限定系统归类通用节点标注 `SystemScopeReview:`（保留 Bucket 1 并附人工核验），并通过 `IsParentSiteSubcategoryExcludedByClinicalV2` 动态防止把已有独立亚目的子部位误吸进上位“其他”亚目。
6. **证实状态双链透传与跨主导词扩展兼容**：树匹配在落实证实节点时显式记录 `[确认状态链]` 与汇合说明（支持前端双链泳道渲染），支持「作为…按部位编码」及含 `或/和/及` 并列节点的转引补连，并在同树 `See` 扩展病变概念（如 `腱→腱鞘炎`）时附加 `RedirectConceptReview:`。

### 5.4 语义验证、规则校验、临床下钻与 5 桶排序

1. **路径语义验证（`PathSemanticValidator`）**：执行跨主导词确认状态同步（`ApplyCrossLeadConfirmationSync` 前置于支配抑制作业并配合 `IsConfirmationConstraintNode` 防反杀）、具体器官（含 `IndexModifier`）严格支配上位系统路径（`ApplyOrganOverSystemSiteDominance`）、同码复合叶根去重与病因支配派生形态（`ApplyCompositeLeafAndEtiologyDominance`）、先天(Q章)×特定感染冲突拦截（`ApplyCongenitalInfectiousConflictGuard` 标 `SemanticConflict`）、检测未消费重要修饰词与待确认条件节点。
2. **分类规则校验（`ClassificationRuleValidator`）**：执行库内配置的 ICD 分类规则（如年龄/性别限制、星剑双码配对、合并编码提示），标记 `RulePending`。
3. **临床版 V2.0 编码下钻（`ClinicalCodeDrillDownService`）**：实现「**WHO 第三卷一级索引 + 国家临床版 V2.0 二级分流**」两层映射；基于 4 位亚目码，结合预解析检验画像双向比对（`HasTestEvidenceConflict` / `ScoreTestProfileOverlap`）、耐药与初复治特征及非精确匹配得分封顶机制，向 6 位扩展码（`.x00`/`.x01` 等）细粒度精准分流，并在 WHO 与国临存在跨亚目编排差异时触发精准跨亚目告警。
4. **5 桶排序与状态决策（`CandidateRanker` & `DetermineRequestStatus`）**：综合考量路径消费比例、精准路径一致性、同码多路径聚合度及冲突/条件惩罚，生成分级候选组并输出最终状态（`ExactPathMatch`、`MultiPathSameCode`、`ConditionalCandidate`、`RulePending`、`PartialPathMatch`、`SemanticConflict`、`MultipleCodeCandidates`、`NoMatch`）。

---

## 六、接口接入、CLI 工具、自动化测试与基准性能

### 6.1 服务端点与 CLI 工具

- **HTTP API 服务（`ICD.Engine.Api`）**：
  - 核心控制器包含 `MatchingController`（实时单条/批量诊断匹配）、`DatasetsController`（数据集版本与词条查询）、`AdminKnowledgeController`（知识导入与快照热刷新控制）。
  - 当前本地验证守护进程稳定运行于 `http://127.0.0.1:5088/`。
- **命令行管理工具（[Program.cs](file:///D:/CDSS_Google/src/ICD.Engine.ImportCli/Program.cs)）**：
  - 默认无参运行：导入 `CLINICAL_V2` 与 `COMMON_INDEX`。
  - `--import-phase2`：初始化 Phase 2 四张新附表 Schema，导入并激活 `NEO-V2.0`、`MORPH-V2.0`、`DRUG-V2.0`、`ABORT-V2.0`、`EXT-CAUSE-V2.0` 五套专病/外因知识库。
  - `--demo "<诊断名称>"`：命令行快速输出结构化 JSON 匹配结果与完整证据链。
  - `--benchmark-clinical-v2 [<outputXlsx>]`：对 35,867 条国家临床版 V2.0 诊断执行并发全量评测并导出多 Sheet 统计分析 Excel。

### 6.2 工程质量验证基线（最新全量验证状态）

- **2026-12-20 状态固定基线（R6.15.33，代码与 [bench-R6.15.33.xlsx](file:///D:/CDSS_Google/artifacts/bench-R6.15.33.xlsx) 一致，此后无源码改动）**：
  - **Release 全方案构建**：`dotnet build ICD.MultiPathEngine.slnx -c Release -p:NuGetAudit=false` —— 0 警告、0 错误。
  - **全量无过滤测试 123/123 通过**：`UnitTests` 28/28、`RuleTests` 3/3、`IntegrationTests` 90/90（3 m 35 s，日志 [fullsuite-20261220-integration.log](file:///D:/CDSS_Google/artifacts/fullsuite-20261220-integration.log)）、`PerformanceTests` 2/2（日志 [fullsuite-20261220-perf.log](file:///D:/CDSS_Google/artifacts/fullsuite-20261220-perf.log)）。
  - **API 重新部署**：`ICD.Engine.Api` 以最新程序集与新快照运行于 `http://127.0.0.1:5088/`，`/health` 200、Swagger 200、首页 200；[api-smoke-test.ps1](file:///D:/CDSS_Google/api-smoke-test.ps1) 全部通过，R5 ~ R6.15.33 抽查 8 例（`猪布氏菌感染→A23.2`、`狗布氏菌病→A23.3`、`副百日咳博德特杆菌性百日咳→A37.1`、`在胸水平的肌肉和肌腱损伤→S29.0`、`泌尿生殖系结核的后遗症→B90.1`、`十二指肠狭窄→K31.5`、`妊娠合并呼吸系统疾病→O99.5`、`上颌窦曲霉菌病→B44.8`）首位全部符合。
  - **全量 35,867 条评测**：0 异常，并发匹配 14.19 s（Avg 4.16 ms / P50 1 ms / P95 16 ms）。

| 指标 | 命中数 | 全部记录占比 | 纯编码占比 |
| :--- | ---: | ---: | ---: |
| 亚目 Top1 | 19,265 | 53.71% | 53.73% |
| 亚目 TopN | 20,403 | 56.89% | 56.90% |
| 国临 V2.0 Top1 | 19,830 | 55.29% | 55.30% |
| 国临 V2.0 TopN | 20,954 | 58.42% | 58.44% |
| 三位类目 Top1 | 22,906 | 63.86% | 63.88% |
| 有候选 / 无候选 | 34,184 / 1,683 | 95.31% / 4.69% | — |
| 触发人工复核 | 26,492 | 73.86% | — |

  - **已知待办（详见 12-17 工作记录）**：1,683 条无候选（其中 502 条核心疾病未解析）；损伤主导词下 TopN 未命中 333 条（组织类 113 条）；`A49.8` / `G04.8` 长尾；AI 语义辅助模块未实现；评测为码表回归，未经独立临床样本验证。

#### 历史基线（保留供对照）

- **全方案编译**：`dotnet build D:\CDSS_Google\ICD.MultiPathEngine.slnx --no-restore` —— **13 个工程全部通过，0 警告、0 错误**。
- **自动化测试（串行防共享表竞态模式 `-- xUnit.ParallelizeTestCollections=false`）**：**62 / 62 全部通过**（`UnitTests` 12/12、`RuleTests` 3/3、`PerformanceTests` 2/2、`IntegrationTests` 45/45）。
- **最新全量 35,867 条基准评测（[Phase2_PathogenSubtypes.xlsx](file:///D:/CDSS_Google/output/国家临床版ICD10_V2.0_全量智能匹配评测对照表_Phase2_PathogenSubtypes.xlsx)）**：
  - **执行稳定性**：35,867 条 **0 异常**，总匹配耗时 **25.23 秒**，平均单条 **7.86ms**，**P50 = 5ms**，**P95 = 26ms**。
  - **核心准确率**：
    - 亚目码（4 位）Top 1 准确率：**50.36%**（18,063 条；纯编码行 Top 1 为 **50.38%**）
    - 亚目码（4 位）Top N 召回率：**53.24%**（19,095 条）
    - 临床扩展码（6 位）Top 1 准确率：**51.82%**（18,587 条）
    - 临床扩展码（6 位）Top N 召回率：**54.77%**（19,643 条）
    - 三位数类目（Cat3）Top 1 准确率：**60.89%**（21,840 条）
    - 有合法候选覆盖率：**94.44%**（33,874 条）；无匹配（`NoMatch`）降至 **5.56%**（1,993 条）。

- **2026-12-15 最新全量 35,867 条验证基线（[bench-TB-ANAT-HIERARCHY-AFTER.xlsx](file:///D:/CDSS_Google/artifacts/bench-TB-ANAT-HIERARCHY-AFTER.xlsx)，详见 [2026-12-15 工作记录](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_专项改造与泛化优化工作记录_20261215.md)）**：
  - **执行稳定性与测试规模**：35,867 条 **0 异常**，并发总耗时 **21.08 秒**，平均单条 **6.49ms**，**P50 = 3ms**，**P95 = 25ms**；自动化回归测试扩充至 **82 项**（`UnitTests` 20、`RuleTests` 3、`IntegrationTests` 57、`PerformanceTests` 2），全量演进零回退。
  - **最新核心准确率（较 2026-12-08 V2.2 初版累计净增：亚目 Top1 `+181`、国临 Top1 `+225`）**：
    - 亚目码（4 位）Top 1 准确率：**50.87%**（18,244 条；纯编码行 Top 1 为 **50.88%**）
    - 亚目码（4 位）Top N 召回率：**53.54%**（19,202 条；纯编码行 Top N 为 **53.55%**）
    - 临床扩展码（6 位）Top 1 准确率：**52.45%**（18,812 条；纯编码行 Top 1 为 **52.47%**）
    - 临床扩展码（6 位）Top N 召回率：**55.07%**（19,752 条；纯编码行 Top N 为 **55.09%**）
    - 三位数类目（Cat3）Top 1 准确率：**61.25%**（21,970 条；纯编码行 Top 1 为 **61.27%**）
    - 有合法候选覆盖率：**94.45%**（33,875 条）；无匹配（`NoMatch`）降至 **5.55%**（1,992 条）。

- **2026-12-16 最新全量 35,867 条验证基线（[bench-TB-GENITOURINARY-FINAL.xlsx](file:///D:/CDSS_Google/artifacts/bench-TB-GENITOURINARY-FINAL.xlsx)，详见 [2026-12-16 工作记录](file:///D:/CDSS_Google/doc/ICD10多策略多路径智能匹配引擎_专项改造与泛化优化工作记录_20261216.md)）**：
  - **执行稳定性与测试规模**：35,867 条 **0 异常**，并发总耗时 **30.03 秒**，平均单条 **9.08ms**，**P50 = 3ms**，**P95 = 22ms**；自动化测试全库扩充至 **89 项**（`UnitTests` 22、`RuleTests` 3、`PerformanceTests` 2、`IntegrationTests` 62，本次 Release 实测 `UnitTests 22/22`、`RuleTests 3/3`、`PerformanceTests 2/2` 及非 15 标杆过滤集成集 `61/61` 全部通过）。
  - **最新核心准确率（较 2026-12-15 基线净增 `+59` / 较 2026-12-08 V2.2 初版累计净增：亚目 Top1 `+240`、国临 Top1 `+284`）**：
    - 亚目码（4 位）Top 1 准确率：**51.03%**（18,303 条；纯编码行 Top 1 为 **51.05%**）
    - 亚目码（4 位）Top N 召回率：**53.68%**（19,254 条；纯编码行 Top N 为 **53.70%**）
    - 临床扩展码（6 位）Top 1 准确率：**52.61%**（18,871 条；纯编码行 Top 1 为 **52.63%**）
    - 临床扩展码（6 位）Top N 召回率：**55.22%**（19,804 条；纯编码行 Top N 为 **55.23%**）
    - 三位数类目（Cat3）Top 1 准确率：**61.37%**（22,011 条；纯编码行 Top 1 为 **61.39%**）
    - 有合法候选覆盖率：**94.49%**（33,892 条）；无匹配（`NoMatch`）降至 **5.51%**（1,975 条）。
