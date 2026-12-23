# ICD 多策略多路径智能匹配引擎 — 第一阶段详细设计与开发实施方案（V2.1）

> **文档定位**：第一阶段唯一权威开发基线（Single Source of Truth）  
> **版本**：`V2.1-Executable-Baseline`（整合 V1.1 工程架构与 V2.0 普通内核基线，消除全部文档冲突并基于真实 Excel 数据实测校准）  
> **技术基线**：`.NET 10 LTS (SDK 10.0.x)` + `ASP.NET Core Web API` + `SQL Server 2022` + `进程内不可变内存快照`  
> **核心数据资产**：`knowledge/ICD诊断索引表.xlsx`（51,268 条）+ `knowledge/国家临床版ICD-10疾病编码2.0(2022汇总版).xlsx`（35,867 条）  
> **历史基线保留**：`ICD多路径智能匹配引擎_独立底层设计与实施方案_V1.1.md` 与 `ICD多策略多路径智能匹配引擎V2.0_普通ICD基础内核详细设计说明书_1.0.md` 保留作为参考，凡与本文档冲突处，**一律以本文档 V2.1 为准**。

---

## 零、V1.1 与 V2.0 冲突裁决与演进说明

为防止开发团队在阅读两份历史文档时产生歧义，本表固化全部架构裁决：

| 冲突/遗漏项 | V1.1 方案 | V2.0 方案 | V2.1 权威裁决（开发强制执行） |
|---|---|---|---|
| **编码输出模式** | 仅索引亚目码 + 笼统分类表 | 仅索引亚目码（漏掉国家临床版 2.0） | **二段式落码**：第一段沿《ICD诊断索引表》定位 3/4 位标准亚目码并保留完整 `SourceId` 路径证据；第二段在选定亚目码范围内结合《国家临床版 2.0》与未映射修饰词受控下钻至 6~11 位临床扩展码（API 同时返回双层结果）。 |
| **数据库表命名与结构** | 下划线命名 27 张表（`ParentId/NodeText`） | 大驼峰命名 8 张表（5 张表缺字段） | **统一采用 PascalCase 规范**，第一阶段落地 13 张核心表完整可执行 DDL（第 5 章，含预解析转引边 `IcdIndexRedirectEdge` 与节点语义标签 `IcdIndexNodeSemanticTag`）；`Code` 改用 `nvarchar(150)` 防 `†` 乱码及 69 字符截断，并拆分子表 `IcdIndexNodeCode`。 |
| **运行时查询与中间件** | 强推 ES + 向量库 + Redis + RabbitMQ | `IMemoryCache` + EF Core / Dapper | **第一阶段仅强依赖 .NET 10 + SQL Server 2022**；51,268 条索引树与 35,867 条临床版全量加载至进程内**不可变只读内存快照**（`Interlocked.Exchange` 原子切换，P95 ≤ 100ms）；ES/向量/Redis/NLP/LLM 仅定义可插拔 Adapter 接口，Phase 2 按需开启。 |
| **REST API 契约** | `POST /api/v1/icd/matching`，状态 7 项 | `POST /api/v1/icd/match`，状态 9 项 | 统一采用 **`POST /api/v1/icd/match`**（同时兼容保留 `/api/v1/icd/matching` 路由别名），并将状态拆分为**请求级 `RequestStatus`** 与**候选组级 `CandidateDecisionStatus`** 两层正交枚举。 |
| **评分与排序体系** | 6 维加权百分比总分（黑盒） | 4 维置信度，反对单一总分 | **废除黑盒加权总分**，采用**5 级硬性分桶（规则否决优先）+ 桶内可解释特征元组排序**，并输出分维度置信度向量。 |
| **`.9` 具体性复核** | 第七章专节设计 | 未纳入主流程（但案例 005 涉及） | **纳入分类规则验证器标准阶段**，作为 `SpecificityReview` 规则类型在第一段后、第二段前执行，不得机械将 `.9` 转为 `.8`。 |
| **多策略扩展口** | 内置普通 + 肿瘤 + 多部位路由 | 仅普通内核，未定策略抽象 | 第一阶段在 `Matching` 与 `Rules` 层定义 **`IMatchingStrategy` 与 `IStrategyRouter`**，默认仅注册 `CommonIcdStrategy`，确保 Phase 2 接入肿瘤/外因/流产/毒物时核心编排器零重构。 |
| **索引文本真实清洗** | 假设已规范化 | 误认为 `索引名称` 已清洗 | **实测确认 `索引名称` 仍含前导 `－`、`(...)`、`[...]`、`NEC`、`见/另见/现译名`**，第 4 章给出确定性导入解析流水线。 |

---

# 一、建设目标、开发边界与强制约束

## 1.1 第一阶段核心建设目标

构建一个可独立部署、严格可验证、全链路可审计的普通 ICD 基础匹配内核服务，实现以下端到端主链路：

```text
自然语言诊断输入
  → [P1~P6] 文本标准化与结构化要素/关系解析
  → [Stage 1] 多主导词生成 + 真实索引树多路径扩展 + 转引展开 + 语义一致性校验
  → [Rule Gate] 分类表规则验证（排除/包含/附加/双重/顺序/.9复核/RulePending）
  → [Stage 2] 国家临床版 2.0 受控下钻 + 同3位类目只读交叉印证
  → [Decision] 硬分桶排序 + 证据链构建 + 审计持久化
```

## 1.2 第一阶段严格边界（In-Scope vs Out-of-Scope）

### 必须交付（In-Scope）
1. **统一知识导入与质检中心**：完整支持《ICD诊断索引表.xlsx》（51,268 行）与《国家临床版ICD-10疾病编码2.0(2022汇总版).xlsx》（35,867 行）版本化导入，离线完成转引图谱预解析（`IcdIndexRedirectEdge`）、节点语义标签自动初标（`IcdIndexNodeSemanticTag`）、可审核体检报告生成及冷启动词表反哺；完成其余 5 份专业 Excel 的导入接口抽象（`IIndexImporter`）与表结构预留。
2. **进程内不可变内存快照引擎**：启动时及版本发布后自动从 SQL Server 加载全部索引节点、拆分的编码子表、闭包/邻接表、临床版 2.0 与已审核规则到只读内存对象，保证单次匹配零数据库查询阻塞。
3. **纯规则+词典确定性解析器**：不依赖 GPU 或外部大模型即可完成 TC-STD-001 至 TC-STD-014 及同类普通诊断的 P1~P6 解析，显式区分 6 种缺失/否定状态。
4. **真实索引树全路径匹配器**：支持任意深度遍历、空编码节点穿透、空编码叶节点禁继承、乱序修饰词消费、`见/另见/另见情况/现译名` 防环转引、同编码多路径证据归并、不同编码竞争保留。
5. **离线+运行时语义错挂防御**：识别并拦截如 `42744 肠病毒 → 42745 肠病原性` 的父子跨属错挂，标为 `SemanticConflict`。
6. **分类表规则引擎与 `RulePending` 护栏**：支持 JSON DSL 规则配置、`.9` 具体性复核；对于缺少第一卷官方依据的组合/顺序/双重编码，强制输出 `RulePending`，严禁默认放行。
7. **二段式临床版 2.0 受控下钻**：仅在第一段通过校验的 3/4 位亚目码前缀内，利用核心疾病与未映射修饰词（如“增殖型”“慢性隐匿型”）下钻匹配临床版 2.0，严防跨章/跨类目文本撞车（如 `012A` 误中眼科 `H59.800x022`）。
8. **全量审计与自动化回归**：记录每次匹配的版本元组与证据链，内置 TC-STD-001 至 TC-STD-014（含 012A/012B 共 15 组用例）自动化集成测试。

### 明确不做（Out-of-Scope）
1. 第一阶段**不启用**肿瘤、流产、药物与化学制剂、损伤外因四大专业策略实现（仅保留策略路由枚举与接口）。
2. **严禁**以大模型或向量相似度直接生成/决定最终 ICD 编码；模型不可造出不存在的 `SourceId` 或临床版编码。
3. **严禁**通过关键字拆词拼接多个编码；**严禁**跳过树父子关系在任意层级间跳跃组合。
4. **严禁**将“未提及”自动推导为阴性、无并发症、先天性（见“新生儿”）或手术伤口感染（见“术后”）。
5. **严禁**在代码中硬编码任何测试案例的 `SourceId` 路径或标准答案。

## 1.3 十五条开发强制约束（红线清单）

1. **多主导词入口**：单次诊断至少保留 Top-N（默认 5）个主导词候选并行检索，禁止因首路径命中而截断。
2. **真实父链回溯**：路径必须通过 `SourceId ↔ ParentSourceId` 真实关系构造，禁止拆分 `FullPath` 字符串充当路径节点。
3. **路径严格隔离**：禁止把路径 A 的疾病与路径 B 的修饰词人为拼接成新路径；跨路径组合仅能由分类规则引擎裁决。
4. **空编码双约束**：空编码中间节点必须允许向下穿透；空编码叶节点**绝不允许**继承父节点编码。
5. **转引保留完整链**：`见/另见/另见情况/现译名` 必须记录源节点与目标路径的完整转引链，并设置最大跳转深度（默认 3）和访问集防环。
6. **不完整编码禁直出**：带 `.-`（如 `W94.-`）或不足法定编码位数且无临床版有效子码时，标记 `IncompleteCode`，禁止直接作为最终可报编码。
7. **剑号/星号成对保留**：`†/*` 或 `+/`* 双编码必须同时保留主码（剑号 `†`/`+`）与附加码（星号 `*`）及顺序，禁止丢失一方。
8. **规则否决高于任何分数**：命中 `Excludes1`、病原体跨属冲突或条件否定（如 `痰涂片(-)` 否决 `A15.0`）时，必须硬性排除或降级，不允许靠文本相似度翻盘。
9. **`.9` 复核防机械替换**：命中 `.9` 后必须按官方规则检验具体子码或 `.8` 定义，无明确依据时保持 `.9` 或转人工复核。
10. **二段式范围锁定**：第二段下钻默认严格限定在第一段命中亚目码集合内；同 3 位类目跨亚目提示仅作 `ClinicalCrossCheckAlert` 辅助提示，不直接替代第一段结果。
11. **异常树禁静默篡改**：发现索引树语义错挂时，保留原始 Excel 数据不变，通过 `IndexDataQualityIssue` 标记并隔离。
12. **缺失状态 6 态严格区分**：`PresentPositive`、`PresentNegative`、`NotPerformed`、`NotMentioned`、`Unknown`、`NotApplicable`，符号 `+`/`-` 仅作用于明确绑定的检查实体。
13. **未映射修饰词全保留**：如“慢性”“隐匿型”“增殖型”“复治”在索引层未命中时，必须进入 `UnmappedModifiers` 传递至临床版下钻与最终响应。
14. **五维版本可复现**：每次审计必须绑定 `IndexDatasetVersion` + `ClinicalDatasetVersion` + `TermDictVersion` + `RuleSetVersion` + `EngineVersion`。
15. **证据缺失禁定案**：未加载对应分类规则的组合编码/双重编码/顺序裁决，一律输出 `RulePending`。

## 1.4 缺失信息与否定状态模型（全局统一）

| 枚举值 | 编码含义 | 触发文本示例 | 下游匹配约束 |
|---|---|---|---|
| `PresentPositive` | 明确存在或检查阳性 | `痰镜检(+)`、`培阳`、`确诊` | 允许满足阳性前置条件节点（如 `A15.0`、`A15.1`） |
| `PresentNegative` | 明确不存在或检查阴性 | `痰镜检(-)`、`涂阴`、`无并发症` | **硬性否决**要求该项阳性的路径；支持阴性专用路径（如 `A16.0`） |
| `NotPerformed` | 明确未执行检查/操作 | `未做痰培养`、`未行病理检查` | 仅可命中明确描述“未做检查”节点（如 `18852 A16.1`） |
| `NotMentioned` | 诊断文本未提及 | 仅写 `痰培养(+)` 时的“痰镜检” | 严禁等价为阴性或未做；若节点要求“**仅**被培养”，降级为 `ConditionalCandidate` |
| `Unknown` | 维度存在但值不明确 | `显微镜检证实`（未说明痰或组织） | 保留关联分支并列竞争（如 `A15.0` 与 `A15.2`），触发澄清提示 |
| `NotApplicable` | 当前疾病不适用该维度 | 非手术诊断的“手术侧别” | 不参与覆盖度惩罚 |

---

# 二、总体技术架构与运行机制

## 2.1 技术栈选型（Phase 1 vs Phase 2 演进边界）

| 架构层次 | Phase 1 强制技术基线 | Phase 2 可选插拔扩展（保留接口） | 职责说明 |
|---|---|---|---|
| **运行时与 Web** | `.NET 10 LTS (SDK 10.0.x)` / ASP.NET Core | 同左 | 控制器、中间件、鉴权、Swagger/OpenAPI |
| **权威持久化** | `SQL Server 2022` + `EF Core 10` + `Dapper` | 同左 | 版本化知识库、规则 DSL、全量审计与人工复核 |
| **运行时查询引擎** | **进程内不可变内存快照** (`FrozenDictionary` + `Aho-Corasick`) | `Redis`（分布式结果缓存） | 零锁只读检索、P95 ≤ 100ms、支持热更新 |
| **全文与向量召回** | `MemoryExactAndFuzzyRetriever`（内存倒排 + 编辑距离） | `Elasticsearch / OpenSearch` + `Qdrant / BGE-M3` | `IIndexRetriever` 多路召回接口统一抽象 |
| **语义解析与 AI** | `RuleAndDictionaryDiagnosisParser`（确定性规则+词典） | `Python FastAPI (MacBERT/NER)` + `本地 Qwen LLM` | `IDiagnosisParser` 组合管道，模型仅作候选补充 |
| **Excel 导入** | `ClosedXML` 或 `ExcelDataReader`（流式读取） | 后台作业队列 (`RabbitMQ` 可选) | 7 份知识资产版本化解析入库 |
| **可观测性与测试** | `Serilog` + `OpenTelemetry` + `xUnit` + `FluentAssertions` | Prometheus + Grafana 看板 | 链路追踪、回归门禁 |

## 2.2 二段式落码总体架构图

```mermaid
flowchart TD
    A["API 请求: POST /api/v1/icd/match"] --> B["文本预处理与偏移映射 (P1)"]
    B --> C["词典切分与属性/关系/缺失态解析 (P2-P6)"]
    C --> D{"策略路由器 IStrategyRouter"}
    D -->|"Phase 1 默认"| E["普通 ICD 策略 CommonIcdStrategy"]
    D -.->|"Phase 2 预留"| F["肿瘤/外因/流产/毒物策略"]

    E --> G["生成 Top-N 主导词候选 (默认 N=5)"]
    G --> H["Stage 1: 真实索引树多路径检索与乱序修饰词扩展"]
    H --> I["转引展开 (见/另见/现译名) 与环路检测"]
    I --> J["路径语义一致性校验 (拦截跨属错挂 Suspect)"]
    J --> K["同编码路径归并 + 竞争编码保留"]
    K --> L["分类规则验证器 (.9复核 / 排除 / 双重 / RulePending)"]
    L --> M["Stage 2: 国家临床版 2.0 受控下钻 (锁定第一段亚目码)"]
    M --> N["同3位类目只读交叉印证 (仅生成 Alert)"]
    N --> O["5级硬分桶排序 + 置信度向量组装"]
    O --> P["写 MatchAuditRecord + 返回全量可解释 JSON"]

    S1[("SQL Server 2022 权威库")] -->|"启动预热 / 发布热切换"| S2["进程内只读快照 IcdKnowledgeSnapshot"]
    S2 --> C
    S2 --> H
    S2 --> L
    S2 --> M
```

## 2.3 进程内不可变内存快照与热更新机制

实测表明，《ICD诊断索引表》（51,268 行）与《国家临床版 2.0》（35,867 行）全量加载至 .NET 进程内存约占 **45~65 MB**。Phase 1 严禁在每次匹配请求中通过 EF Core 对 SQL Server 发起递归或循环查询，统一采用 **`IcdKnowledgeSnapshot` 不可变快照模式**：

1. **数据结构**：
   - `NodesBySourceId`：`FrozenDictionary<int, IndexNodeRuntime>`（`O(1)` 回溯父链）
   - `ChildrenByParentId`：`FrozenDictionary<int, ImmutableArray<IndexNodeRuntime>>`（`O(1)` 子节点枚举）
   - `RedirectEdgesBySourceId`：`FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>>`（`O(1)` 获取已预解析且未被人工否决的转引有向边及跨专业表指针）
   - `SemanticTagsBySourceId`：`FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>>`（`O(1)` 获取节点级语义约束与关系标签，如 `ExposureMode`、`TaxonClass`、`TestConstraint`、`ClinicalConstraint`、`RelationConnector`）
   - `IndexTermInvertedMap`：规范中文词、去括号词、同义词、`[...]` 别名、英文词倒排表
   - `ClinicalBySubcategoryPrefix`：`FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>`（按 3/4 位亚目如 `A01.0`、`A15.1` 索引）
   - `ClinicalByCategory3`：`FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>`（按 3 位类目如 `A04` 索引，专供只读交叉印证）
   - `RulesByTargetCode`：已激活的 `IcdClassificationRule` 索引
   - `TermAutomaton`：基于双数组 Trie 或 Aho-Corasick 构建的医学词典自动机
2. **线程安全与请求隔离**：
   - 单个 HTTP 请求在入口处调用 `var snapshot = _snapshotProvider.Current;` 获取一次快照引用，整个请求生命周期内基于同一份不可变快照执行，确保**同一请求内数据版本绝对一致**。
3. **零停机热更新**：
   - 管理员导入新版本知识库或发布新规则并点击激活后，后台 `SnapshotBuilderService` 在独立异步任务中加载新版本构造完整 `IcdKnowledgeSnapshot` 并预热自动机，校验通过后通过 `Interlocked.Exchange(ref _current, nextSnapshot)` 原子替换指针，旧快照由 GC 在现存请求结束后自动回收。

## 2.4 可插拔扩展接口体系（Phase 2 平滑演进保障）

```text
IDiagnosisParserPipeline
  ├── RuleAndDictionaryParser (Phase 1 必选, Priority=100)
  └── [Phase 2] NerModelParser / LocalLlmAssistParser (Priority=200, 仅补充未解析碎片, 禁止覆盖高确定性规则)

IIndexRetriever
  ├── MemoryExactAndAliasRetriever (Phase 1 必选)
  ├── MemoryTokenInvertedRetriever (Phase 1 必选, 替代基础关键词匹配)
  └── [Phase 2] ElasticsearchBm25Retriever / VectorEmbeddingRetriever

IStrategyRouter
  ├── CommonIcdStrategy (Phase 1 唯一激活)
  └── [Phase 2] TumorStrategy / ExternalCauseStrategy / AbortionStrategy / DrugPoisoningStrategy
```

---

# 三、.NET 10 解决方案结构与核心 C# 代码契约

## 3.1 工程目录与严格单向依赖关系

锁定本机已验证的 SDK 基线 `.NET 10.0`（`global.json` 指定 `10.0.100` 及以上补丁滚动，`<TargetFramework>net10.0</TargetFramework>`）。

```text
ICD.MultiPathEngine.sln
├── global.json
├── Directory.Build.props                    # Nullable=enable, ImplicitUsings=enable, TreatWarningsAsErrors=true
├── src/
│   ├── ICD.Engine.Domain/                   # 无任何外部基础设施依赖：实体、枚举、值对象、领域异常、纯接口定义
│   ├── ICD.Engine.Application/              # 依赖 Domain：编排器、DTO、FluentValidation、策略接口、快照契约
│   ├── ICD.Engine.Parsing/                  # 依赖 Domain, Application：P1~P6 预处理、Aho-Corasick词典解析、关系抽取
│   ├── ICD.Engine.Matching/                 # 依赖 Domain, Application：主导词、索引树遍历、乱序修饰词扩展、转引、临床版下钻、排序
│   ├── ICD.Engine.Rules/                    # 依赖 Domain, Application：JSON DSL规则解释器、.9复核、语义错挂校验、冲突仲裁
│   ├── ICD.Engine.Infrastructure/           # 依赖 Domain, Application：SQL Server (EF Core 10 + Dapper)、Excel 导入、内存快照构建、审计仓储
│   ├── ICD.Engine.AI/                       # 依赖 Domain, Application：Phase 1 提供 Null/Stub 实现；Phase 2 接 Ollama/FastAPI/Vector
│   └── ICD.Engine.Api/                      # 依赖上述全部：Controllers、DI装配、Swagger、Serilog、健康检查、全局异常处理
└── tests/
    ├── ICD.Engine.UnitTests/                # 解析器、树遍历、规则 DSL、临床版下钻纯单测
    ├── ICD.Engine.RuleTests/                # 规则仲裁、.9复核、TC-STD 规则夹具测试
    ├── ICD.Engine.IntegrationTests/         # 基于真实 Excel 导入 + SQL Server/Testcontainers + TC-STD-001~014 端到端回归
    └── ICD.Engine.PerformanceTests/         # BenchmarkDotNet 内存快照基准 + 100 并发压测脚本
```

**依赖禁令**：`Parsing`、`Matching`、`Rules` 三大核心域互不直接引用，全部通过 `Application` 中定义的领域模型与接口交互；禁止将 EF Core `DbContext` 注入 `Matching` 或 `Rules`。

## 3.2 核心枚举与领域状态契约（`ICD.Engine.Domain/Enums`）

```csharp
namespace ICD.Engine.Domain.Enums;

/// <summary>缺失信息与临床确认状态（6态模型）</summary>
public enum ClinicalAssertionStatus
{
    PresentPositive = 1,
    PresentNegative = 2,
    NotPerformed = 3,
    NotMentioned = 4,
    Unknown = 5,
    NotApplicable = 6
}

/// <summary>索引节点类型（导入清洗时确定）</summary>
public enum IndexNodeType
{
    LeadTerm = 1,            // Level = 0 主导词
    Modifier = 2,            // 修饰词/亚目节点
    RelationConnector = 3,   // 空编码关系节点（如：由于、伴有、确定的、按照菌株）
    RedirectOnly = 4,        // 仅转引（无直属编码且含 见/另见/现译名）
    CodeTerminal = 5         // 叶子编码节点
}

/// <summary>转引指令类型</summary>
public enum RedirectType
{
    None = 0,
    See = 1,                 // - 见 ... （强制转引，当前节点无编码）
    SeeAlso = 2,             // 另见 ... （辅助并列转引）
    SeeCondition = 3,        // 另见情况 ...
    CurrentTranslation = 4   // - 现译名 ... （旧译名映射到标准主导词）
}

/// <summary>编码形式（从索引编码字段解析）</summary>
public enum IcdCodeForm
{
    None = 0,
    Single = 1,              // 普通单编码，如 A02.0
    DaggerStarPair = 2,      // 剑号+星号双编码，如 A01.0† J17.0*
    Incomplete = 3           // 不完整编码，如 W94.-
}

/// <summary>路径语义一致性校验状态</summary>
public enum PathSemanticStatus
{
    Valid = 1,
    Conditional = 2,         // 条件未完全证伪或未提及（如 仅被培养 但 痰涂片=NotMentioned）
    Suspect = 3,             // 数据质量存疑（如 42744 肠病毒 -> 42745 肠病原性）
    Invalid = 4              // 明确语义冲突（如 痰涂片(-) 撞 A15.0，或 无败血症 撞 A41.4）
}

/// <summary>规则验证状态</summary>
public enum RuleValidationStatus
{
    Passed = 1,              // 已有官方规则且全部通过
    Failed = 2,              // 被 Excludes1 等硬性规则否决
    RulePending = 3,         // 缺少第一卷组合/顺序/附加编码规则，待核验
    ManualReviewRequired = 4 // 规则要求人工确认（如 .9 vs .8 边界）
}

/// <summary>候选编码组决策状态</summary>
public enum CandidateDecisionStatus
{
    ExactPathMatch = 1,          // 完整路径 + 语义有效 + 规则通过
    MultiPathSameCode = 2,       // 多条独立路径归并至同一编码
    ConditionalCandidate = 3,    // 缺少关键前提属性/检查状态
    MultipleCodeCandidates = 4,  // 不同编码均有有效证据形成竞争
    PartialPathMatch = 5,        // 仅匹配到部分父子路径
    UnmappedModifierPending = 6, // 存在未在索引或临床版消费的关键临床修饰词
    SemanticConflict = 7,        // 索引树疑似错挂或路径冲突
    RulePending = 8,             // 索引匹配完成，但分类表组合/顺序规则未加载
    RejectedByRule = 9           // 被硬性规则否决（仅当 includeRejected=true 时调试返回）
}

/// <summary>API 请求级汇总状态</summary>
public enum RequestMatchStatus
{
    Success = 1,
    Ambiguous = 2,
    NeedReview = 3,
    RulePending = 4,
    Partial = 5,
    NoMatch = 6,
    InvalidInput = 7
}
```

## 3.3 核心接口签名（`ICD.Engine.Application/Interfaces`）

```csharp
namespace ICD.Engine.Application.Interfaces;

public interface IICDMatchingOrchestrator
{
    Task<MatchResponseDto> MatchAsync(MatchRequestDto request, CancellationToken ct);
    Task<DiagnosisParseResult> ParseOnlyAsync(string diagnosisText, PatientContextDto? context, CancellationToken ct);
}

public interface IDiagnosisParserPipeline
{
    Task<DiagnosisParseResult> ParseAsync(string diagnosisText, PatientContextDto? context, IcdKnowledgeSnapshot snapshot, CancellationToken ct);
}

public interface IStrategyRouter
{
    IMatchingStrategy Route(DiagnosisParseResult parseResult, MatchOptionsDto options);
}

public interface IMatchingStrategy
{
    string StrategyCode { get; } // e.g. "COMMON_ICD"
    Task<StrategyExecutionResult> ExecuteAsync(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options,
        CancellationToken ct);
}

public interface ILeadTermGenerator
{
    IReadOnlyList<LeadTermCandidate> Generate(DiagnosisParseResult parseResult, IcdKnowledgeSnapshot snapshot, int maxCandidates);
}

public interface IIndexTreeMatcher
{
    IReadOnlyList<IndexMatchPath> SearchAndExpand(
        IReadOnlyList<LeadTermCandidate> leadTerms,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchingLimitsOptions limits);
}

public interface IPathSemanticValidator
{
    PathSemanticValidation Validate(IndexMatchPath path, DiagnosisParseResult parseResult, IcdKnowledgeSnapshot snapshot);
}

public interface IClassificationRuleValidator
{
    RuleValidationBatchResult Validate(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot);
}

public interface IClinicalCodeDrillDownService
{
    ClinicalDrillDownResult DrillDown(
        IReadOnlyList<SubcategoryCandidateGroup> validatedGroups,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        bool enableCrossCheckAlert);
}

public interface IKnowledgeSnapshotProvider
{
    IcdKnowledgeSnapshot Current { get; }
    Task ReloadAsync(CancellationToken ct);
}
```

---

# 四、真实知识库剖析与确定性数据导入清洗规范

## 4.1 工作区 7 份 Excel 实测结构画像

经直接扫描 `D:\CDSS_Google\knowledge\` 下的真实工作簿，各资产结构与 Phase 1 处理策略如下：

| 文件名 | Sheet 名 | 数据行数 | 列结构与实测特征 | Phase 1 处理策略 |
|---|---|---|---|---|
| `ICD诊断索引表.xlsx` | `ICD索引整理` | **51,268** | 9 列：`序号/索引原始名称/索引原始英文名称/索引名称/索引编码/索引级别/父节点/完整索引名称/主导词状态`。层级 `0~6`；空码 5,790；`†*` 双码 2,609；`.-` 不完整码 444；分号多组码 168（最长 **69 字符**）；无重复 ID、无孤儿节点。 | **全量导入**至 `IcdIndexNode` + `IcdIndexNodeCode` + `IcdIndexNodeClosure`，加载入内存快照。 |
| `国家临床版ICD-10疾病编码2.0(2022汇总版).xlsx` | `ICD-10临床版2.0` | **35,867** | 7 列：`章节序号/章节名称/分类码/疾病诊断编码/疾病名称/码段长度/层级`。编码 35,856 条，类目 11 条；长度 4~18 位；星剑码 1,392 条（使用 `+` 与 `*`）；去重 4 位亚目码前缀 **9,966 个**。 | **全量导入**至 `IcdClinicalCode`，建立 4 位亚目码和 3 位类目内存索引。 |
| `损伤的外部原因索引.xlsx` | `Sheet1` | 2,880 | 8 列父子树结构，**注意根节点 `父节点` 为 `NULL`（非 `0`）**，大量 `W94.-` 不完整码。 | Phase 1 仅定义 `ExternalCauseTreeImporter` 适配接口，暂不接入匹配路由。 |
| `肿瘤索引表.xlsx` | `Sheet1` | 1,534 | **两行合并表头交叉矩阵**（恶性原发 / 恶性继发 / 原位 / 良性 / 动态未定或未知）。 | 定义 `MatrixImporter` 接口，Phase 2 实现。 |
| `药物和化学制剂表.xlsx` | `Sheet1` | 5,610 | **两行合并表头交叉矩阵**（第19章/意外/故意自害/意图不确定/治疗有害效应 + `待修改` 列）。 | 定义 `MatrixImporter` 接口，Phase 2 实现。 |
| `流产索引表.xlsx` | `流产` | 68 | 两行合并表头交叉矩阵（`O03-O06` 完全/不完全 vs `O08`）。 | 定义 `MatrixImporter` 接口，Phase 2 实现。 |
| `肿瘤形态学字典表.xlsx` | `Sheet1` | 1,427 | 2 列扁平字典：`肿瘤形态学编码`（`M80000/0`）与名称。 | 定义 `DictionaryImporter` 接口，Phase 2 实现。 |

## 4.2 《ICD诊断索引表》确定性清洗与拆分流水线

实测发现 Excel 的 `索引名称` 列**并未清洗干净**，直接拿来做索引检索会全部失效。导入程序必须按以下严格顺序执行确定性解析（同时**原封不动保留** `OriginalNameZh`、`OriginalNameEn`、`RawNameZh`）：

### 步骤 1：清洗前导层级连字符
- 规则：剥离 `索引名称` 开头的所有全角或半角连字符及空白：`Regex(@"^[－\-\s]+")` → 得到 `TrimmedName`。
- 示例：`－－－大肠杆菌` → `大肠杆菌`。

### 步骤 2：抽取内嵌转引指令（必须先于括号清洗执行）
按以下优先级匹配 `TrimmedName` 尾部或主体中的转引语句（支持 `另见情况`、`另见`、`- 见`、`- 现译名`）：
1. **现译名指令**（`主导词状态 = 1` 常见，实测 146 条）：
   - 正则：`^(?<base>.+?)\s*[－\-]\s*现译名\s+(?<target>.+)$`
   - 动作：设置 `RedirectType = CurrentTranslation`，`RedirectTargetText = target.Trim()`，`CleanNameZh = base.Trim()`。
   - 示例：`阿布勒米 - 现译名 阿布拉米` → `CleanNameZh="阿布勒米"`, `RedirectType=CurrentTranslation`, `RedirectTargetText="阿布拉米"`。
2. **强制“见”指令**（实测 2,608 条）：
   - 正则：`^(?<base>.+?)\s*[－\-]\s*见\s+(?<target>.+)$`（当节点无真实编码时为强制转引）
   - 动作：`RedirectType = See`，`RedirectTargetText = target.Trim()`（按逗号/顿号拆分主目标与子目标，如 `并发症，接种` → `[并发症, 接种]`）。
3. **辅助“另见 / 另见情况”指令**（实测 2,785 条）：
   - 正则：`[\(（]\s*(?<kw>另见情况|另见)\s+(?<target>[^\)）]+)\s*[\)）]` 或尾部 `\s*[－\-]\s*(?<kw>另见情况|另见)\s+(?<target>.+)$`
   - 动作：提取 `RedirectType = SeeCondition / SeeAlso` 与 `RedirectTargetText`，并将该段从 `CleanNameZh` 剥离。
   - 示例：`13三体综合征[帕套综合征](另见 三体性，13)` → `CleanNameZh="13三体综合征"`，别名 `["帕套综合征"]`，`RedirectType=SeeAlso`，`RedirectTargetText="三体性，13"`。

### 步骤 3：分离 NEC / NOS 标记、方括号别名与圆括号非必要修饰词
1. **NEC / NOS 检测**：检测并提取独立标记 `NEC`（实测 4,124 条）与 `NOS`（1 条），设置 `HasNec = true / HasNos = true`，并从核心检索词中剥离尾部 `NEC/NOS`。
2. **方括号 `[...]` 同义/替代词提取**：
   - 正则：`\[([^\]]+)\]`，存入 `BracketSynonymsJson`（如 `希尔登布兰德病[流行性斑疹伤寒]` → 主词 `希尔登布兰德病`，方括号同义词 `["流行性斑疹伤寒"]`）。
3. **圆括号 `(...)` / `（...）` 非必要修饰词提取**：
   - 正则：`[\(（]([^\)）]+)[\)）]`（排除已剥离的转引括号），存入 `NonEssentialModifiersJson`（支持连续多个括号，如 `结核(病)，结核性(干酪样)(变性)(坏疽)(坏死)` → 主核词 `结核，结核性` + 非必要修饰词 `["病","干酪样","变性","坏疽","坏死"]`）。
   - **语义规则**：检索与扩展时，`CoreSearchTerm`（去括号、去 NEC）用于匹配主词，而 `NonEssentialModifiersJson` 中的词若在诊断中出现（如“干酪性”对应“干酪样”），可直接被该节点消费并加分，**不出现也不扣分**。

### 步骤 4：多组/星剑/不完整编码结构化拆分（写入 `IcdIndexNodeCode`）
针对 `索引编码`（最长 69 字符，先按分号 `;` 拆分为 `GroupNo = 1..k`）：
- 将每组编码中的 `†` 与 `+` 在 `NormalizedCode` 中统一规范化，同时保留 `RawGroupCode`。
- 若包含 `†` 与 `*`（或 `+` 与 `*`）：按空白拆分，`PrimaryCode`（去 `†/+`）为剑号主码，`SecondaryCode`（去 `*`）为星号附加码，`CodeForm = DaggerStarPair`。
- 若含 `.-` 或以 `-` 结尾：`CodeForm = Incomplete`，`IsIncomplete = 1`，`SubcategoryPrefix = 去掉 .- 后的部分`。
- 否则：`CodeForm = Single`，`PrimaryCode` 存入规范编码；提取 `Category3Prefix`（前 3 位，如 `A15`）和 `SubcategoryPrefix`（前 5 位或带小数点 4 位亚目，如 `A15.0`、`B99`）。

### 步骤 5：《国家临床版 2.0》导入清洗规范
- 忽略 `层级 = "类目"` 的 11 条汇总行或单独标记 `IsCategoryHeader = 1`（不作为最终末端落码输出）。
- 从 `疾病诊断编码` 解析：
  - 是否含 `+` 与 `*`（1,392 条，如 `A01.000x005+J17.0*`）：拆分为 `PrimaryClinicalCode = A01.000x005`、`SecondaryClinicalCode = J17.0*`、`IsDaggerStar = 1`；
  - 提取 `SubcategoryPrefix`：用正则 `^([A-Z]\d{2}(?:\.\d)?)` 提取标准 3/4 位亚目码前缀（如 `A01.000x012` → `A01.0`，`B99.x00` → `B99`；若第 4 位为 `x` 则亚目为 3 位类目，否则取 `A01.0`），`Category3Prefix` 取前 3 位（如 `A01`）。
  - 提取 `疾病名称` 中的括号、符号（`(+)` / `(-)`）、修饰词，预生成结构化特征索引，供第二段受控下钻毫秒级匹配。

### 步骤 6：离线转引图谱预解析与节点语义标签初标（可审核增强）
实测统计《ICD诊断索引表.xlsx》（51,268 行）中约含 **3,480 条**逗号分隔多级转引（如 `变态反应，药物`、`三体性，13`、`并发症，接种`），跨专业表转引包括肿瘤相关 **816 条**、`药物和化学制剂表` **56 条**、流产相关 **51 条**、损伤外因表 **11 条**；同时含明确标注“恰当使用正确药物（`properly administered`）”节点 **55 条**、“过量/给错或服错（`overdose/wrong substance`）”节点 **69 条**。导入期必须离线物化以下两层可审核结构：

1. **离线转引图谱预解析（写入 `IcdIndexRedirectEdge`）**：
   - **跨表指针识别**：若 `RedirectTargetText` 指向 `药物和化学制剂表`、`肿瘤` 交叉表、`流产` 表或 `损伤的外部原因` 表，设置 `TargetKind = 'ExternalTable'`、`ResolutionStatus = 'ExternalTable'`，并映射 `TargetExternalTable`（`DRUG_TABLE` | `TUMOR_TABLE` | `ABORTION_TABLE` | `EXTERNAL_CAUSE`）。
   - **内部路径锚定**：按中英文逗号拆分目标路径词元 `[LeadToken, SubToken1, ...]`，先在 `Level = 0` 节点（含 `CleanNameZh` 与 `BracketSynonyms`）定位主导词，再沿真实子节点逐级向下匹配剩余词元：
     - 唯一精确命中目标节点 → `ResolutionStatus = 'Resolved'`，`TargetSourceId = 命中节点Id`；
     - 命中多个同级候选 → `ResolutionStatus = 'Ambiguous'`，候选列表写入 `CandidateTargetIdsJson`；
     - 未能解析出有效节点 → `ResolutionStatus = 'Unresolved'`，并自动生成 `IndexDataQualityIssue` 供编码员人工绑定 `TargetSourceId`。
   - **人工审核保护**：所有自动解析记录 `ReviewStatus = 'Auto'`；编码员人工修正后置为 `Approved / Overridden`，后续不覆盖人工结果且不改动源 Excel 字段。

2. **节点语义标签自动初标（写入 `IcdIndexNodeSemanticTag`）**：
   导入期基于中英文规则对高频决策节点自动打上 5 类正交标签（`TriggerSource = 'AutoZhRule' | 'AutoEnRule'`，`ReviewStatus = 'Auto'`）：
   - `RelationConnector`：`由于`→`CausedBy`、`伴有`→`With`、`确定的`→`ConfirmedBy`、`按照菌株`→`ByStrain`；
   - `ExposureMode`：中英文含 `过量/给错/服错/中毒/overdose/wrong substance/poisoning`（如 `60, 1826, 8752, 14302`）→ `OverdoseOrWrong`；含 `恰当使用正确/适当应用正确/properly administered`（如 `62, 1825, 8757, 45350, 27291`）→ `ProperUseOnly`；
   - `TestConstraint`：`被显微镜下痰检查`（`18849`）→ `SputumSmearPositive`、`仅被培养`（`18851`）→ `CultureOnly`、`被组织学`（`18850`）→ `HistologyPositive`、`细菌学和组织学检查为阴性`（`18853`）→ `AllTestsNegative`、`未做细菌学和组织学检查的`（`18852`）→ `NotPerformed`；
   - `ClinicalConstraint`：如 `14316` 英文为 `Anaphylaxis` → `AnaphylaxisOnly`；`11596/11597/2717` → `WoundSiteRequired`；
   - `TaxonClass`：如 `42744`（`enterovirus`）→ `Virus`；`大肠杆菌/沙门菌/志贺菌/厌氧菌/葡萄球菌` → `Bacteria`。

### 步骤 7：索引/临床版词表向诊断解析词典冷启动反哺（Draft Term Export）
结构化索引知识库可承担约 **70%** 诊断解析词典的冷启动构建（其余 30% 临床缩写如 `菌痢/涂阴培阳`、符号规则及 6 态否定语法由独立临床词典与解析规则补充）：
- 导入完成后自动抽取：① 6,832 个主导词核心名；② `[...]` 方括号别名（如 `局部过敏`）；③ `(...)` 非必要修饰词（如 `干酪样`）；④ 146 条 `现译名` 旧译词映射；⑤ 《国家临床版 2.0》高频临床修饰词（如 `增殖型`、`慢性隐匿型`、`复治`、`单耐药`）；
- 生成标准化 `seed-terms.draft.json`（或写入 `MedicalTerm(ReviewStatus='Draft')`），经编码员审核置为 `Approved` 后生效为运行时解析词典。

## 4.3 离线导入质量门禁检查（自动写入 `IndexDataQualityIssue`）

导入事务提交前必须执行以下 8 项全量图校验（任一项出现严重结构破坏则阻断激活该版本）：
1. **SourceId 唯一性校验**（同版本内必须 0 重复，否则阻断导入）。
2. **父节点连通性与环路检测**（从所有节点沿 `ParentSourceId` 向上至 `0`，存在孤儿节点或环路则阻断激活并记录明细）。
3. **空编码叶节点巡检**（记录为 `Info/Warning` 质检项，运行时禁止继承父码）。
4. **父子中英文跨属冲突巡检**：检测子节点英文词与父节点英文词存在明显微生物学/解剖学跨属冲突（例如父节点含 `virus/enterovirus` 而子节点含 `enteropathogenic` 且编码跨入 `A04.0` 大肠杆菌区），自动写入 `IndexDataQualityIssue(Severity='Warning', IssueType='SuspectCrossTaxonParentChild', Status='Open')`。
5. **级联层级跳跃检测**：检查 `Level` 是否等于 `Parent.Level + 1`。
6. **临床版 2.0 亚目映射覆盖检查**：统计索引表所有 `SubcategoryPrefix` 在临床版 2.0 中的存在率，生成导入健康度报告。
7. **转引边解析完整率与断裂/歧义巡检**：统计 `IcdIndexRedirectEdge` 的 `Resolved / ExternalTable / Ambiguous / Unresolved` 占比；将所有 `Unresolved` 与 `Ambiguous` 边自动写入 `IndexDataQualityIssue(IssueType='RedirectUnresolved'|'RedirectAmbiguous')` 列入待审核清单。
8. **节点语义标签互斥冲突巡检**：检查同一 `SourceId` 是否被同时初标了互斥标签（如同时命中 `OverdoseOrWrong` 与 `ProperUseOnly`），若发现冲突则写入 `IndexDataQualityIssue(IssueType='SemanticTagConflict')` 等待人工裁决。

---

# 五、SQL Server 2022 完整可执行数据库 DDL 设计

> 说明：以下 DDL 脚本可直接在 SQL Server 2022 中执行，使用 `nvarchar` 全覆盖 Unicode 特殊符号（如 `†`、`－`），并通过版本外键严格隔离不同批次数据。

```sql
-- ============================================================================
-- ICD 多策略多路径智能匹配引擎 V2.1 - SQL Server 2022 核心表结构 DDL
-- ============================================================================

-- 1. 数据集版本主表（管理普通索引、临床版2.0、专业索引、词典及规则包版本）
CREATE TABLE dbo.IcdDatasetVersion (
    Id              BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetType     VARCHAR(40)   NOT NULL, -- 'COMMON_INDEX' | 'CLINICAL_V2' | 'TERM_DICT' | 'RULE_SET'
    VersionCode     NVARCHAR(100) NOT NULL,
    SourceFileName  NVARCHAR(260) NOT NULL,
    SheetName       NVARCHAR(100) NULL,
    FileHashSha256  VARCHAR(64)   NOT NULL,
    RecordCount     INT           NOT NULL DEFAULT 0,
    ImportStatus    VARCHAR(30)   NOT NULL, -- 'Importing' | 'Validated' | 'Active' | 'Archived' | 'Failed'
    IsActive        BIT           NOT NULL DEFAULT 0,
    ImportedBy      NVARCHAR(100) NOT NULL,
    ImportedAt      DATETIME2(3)  NOT NULL DEFAULT SYSUTCDATETIME(),
    ActivatedAt     DATETIME2(3)  NULL,
    Notes           NVARCHAR(1000) NULL,
    CONSTRAINT UQ_IcdDatasetVersion_Type_Code UNIQUE (DatasetType, VersionCode)
);
CREATE INDEX IX_IcdDatasetVersion_Active ON dbo.IcdDatasetVersion(DatasetType, IsActive) WHERE IsActive = 1;
GO

-- 2. 普通 ICD 索引树节点表（51,268 行完整保留源数据 + 确定性清洗字段）
CREATE TABLE dbo.IcdIndexNode (
    Id                        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetVersionId          BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    SourceId                  INT            NOT NULL, -- Excel 序号
    ParentSourceId            INT            NOT NULL, -- 根节点为 0
    [Level]                   INT            NOT NULL, -- 0..6+
    OriginalNameZh            NVARCHAR(1000) NOT NULL, -- 索引原始名称
    OriginalNameEn            NVARCHAR(1000) NULL,     -- 索引原始英文名称
    RawIndexNameZh            NVARCHAR(1000) NOT NULL, -- Excel 索引名称原样保留
    CleanNameZh               NVARCHAR(500)  NOT NULL, -- 去除前导连字符/转引/NEC/括号后的核心检索名称
    CleanNameEn               NVARCHAR(500)  NULL,     -- 清洗后英文核心名称
    NonEssentialModifiersJson NVARCHAR(1000) NULL,     -- JSON 数组: 圆括号非必要修饰词
    BracketSynonymsJson       NVARCHAR(1000) NULL,     -- JSON 数组: 方括号同义/替代词
    RawCode                   NVARCHAR(150)  NULL,     -- 原始索引编码 (最长69+, 支持 † *)
    FullPathText              NVARCHAR(1000) NOT NULL, -- Excel 完整索引名称
    LeadTermStatus            TINYINT        NOT NULL DEFAULT 0, -- Excel 主导词状态 (0/1)
    NodeType                  TINYINT        NOT NULL, -- 1=LeadTerm,2=Modifier,3=RelationConnector,4=RedirectOnly,5=CodeTerminal
    RedirectType              TINYINT        NOT NULL DEFAULT 0, -- 0=None,1=See,2=SeeAlso,3=SeeCondition,4=CurrentTranslation
    RedirectTargetText        NVARCHAR(500)  NULL,     -- 转引目标文本
    HasNec                    BIT            NOT NULL DEFAULT 0,
    HasNos                    BIT            NOT NULL DEFAULT 0,
    IsLeaf                    BIT            NOT NULL DEFAULT 0,
    DataQualityStatus         VARCHAR(20)    NOT NULL DEFAULT 'Normal', -- 'Normal' | 'Suspect' | 'Blocked'
    CONSTRAINT UQ_IcdIndexNode_Ver_SourceId UNIQUE (DatasetVersionId, SourceId)
);
CREATE INDEX IX_IcdIndexNode_Parent ON dbo.IcdIndexNode(DatasetVersionId, ParentSourceId) INCLUDE (SourceId, CleanNameZh, RawCode, NodeType);
CREATE INDEX IX_IcdIndexNode_CleanName ON dbo.IcdIndexNode(DatasetVersionId, CleanNameZh);
CREATE INDEX IX_IcdIndexNode_Level ON dbo.IcdIndexNode(DatasetVersionId, [Level]) WHERE [Level] = 0;
GO

-- 3. 索引节点结构化编码拆分表（解决分号多组编码、剑号/星号双码与不完整码）
CREATE TABLE dbo.IcdIndexNodeCode (
    Id                BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetVersionId  BIGINT       NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    SourceId          INT          NOT NULL,
    GroupNo           INT          NOT NULL, -- 分号分隔序号 1..N
    RawGroupCode      NVARCHAR(50) NOT NULL,
    CodeForm          TINYINT      NOT NULL, -- 1=Single, 2=DaggerStarPair, 3=Incomplete
    PrimaryCode       VARCHAR(20)  NOT NULL, -- 主码或剑号码（去 †/+）
    SecondaryCode     VARCHAR(20)  NULL,     -- 星号附加码（去 *，若有）
    Category3Prefix   VARCHAR(3)   NOT NULL, -- 3位类目，如 A15
    SubcategoryPrefix VARCHAR(10)  NOT NULL, -- 3/4位亚目前缀，如 A15.0 / B99
    IsIncomplete      BIT          NOT NULL DEFAULT 0,
    CONSTRAINT UQ_IcdIndexNodeCode UNIQUE (DatasetVersionId, SourceId, GroupNo)
);
CREATE INDEX IX_IcdIndexNodeCode_Subcat ON dbo.IcdIndexNodeCode(DatasetVersionId, SubcategoryPrefix);
CREATE INDEX IX_IcdIndexNodeCode_Primary ON dbo.IcdIndexNodeCode(DatasetVersionId, PrimaryCode);
GO

-- 4. 索引树祖先-后代闭包表（用于全树质检、祖先排除及快速子树检索）
CREATE TABLE dbo.IcdIndexNodeClosure (
    DatasetVersionId   BIGINT NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    AncestorSourceId   INT    NOT NULL,
    DescendantSourceId INT    NOT NULL,
    Depth              INT    NOT NULL, -- 0=自身, 1=直接子节点...
    CONSTRAINT PK_IcdIndexNodeClosure PRIMARY KEY (DatasetVersionId, AncestorSourceId, DescendantSourceId)
);
CREATE INDEX IX_IcdIndexNodeClosure_Desc ON dbo.IcdIndexNodeClosure(DatasetVersionId, DescendantSourceId);
GO

-- 5. 国家临床版 ICD-10 疾病编码 2.0 表（35,867 行，第二段下钻数据源）
CREATE TABLE dbo.IcdClinicalCode (
    Id                  BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetVersionId    BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    ChapterNo           INT           NOT NULL,
    ChapterName         NVARCHAR(200) NOT NULL,
    ClassificationCode  VARCHAR(30)   NOT NULL, -- 分类码
    FullDiagnosisCode   VARCHAR(30)   NOT NULL, -- 疾病诊断编码（含 + 和 *）
    PrimaryCode         VARCHAR(20)   NOT NULL, -- 拆分主码（如 A01.000x005）
    SecondaryCode       VARCHAR(20)   NULL,     -- 拆分星号码（如 J17.0*）
    IsDaggerStar        BIT           NOT NULL DEFAULT 0,
    Category3Prefix     VARCHAR(3)    NOT NULL, -- 3位类目，如 A01
    SubcategoryPrefix   VARCHAR(10)   NOT NULL, -- 4位或3位亚目，如 A01.0 / B99
    DiseaseName         NVARCHAR(500) NOT NULL,
    CleanDiseaseName    NVARCHAR(500) NOT NULL, -- 规范化匹配用名称
    CodeLength          INT           NOT NULL,
    NodeLevel           NVARCHAR(20)  NOT NULL, -- '编码' | '类目'
    IsCategoryHeader    BIT           NOT NULL DEFAULT 0,
    ExtractedTokensJson NVARCHAR(1000) NULL     -- 预解析临床特征词（如 复治/单耐药/涂阴/培阳/增殖型）
);
CREATE INDEX IX_IcdClinicalCode_Subcat ON dbo.IcdClinicalCode(DatasetVersionId, SubcategoryPrefix, IsCategoryHeader);
CREATE INDEX IX_IcdClinicalCode_Cat3 ON dbo.IcdClinicalCode(DatasetVersionId, Category3Prefix, IsCategoryHeader);
CREATE INDEX IX_IcdClinicalCode_FullCode ON dbo.IcdClinicalCode(DatasetVersionId, FullDiagnosisCode);
GO

-- 6. 医学标准术语与同义词/缩写词典表
CREATE TABLE dbo.MedicalTerm (
    Id                 BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DictVersionId      BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    CanonicalConceptId VARCHAR(80)   NOT NULL, -- 如 TB_PULMONARY, SALMONELLA_CHOLERAESUIS
    CanonicalName      NVARCHAR(200) NOT NULL, -- 规范术语
    SurfaceText        NVARCHAR(200) NOT NULL, -- 词面（含缩写/别名/符号词）
    TermCategory       VARCHAR(40)   NOT NULL, -- CoreDisease/AnatomicalSite/Pathogen/TestMethod/Modifier/RelationTrigger/Negation
    SurfaceType        VARCHAR(30)   NOT NULL, -- Canonical/Synonym/Abbreviation/Alias/Colloquial
    ContextConstraint  NVARCHAR(300) NULL,     -- 上下文限定 JSON（如“涂阴”仅在肺结核/分枝杆菌上下文生效）
    Priority           INT           NOT NULL DEFAULT 100,
    ReviewStatus       VARCHAR(20)   NOT NULL DEFAULT 'Approved', -- 'Draft' | 'Approved' | 'Deprecated'
    EffectiveFrom      DATETIME2(3)  NOT NULL DEFAULT SYSUTCDATETIME(),
    EffectiveTo        DATETIME2(3)  NULL
);
CREATE INDEX IX_MedicalTerm_Surface ON dbo.MedicalTerm(DictVersionId, SurfaceText, ReviewStatus);
GO

-- 7. 术语与索引节点/临床概念映射表
CREATE TABLE dbo.MedicalTermMapping (
    Id                 BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DictVersionId      BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    CanonicalConceptId VARCHAR(80)   NOT NULL,
    MappingType        VARCHAR(30)   NOT NULL, -- 'ExactSynonym'|'NearSynonym'|'Hypernym'|'Hyponym'|'IndexLeadTerm'|'RedirectAlias'
    TargetIndexText    NVARCHAR(300) NOT NULL, -- 对应索引节点词面，如“肺”、“干酪样”、“小肠炎”
    TargetSourceId     INT           NULL,     -- 可选锚定 SourceId
    ConfidenceWeight   DECIMAL(4,3)  NOT NULL DEFAULT 1.000,
    ReviewStatus       VARCHAR(20)   NOT NULL DEFAULT 'Approved'
);
CREATE INDEX IX_MedicalTermMapping_Concept ON dbo.MedicalTermMapping(DictVersionId, CanonicalConceptId);
GO

-- 8. ICD 分类表规则库（JSON DSL 驱动）
CREATE TABLE dbo.IcdClassificationRule (
    Id             BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    RuleVersionId  BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    RuleCode       VARCHAR(80)   NOT NULL, -- 如 RULE-COMB-A010-J40
    RuleName       NVARCHAR(200) NOT NULL,
    RuleType       VARCHAR(40)   NOT NULL, -- 'Includes'|'Excludes1'|'Excludes2'|'UseAdditionalCode'|'CodeFirst'|'Combination'|'Sequencing'|'SpecificityReview'
    TargetCodeExpr VARCHAR(200)  NOT NULL, -- 适用编码表达式，如 'A04.9' 或 'A15.*' 或 'T81.4+B00.9'
    ConditionJson  NVARCHAR(MAX) NOT NULL, -- JSON DSL 条件体
    ActionJson     NVARCHAR(MAX) NOT NULL, -- JSON DSL 动作体
    Priority       INT           NOT NULL DEFAULT 100,
    SourceCitation NVARCHAR(300) NOT NULL, -- 规则来源（如 ICD-10 第一卷 P.xxx / 示范规则集）
    ReviewStatus   VARCHAR(20)   NOT NULL DEFAULT 'Approved',
    IsActive       BIT           NOT NULL DEFAULT 1,
    CONSTRAINT UQ_IcdRule_Ver_Code UNIQUE (RuleVersionId, RuleCode)
);
CREATE INDEX IX_IcdRule_Active ON dbo.IcdClassificationRule(RuleVersionId, IsActive, RuleType);
GO

-- 9. 索引数据质量问题记录表（离线质检 + 运行时错挂上报，不篡改源数据）
CREATE TABLE dbo.IndexDataQualityIssue (
    Id               BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetVersionId BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    SourceId         INT            NOT NULL,
    ParentSourceId   INT            NULL,
    IssueType        VARCHAR(50)    NOT NULL, -- 'SuspectCrossTaxonParentChild'|'EmptyLeaf'|'LevelJump'|'RedirectBroken'
    Severity         VARCHAR(20)    NOT NULL, -- 'Info'|'Warning'|'Critical'
    Description      NVARCHAR(1000) NOT NULL,
    EvidenceJson     NVARCHAR(MAX)  NULL,
    ResolutionStatus VARCHAR(20)    NOT NULL DEFAULT 'Open', -- 'Open'|'ConfirmedSuspect'|'Blocked'|'FalsePositive'
    ReviewedBy       NVARCHAR(100)  NULL,
    ReviewedAt       DATETIME2(3)   NULL,
    CreatedAt        DATETIME2(3)   NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE INDEX IX_IndexDQI_Ver_Source ON dbo.IndexDataQualityIssue(DatasetVersionId, SourceId, ResolutionStatus);
GO

-- 10. 匹配运行全量审计表（完整保留五维版本与可复现证据）
CREATE TABLE dbo.MatchAuditRecord (
    Id                      UNIQUEIDENTIFIER NOT NULL PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
    RequestTraceId          VARCHAR(64)      NOT NULL,
    OriginalDiagnosis       NVARCHAR(1000)   NOT NULL,
    NormalizedDiagnosis     NVARCHAR(1000)   NOT NULL,
    StrategyCode            VARCHAR(40)      NOT NULL,
    RequestStatus           VARCHAR(30)      NOT NULL,
    IndexDatasetVersion     NVARCHAR(100)    NOT NULL,
    ClinicalDatasetVersion  NVARCHAR(100)    NOT NULL,
    TermDictVersion         NVARCHAR(100)    NOT NULL,
    RuleSetVersion          NVARCHAR(100)    NOT NULL,
    EngineVersion           VARCHAR(50)      NOT NULL,
    ParsedDiagnosisJson     NVARCHAR(MAX)    NOT NULL,
    CandidatePathsJson      NVARCHAR(MAX)    NOT NULL,
    RuleEvaluationJson      NVARCHAR(MAX)    NOT NULL,
    FinalResponseJson       NVARCHAR(MAX)    NOT NULL,
    PrimarySelectedSubcat   VARCHAR(20)      NULL,
    PrimarySelectedClinical VARCHAR(30)      NULL,
    RequiresManualReview    BIT              NOT NULL DEFAULT 0,
    DurationMs              INT              NOT NULL,
    CreatedAt               DATETIME2(3)     NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE INDEX IX_MatchAudit_Created ON dbo.MatchAuditRecord(CreatedAt DESC) INCLUDE (RequestStatus, PrimarySelectedSubcat, RequiresManualReview);
GO

-- 11. 人工复核记录表（严禁覆盖审计原记录，独立留痕）
CREATE TABLE dbo.ManualReviewRecord (
    Id                  BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    MatchAuditId        UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.MatchAuditRecord(Id),
    ReviewAction        VARCHAR(40)      NOT NULL, -- 'ConfirmCode'|'RejectPath'|'MarkSuspectNode'|'ConfirmRule'|'OverrideCode'
    BeforeSubcatCode    VARCHAR(30)      NULL,
    AfterSubcatCode     VARCHAR(30)      NULL,
    BeforeClinicalCode  VARCHAR(30)      NULL,
    AfterClinicalCode   VARCHAR(30)      NULL,
    AffectedSourceIds   NVARCHAR(500)    NULL,
    ReviewerName        NVARCHAR(100)    NOT NULL,
    Rationale           NVARCHAR(1000)   NOT NULL,
    ReviewedAt          DATETIME2(3)     NOT NULL DEFAULT SYSUTCDATETIME(),
    UsedForCorpusExport BIT              NOT NULL DEFAULT 0
);
CREATE INDEX IX_ManualReview_Audit ON dbo.ManualReviewRecord(MatchAuditId);
GO

-- 12. 索引预解析转引关系有向边表（将 5,500+ 条文本转引物化为可查询、可审核图谱）
CREATE TABLE dbo.IcdIndexRedirectEdge (
    Id                     BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetVersionId       BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    SourceId               INT            NOT NULL, -- 发起转引的源节点 SourceId
    EdgeSeq                INT            NOT NULL DEFAULT 1,
    RedirectType           TINYINT        NOT NULL, -- 1=See, 2=SeeAlso, 3=SeeCondition, 4=CurrentTranslation
    RawTargetText          NVARCHAR(500)  NOT NULL,
    TargetPathTokensJson   NVARCHAR(500)  NOT NULL, -- 逗号拆分后的路径词元数组
    TargetKind             VARCHAR(20)    NOT NULL, -- 'InternalNode' | 'ExternalTable'
    TargetSourceId         INT            NULL,     -- 解析/审核后的目标节点 SourceId
    TargetExternalTable    VARCHAR(30)    NULL,     -- 'DRUG_TABLE' | 'TUMOR_TABLE' | 'ABORTION_TABLE' | 'EXTERNAL_CAUSE'
    ResolutionStatus       VARCHAR(20)    NOT NULL, -- 'Resolved' | 'Ambiguous' | 'Unresolved' | 'ExternalTable'
    CandidateTargetIdsJson NVARCHAR(500)  NULL,     -- Ambiguous 时记录候选 SourceId 列表
    ReviewStatus           VARCHAR(20)    NOT NULL DEFAULT 'Auto', -- 'Auto' | 'Approved' | 'Rejected' | 'Overridden'
    ReviewedBy             NVARCHAR(100)  NULL,
    ReviewedAt             DATETIME2(3)   NULL,
    Notes                  NVARCHAR(500)  NULL,
    CONSTRAINT UQ_IcdRedirectEdge UNIQUE (DatasetVersionId, SourceId, EdgeSeq)
);
CREATE INDEX IX_IcdRedirectEdge_Ver_Src ON dbo.IcdIndexRedirectEdge(DatasetVersionId, SourceId, ReviewStatus);
CREATE INDEX IX_IcdRedirectEdge_Status ON dbo.IcdIndexRedirectEdge(DatasetVersionId, ResolutionStatus, ReviewStatus);
GO

-- 13. 索引节点结构化语义标签表（用于确定性门控与跨属/过量/恰当用药拦截，可人工审核覆盖）
CREATE TABLE dbo.IcdIndexNodeSemanticTag (
    Id               BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    DatasetVersionId BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
    SourceId         INT           NOT NULL,
    TagCategory      VARCHAR(40)   NOT NULL, -- 'RelationConnector'|'ExposureMode'|'TestConstraint'|'ClinicalConstraint'|'TaxonClass'
    TagValue         VARCHAR(60)   NOT NULL, -- e.g. 'OverdoseOrWrong'|'ProperUseOnly'|'AnaphylaxisOnly'|'WoundSiteRequired'|'CultureOnly'|'Virus'|'Bacteria'
    TriggerSource    VARCHAR(30)   NOT NULL, -- 'AutoZhRule'|'AutoEnRule'|'ManualReview'
    EvidenceText     NVARCHAR(500) NOT NULL, -- 触发该标签的中英文原文证据片段
    Confidence       DECIMAL(4,3)  NOT NULL DEFAULT 1.000,
    ReviewStatus     VARCHAR(20)   NOT NULL DEFAULT 'Auto', -- 'Auto'|'Approved'|'Rejected'|'Overridden'
    ReviewedBy       NVARCHAR(100) NULL,
    ReviewedAt       DATETIME2(3)  NULL,
    CONSTRAINT UQ_IcdNodeSemanticTag UNIQUE (DatasetVersionId, SourceId, TagCategory, TagValue)
);
CREATE INDEX IX_IcdNodeSemanticTag_Ver_Src ON dbo.IcdIndexNodeSemanticTag(DatasetVersionId, SourceId, ReviewStatus);
GO
```

---

# 六、诊断结构化解析器详细算法（P1～P6）

第一阶段必须在不依赖 GPU/大模型的前提下，通过 **6 阶段确定性解析管线**完成全部普通诊断要素、关系与缺失值抽取。

## 6.1 P1：文本预处理与双坐标偏移映射

1. **字符归一化**：将全角字母/数字/括号/逗号/加减号归一化为半角或统一标准符号（`（`→`(`，`）`→`)`，`，`→`,`，`＋`→`+`，`－`→`-`），**同时保存每个归一化字符到原始字符串的 `OffsetMap[]`**，确保任何解析实体都能精准回指 `OriginalText` 的 `textStart` 与 `textLength`。
2. **禁止删除列表**：保留 `未`、`无`、`不伴`、`仅`、`术后`、`操作后`、`复治`、`单耐药`、`涂阴`、`培阳`、`切口`、`伤口`、`新生儿`。
3. **复合分隔识别**：记录主干分句与括号内子句边界（`SegmentType = MainClause | ParentheticalClause | SemicolonClause`），例如：
   - 输入：`继发性肺结核(复治,单耐药)涂阴培阳`
   - 切分为：主干段 `[0..6] "继发性肺结核"`、括号段 `[7..14] "复治,单耐药"`、后缀段 `[15..19] "涂阴培阳"`。

## 6.2 P2：词典切分、复合词词法与缩写展开

采用 **Aho-Corasick 自动机全模式扫描 + 最长非重叠冲突消解（Longest-Match with Priority）**：
1. **复合临床表达正则词法器（优先于普通切分）**：
   - `涂阴` → `[TestMethod=SputumSmear, TestResult=PresentNegative]`
   - `涂阳` → `[TestMethod=SputumSmear, TestResult=PresentPositive]`
   - `培阴` → `[TestMethod=SputumCulture, TestResult=PresentNegative]`
   - `培阳` → `[TestMethod=SputumCulture, TestResult=PresentPositive]`
   - `(?<method>痰镜检|痰涂片|痰培养|培养|病理|组织学|细菌学)\s*\(\s*(?<sign>\+|\-|阳性|阴性)\s*\)` → 显式绑定 `TestMethod` 与 `PresentPositive`/`PresentNegative`
   - `(?<method>显微镜检|镜检)\s*(证实|阳性|\(\+\))` → `[TestMethod=MicroscopyUnspecified, TestResult=PresentPositive]`（**禁止展开为痰镜检**）
   - `未做(?<method>痰培养|痰镜检|细菌学检查|病理)` → `[TestMethod=..., TestResult=NotPerformed]`
2. **上下文约束缩写展开**：
   - `菌痢` → `CanonicalConceptId="DYSENTERY_BACILLARY"`, `NormalizedValue="细菌性痢疾"`（仅当未同时出现“阿米巴”等原生虫词时成立）。
   - `猪霍乱沙门菌` → 拆解或双标：`Pathogen="沙门菌"` + `PathogenSubtype="猪霍乱"`（禁止将“猪霍乱”单独作为猪瘟或独立疾病实体）。
3. **禁止过度同义替换清单**：
   - `增殖型` 不得归一化为 `增生性`；
   - `显微镜检` 不得归一化为 `痰显微镜检查`；
   - `操作后` 不得归一化为 `手术切口`。

## 6.3 P3 & P4：24 维度实体识别与作用域绑定

支持 V2.0 第 3.1 节全部 **24 个标准解析维度**，并按以下规则绑定属性宿主（`TargetEntityId`）：
1. **主病中心词规则**：最后一个核心疾病词（如 `伤寒并发支气管炎` 中的“伤寒”为主实体、`支气管炎` 为并发实体；`猪霍乱沙门菌肠炎` 中“肠炎”为核心疾病）。
2. **括号属性作用域**：括号内的修饰/治疗史/耐药/检查实体（如 `(复治,单耐药)`、`(显微镜检证实)`）**强制绑定**到紧邻左侧的核心疾病实体。
3. **后缀检查属性作用域**：主疾病后紧跟的逗号子句或后缀检查结果（如 `涂阴培阳`、`痰镜检(+)`）绑定到前驱感染/结核实体。
4. **患者级属性**：`新生儿`、`婴儿`、`成人` 绑定到 `PatientContext`（`NeonatalContext`），**不得直接挂接为 `Etiology=Congenital`（先天性）**。
5. **病原体修饰归属**：`单耐药`、`多耐药` 绑定到 `Pathogen/Infection` 链，不绑定到 `AnatomicalSite`（肺）。

## 6.4 P5：11 类语义关系抽取（触发词驱动）

| 关系类型 | 触发词/句式规则 | 源 → 目标 | 禁止事项 |
|---|---|---|---|
| `HAS_SITE` | 部位名词紧邻疾病左侧，或“发生于/位于+部位” | `Disease → AnatomicalSite` | “手术切口”仅在明确感染位于伤口时额外触发 `LOCATED_AT_WOUND` |
| `CAUSED_BY` | `[病原体]+(性)?+[疾病]` 或 `由…引起/所致` | `Disease → Pathogen` | 不可与 `COMPLICATED_BY` 混淆 |
| `HAS_SUBTYPE` | `[亚型]+[病原体]` 或 `[分型]+[疾病]` | `Pathogen/Disease → Subtype` | 如 `肠致病性 → 大肠杆菌` |
| `HAS_TEST_EVIDENCE` | 诊断中包含检查方法与结果 | `Disease → TestEvidence` | 无检查结果不得伪造证据 |
| `COMPLICATED_BY` | `并发`、`伴发`、`合并` | `MainDisease → Complication` | 不自动推导为“由操作引起” |
| `FOLLOWING_PROCEDURE` | `术后`、`操作后`、`[手术名]+术后` | `Disease → Procedure` | **仅建立时间关系，绝不自动推导 `CAUSED_BY_PROCEDURE` 或 `LOCATED_AT_WOUND`** |
| `CAUSED_BY_PROCEDURE` | `手术/操作导致/引起` | `Disease → Procedure` | 仅凭“术后”二字不得建立 |
| `LOCATED_AT_WOUND` | `手术切口`、`手术伤口`、`切口感染`、`感染部位为手术切口/伤口` | `Infection → WoundSite` | 仅写“操作后…感染；感染部位未说明”时禁止建立 |
| `HAS_TREATMENT_HISTORY` | `初治`、`复治`、`治疗中` | `Disease → TreatmentHistory` | — |
| `HAS_RESISTANCE` | `单耐药`、`多耐药`、`耐[药名]` | `Disease/Pathogen → DrugResistance` | 未指明具体药物名称时 `SpecificDrug = NotMentioned` |
| `METASTASIS_TO` | `转移至`、`继发于`（Phase 2 扩展使用） | `Tumor → Tumor` | — |

## 6.5 P6：否定作用域与未提及显式补全

- **否定作用域**：`无/未见/排除/非` 向右作用至下一个标点符号或强转折词为止；例如“未描述败血症”或诊断根本未出现“败血症”，则 `Sepsis` 在诊断中为 `NotMentioned`，后续路径匹配若指向 `A41.4 厌氧菌败血症`，将在校验阶段因缺少败血症核心实体而被直接淘汰。
- **隐含检查状态显式补全（Tuberculosis / Infection 上下文）**：当核心疾病属于需要细菌学/病理学证据区分的疾病族（如 `结核`）时，解析结束阶段自动扫描 `TestEvidence` 集合：
  - 若存在 `SputumCulture = PresentPositive` 而集合中无 `SputumSmear`，自动补充一条 `TestType=SputumSmear, Status=NotMentioned` 的显式记录，防止下游规则将其误判为 `PresentNegative`。

## 6.6 词典种子数据 JSON Schema（`seed-terms.json`）

第一阶段随代码库发布可版本化管理的种子词典，示例结构如下（所有 JSON 可直接反序列化入 `MedicalTerm` 与 `MedicalTermMapping`）：

```json
{
  "dictVersion": "TERM-DICT-V1.0.0",
  "terms": [
    {
      "canonicalConceptId": "DIS_ENTERITIS",
      "canonicalName": "肠炎",
      "category": "CoreDisease",
      "surfaces": [
        { "text": "肠炎", "type": "Canonical", "priority": 100 },
        { "text": "小肠炎", "type": "Synonym", "priority": 95 },
        { "text": "胃肠炎", "type": "NearSynonym", "priority": 80 }
      ],
      "indexMappings": [
        { "mappingType": "IndexLeadTerm", "targetIndexText": "小肠炎", "targetSourceId": 42714, "weight": 1.0 }
      ]
    },
    {
      "canonicalConceptId": "MOD_CASEOUS",
      "canonicalName": "干酪性",
      "category": "Morphology",
      "surfaces": [
        { "text": "干酪性", "type": "Canonical", "priority": 100 },
        { "text": "干酪样", "type": "Synonym", "priority": 95 }
      ],
      "indexMappings": [
        { "mappingType": "ExactSynonym", "targetIndexText": "干酪样", "targetSourceId": null, "weight": 1.0 }
      ]
    }
  ]
}
```


---

# 七、第一段核心算法：真实索引树多路径匹配与语义校验

## 7.1 主导词多入口生成（`ILeadTermGenerator`）

根据结构化解析结果，按优先级并列生成 **Top-N（默认 N=5）** 个主导词候选，不得提前截断：

1. **核心疾病词与规范映射入口**：如 `肠炎` → `小肠炎(42714)`、`结核` → `结核(病)(18793)`、`瘢痕` → `瘢痕(1032)`、`玻璃体综合征` → `综合征(50429)`。
2. **疾病大类/广义入口**：当存在明确病原体/感染属性时，补充 `感染(11051)`；当存在食源性中毒时，补充 `中毒[主要为动植物、食物造成的中毒](49725)` 与 `中毒[主要为物质的化学成分造成的中毒](49767)`；当存在明确术后/操作关联时，补充 `并发症(由于)(2192)`。
3. **并发症独立入口**：存在 `COMPLICATED_BY(A, B)` 时，同时为 A（如 `伤寒 34128`）和 B（如 `支气管炎 49064`）生成独立主导词候选。
4. **独立耐药入口**：存在 `HAS_RESISTANCE` 时，补充 `耐药(对)(24532)` 与 `感染 → 伴有 → 对抗生素耐药的菌株(11068)`。
5. **新生儿腹泻/年龄专指入口**：当 `NeonatalContext == PresentPositive` 且诊断涉及腹泻/肠炎时，可补充 `腹泻(病)(婴儿)(10665)`（但**不得**补充先天性感染入口）。
6. **去重与上限控制**：对相同规范词及相同锚定 `SourceId` 的候选归并来源标签，截取前 `MaxLeadTermCandidates`（默认 5，可调至 8）。

## 7.2 真实树检索、父链回溯与乱序修饰词扩展算法

### 硬性遍历阈值（`MatchingLimitsOptions`）
- `MaxLeadTermCandidates = 5`
- `MaxTreeDepth = 10`（覆盖当前实测最大深度 6 级并留余量）
- `MaxRedirectDepth = 3`
- `MaxPathsPerLeadTerm = 50`
- `MaxTotalVisitedNodes = 2000`

### 确定性扩展伪代码（支持乱序修饰词消费、空节点穿透与关系门控）

```text
function SearchAndExpand(leadTerms, parseResult, snapshot, limits):
    allPaths = []
    visitedGlobal = 0

    for lead in leadTerms:
        entryNodes = FindEntryNodesInSnapshot(lead, snapshot) // 精确命中 Level=0 主导词，或直接命中具体词节点后回溯
        for entry in entryNodes:
            rootChain = BacktrackToRootByParentSourceId(entry.SourceId, snapshot)
            if rootChain.HasCycle or rootChain.Length > limits.MaxTreeDepth:
                continue

            // 构建初始未消费要素池（部位、病原体、亚型、形态、检查证据、术后、耐药等）
            initialRemaining = ExtractConsumableTokens(parseResult)
            ConsumeTokensMatchedByChain(rootChain, initialRemaining) // 消耗主导词及其括号非必要修饰词

            // DFS/BFS 沿真实 ChildrenByParentId 向下扩展
            queue = Queue<(Chain, RemainingTokens, MatchedScore, ConditionalFlags)>()
            queue.Enqueue((rootChain, initialRemaining, 0, []))
            emittedForLead = 0

            while queue.Count > 0 and emittedForLead < limits.MaxPathsPerLeadTerm and visitedGlobal < limits.MaxTotalVisitedNodes:
                (chain, remaining, score, condFlags) = queue.Dequeue()
                tail = chain.Last()
                visitedGlobal++

                // 1. 记录当前已到位的候选路径（仅当 tail 拥有真实编码且非 RedirectOnly）
                if tail.Codes.Count > 0:
                    allPaths.Add(BuildPath(lead, chain, remaining, condFlags))
                    emittedForLead++
                // 注意：即使 tail 有编码（如 18843 肺 A16.2 或 1064 脉络膜视网膜 H31.0），仍必须继续向下看子节点！
                // 注意：若 tail 是空编码叶节点，绝不入列，也绝不继承父码！

                // 2. 枚举真实直接子节点
                children = snapshot.GetChildren(tail.SourceId)
                for child in children:
                    if chain.ContainsSourceId(child.SourceId): continue // 环路保护

                    // 2a. 关系/结构穿透节点门控（例如：由于、伴有、确定的、操作后、按照菌株）
                    if child.NodeType == IndexNodeType.RelationConnector:
                        gate = EvaluateRelationGate(child, parseResult, remaining)
                        if gate == GateResult.Pass:
                            nextChain = chain.Append(child)
                            nextRemaining = remaining.CloneWithout(gate.ConsumedTokens)
                            queue.Enqueue((nextChain, nextRemaining, score + 1, condFlags))
                        continue

                    // 2b. 检查子节点是否能消费 remaining 中的要素（含 CleanNameZh、BracketSynonyms、NonEssentialModifiers、TestCondition）
                    match = MatchChildAgainstRemaining(child, parseResult, remaining)
                    if match.IsMatched:
                        nextChain = chain.Append(child)
                        nextRemaining = remaining.CloneWithout(match.ConsumedTokens)
                        nextCondFlags = condFlags.Concat(match.ConditionalFlags)
                        queue.Enqueue((nextChain, nextRemaining, score + match.Gain, nextCondFlags))
                    else if child.NodeType == IndexNodeType.RedirectOnly:
                        // 转引节点交由 ResolveRedirects 统一处理
                        allRedirectTriggers.Add((chain, child))

    // 3. 展开转引路径（见 / 另见 / 另见情况 / 现译名）
    redirectedPaths = ResolveRedirects(allRedirectTriggers, parseResult, snapshot, limits)
    allPaths.AddRange(redirectedPaths)
    return allPaths
```

### 关键门控与条件匹配细节（优先消费内存快照中的 `SemanticTagsBySourceId`）
1. **关系节点门控（`EvaluateRelationGate`）**：
   - 基于节点 `RelationConnector` 标签执行确定性门控：`CausedBy`（`由于`）要求存在 `CAUSED_BY` 或未消费病原体/病因；`With`（`伴有`）要求存在并存属性/耐药/并发症；`ConfirmedBy`（`确定的`，如 `18847`）要求至少一条 `PresentPositive` 检查证据；`操作后/外科操作`（`2200/2668`）要求存在 `FOLLOWING_PROCEDURE / CAUSED_BY_PROCEDURE / LOCATED_AT_WOUND`。
2. **暴露方式与用药前提门控（`ExposureMode` 标签）**：
   - 节点标签为 `ProperUseOnly`（如 `62, 1825, 8757, 45350, 27291`）：当诊断出现 `Overdose`（过量/中毒）时硬性阻止穿透或淘汰该路径；
   - 节点标签为 `OverdoseOrWrong`（如 `60, 1826, 8752, 14302`）：当诊断为 `Overdose` 时精准加分命中，并同步记录待查专业表提示。
3. **检查条件节点精准匹配（`TestConstraint` 标签，决定 `A15.0/A15.1/A15.2/A16.0/A16.1`）**：
   - 节点 `18849`（`SputumSmearPositive`）：仅当 `SputumSmear == PresentPositive` 时 `Valid`；若 `SputumSmear == PresentNegative` 则直接判定 `Invalid`；若 `TestMethod == MicroscopyUnspecified`（TC-STD-007）则标为 `ConditionalCandidate`。
   - 节点 `18850`（`HistologyPositive`）：当 `Histology == PresentPositive` 时 `Valid`；当 `MicroscopyUnspecified` 时作备选 `ConditionalCandidate`。
   - 节点 `18851`（`CultureOnly`）：当 `SputumCulture == PresentPositive` 且 `SputumSmear == PresentNegative`（TC-STD-008）时 `Valid`；若 `SputumSmear == NotMentioned`（TC-STD-010）时 **不得静默通过**，必须附加 `ConditionalFlag("SputumSmearNotMentioned_CannotConfirmCultureOnly")` 标为 `ConditionalCandidate`。
   - 节点 `18852`（`NotPerformed`）：仅当明确 `NotPerformed` 时匹配。
   - 节点 `18853`（`AllTestsNegative`）：要求所有已提及检查均 `PresentNegative`（TC-STD-008 因培阳被硬否决）。
4. **临床条件与伤口门控（`ClinicalConstraint` 标签）**：
   - `WoundSiteRequired`（`11596/11597/2717`）：必须检测到 `LOCATED_AT_WOUND` 关系或显式伤口/切口实体方可消费（拦截 TC-STD-012A）；
   - `AnaphylaxisOnly`（`14316` 过敏 `Anaphylaxis`）：仅当诊断明确提及休克/严重全身速发过敏反应时通过，否则因语义冲突淘汰（拦截 TC-STD-014 误用 `T78.2`）。
5. **圆括号非必要修饰词消费**：
   - 如 `18793 结核(病)，结核性(干酪样)...` 的 `NonEssentialModifiers` 包含 `干酪样`，通过词典 `ExactSynonym("干酪性" <-> "干酪样")` 在消费节点时自动消掉诊断中的“干酪性”，不再将其遗留到 `UnmappedModifiers`。

## 7.3 转引指令防环展开（`ResolveRedirects`）

1. **优先读取预解析图谱（`RedirectEdgesBySourceId`）**：
   - 仅消费 `ReviewStatus != 'Rejected'` 的有效转引边；
   - 若边为 `Resolved`（已绑定 `TargetSourceId`），直接 `O(1)` 跳转到 `NodesBySourceId[TargetSourceId]` 并沿真实父链回溯及向下继续扩展，**无需运行时字符串模糊查找**；
   - 若边为 `ExternalTable`（如 `61, 14303, 8753, 1827, 45340` 指向 `DRUG_TABLE`），保留当前路径已得的亚目码（如 `T50.9`），同时向结果附加 `ExternalTableHint(TargetExternalTable, Reason)` 供 Phase 2 专业策略路由或人工核验使用；
   - 若边尚处于 `Unresolved / Ambiguous`，按 `TargetPathTokensJson`（如 `[三体性, 13]`）回退动态匹配并记入审计告警。
2. **四类转引差异化处理**：
   - `See`（`- 见`）与 `CurrentTranslation`（`- 现译名`）：若当前节点无编码，自身不产码，强制跳转到目标主导词并沿目标子词继续扩展；
   - `SeeAlso`（`另见`）与 `SeeCondition`（`另见情况`）：保留原路径（如有编码，如 `50429` 无编码则跳过自身只查目标，如 `11470 疱疹 B00.9` 与 `14314 药物 T88.7` 则原路径与转引目标路径并行送入语义/规则校验）。
3. **防死循环**：每条扩展链维护 `VisitedRedirectTargets`（按 `EdgeId / TargetSourceId + Depth`），超过 `MaxRedirectDepth = 3` 或重复命中同一 `(SourceId, TargetSourceId)` 立即终止并记录 `RedirectLoopDetected`。

## 7.4 路径语义一致性校验（离线 + 运行时双重防错挂）

`IPathSemanticValidator` 对每条候选路径执行 6 项确定性检查：

1. **离线质检表拦截**：若路径中任一节点的 `DataQualityStatus == "Blocked"`，路径判为 `Invalid`；若 `== "Suspect"`，路径降级为 `PathSemanticStatus.Suspect`。
2. **微生物/病原体跨属冲突检查（消费 `TaxonClass` 标签，运行时精准拦截 TC-STD-004）**：
   - 校验规则：遍历路径上每一个携带 `TaxonClass` 标签的节点（如 `42744 肠病毒` → `Virus`），若与诊断主病原体所属大类（如 `大肠杆菌` → `Bacteria`）冲突，或节点英文词 `enterovirus` 与父子声称路径语义矛盾，立即判定 **`PathSemanticStatus.Suspect`**，记录 `ConflictReason = "PathogenTaxonMismatch: 节点[肠病毒/Virus]与诊断病原体[大肠杆菌/Bacteria]跨属冲突"`，**并可选自动上报一条待审 `IndexDataQualityIssue`**。
3. **核心疾病类型一致性检查（拦截 TC-STD-006 跨类型误匹配）**：
   - 如诊断为 `FoodPoisoning`（食物中毒），而路径命中非食物中毒普通肠炎路径（如 `42714 → 42789 葡萄球菌性 A04.8`），判定为 `Invalid/Deprioritized`（`DiseaseTypeMismatch`）。
4. **解剖部位与系统一致性检查**：如诊断明确提及“肠道”而路径指向全身/败血症专用码 `A41.4`（且无败血症实体），直接判定 `Invalid`（`MissingCoreCondition: Sepsis`）。
5. **未消费核心实体检测**：若诊断包含核心实体（如 `A` 和 `B` 并发），而单条路径只覆盖了 `A`，标记 `CoveragePartial` 供归并器与规则验证器判断是否需要双编码。
6. **泛化 vs 专门路径比较标记**：在同一诊断下同时存在专门路径（如 `1032 瘢痕 → 1064 脉络膜视网膜 → 1065 手术后 → H59.8`）与泛化并发症路径（如 `2192 并发症 → 2819 眼 → 2820 手术后 → H59.9`）时，为泛化路径标注 `OverriddenByMoreSpecificPath(H59.8)`。

## 7.5 候选编码归并与跨路径处理

- **同编码归并**：按规范化 `PrimarySubcategoryCode`（及星剑对）分组。同一编码的多条有效路径（如 TC-STD-002 的 `42794` 和 `11541` 均得 `A02.0`，TC-STD-006 的 3 条路径均得 `A05.0`，TC-STD-012B 的 3 条路径均得 `T81.4`）合并为一个 `SubcategoryCandidateGroup`，**完整保留 `PathEvidenceList`**，并将组状态升格为 `MultiPathSameCode`。
- **不同编码竞争保留**：不同编码（如 `T81.4` 与 `B00.9`、`A15.0` 与 `A15.2`）保留为多个竞争候选组，交由规则引擎决定是**互斥二选一**、**合法双重/组合编码**还是**`RulePending`**。

---

# 八、分类表规则引擎、JSON DSL 与 `.9` 具体性复核

## 8.1 规则引擎架构与 JSON DSL Schema

`IcdClassificationRule` 表通过 `ConditionJson` 与 `ActionJson` 表达可版本化、可解释的确定性规则。第一阶段支持 **8 种规则类型**，并按严格优先级执行：

| 执行顺序 | 规则类型 (`RuleType`) | 作用说明 |
|---|---|---|
| 1 | `Excludes1` | 互斥排除：当规则条件满足时，硬性否决目标编码组（标记 `RejectedByRule`） |
| 2 | `Excludes2` | 并存排除说明：提示两码通常不同时包含，需结合诊断确认是否独立并发 |
| 3 | `Includes` | 包含项验证：显式确认某临床表述明确包含在该亚目内 |
| 4 | `SpecificityReview` | **`.9` 二次具体性复核**：检查是否存在更具体子码或是否满足 `.8` 官方定义 |
| 5 | `UseAdditionalCode` | 要求附加编码（如感染编码后附 `U89.x` 耐药码，或星剑双码核验） |
| 6 | `CodeFirst` / `Sequencing` | 主次顺序裁决：规定主编码与附加编码排列顺序 |
| 7 | `Combination` | 多实体组合编码核验（决定是否合并为单码或双码并存） |

### JSON DSL 结构定义
- **`ConditionJson` 支持算子**：`all`（与）、`any`（或）、`not`（非）、`hasCode`、`hasEntity(dimension, value)`、`hasAssertion(dimension, status)`、`hasRelation(type)`、`missingSpecificDrug`、`hasUnmappedModifier`。
- **`ActionJson` 支持动作**：`rejectCode`、`confirmIncludes`、`requireAdditionalCode`、`suggestMoreSpecific(code, requireReview)`、`setRuleStatus(Passed|RulePending|ManualReviewRequired)`、`setSequencing(primary, secondary)`、`emitMessage`。

## 8.2 第一阶段预置示范规则集（覆盖 TC-STD 关键边界）

以下 5 条示范规则 JSON 随 Phase 1 种子脚本导入 `IcdClassificationRule`（`SourceCitation` 明确标注来源，便于后续导入国家/WHO 第一卷官方全量规则时平滑替换）：

#### 规则 1：`.9` 具体性复核示范规则 — `A04.9` vs `A04.8`（用于 TC-STD-005）
```json
{
  "ruleCode": "RULE-SPEC-A049-001",
  "ruleType": "SpecificityReview",
  "targetCodeExpr": "A04.9",
  "sourceCitation": "ICD-10第一卷-A04类目示范复核规则",
  "conditionJson": {
    "all": [
      { "hasCode": "A04.9" },
      { "hasEntity": { "dimension": "Pathogen", "valueIn": ["厌氧菌"] } }
    ]
  },
  "actionJson": {
    "setRuleStatus": "ManualReviewRequired",
    "suggestMoreSpecific": { "candidateCode": "A04.8", "requireEvidence": "需核验厌氧菌是否归入A04.8特指细菌性肠道感染定义及是否缺少具体菌种" },
    "forbidAutoReplaceDot9ToDot8": true,
    "emitMessage": "命中.9编码A04.9：检测到病原体类别[厌氧菌]，但缺少具体菌种；A04.8作为待核验候选保留，禁止机械替换.9"
  }
}
```

#### 规则 2：无败血症禁止选用 `A41.4` 排除规则（用于 TC-STD-005）
```json
{
  "ruleCode": "RULE-EXCL1-A414-001",
  "ruleType": "Excludes1",
  "targetCodeExpr": "A41.4",
  "sourceCitation": "ICD-10第一卷-败血症适用前置条件规则",
  "conditionJson": {
    "all": [
      { "hasCode": "A41.4" },
      { "not": { "hasEntity": { "dimension": "CoreDisease", "valueIn": ["败血症", "脓毒症"] } } }
    ]
  },
  "actionJson": {
    "rejectCode": "A41.4",
    "setRuleStatus": "Failed",
    "emitMessage": "诊断未包含败血症/脓毒症核心病变，严禁因病原体为厌氧菌而输出A41.4"
  }
}
```

#### 规则 3：单耐药未指明具体药物禁止确认 `U89.8`（用于 TC-STD-008）
```json
{
  "ruleCode": "RULE-ADD-U898-001",
  "ruleType": "UseAdditionalCode",
  "targetCodeExpr": "U89.8",
  "sourceCitation": "ICD-10第一卷-U89耐药菌株附加编码示范规则",
  "conditionJson": {
    "all": [
      { "hasCode": "U89.8" },
      { "hasAssertion": { "dimension": "DrugResistance", "status": "PresentPositive" } },
      { "missingSpecificDrug": true }
    ]
  },
  "actionJson": {
    "setRuleStatus": "RulePending",
    "downgradeToConditional": true,
    "emitMessage": "诊断仅说明单耐药而未指明具体抗结核/抗菌药物名称，U89.8不能作为已确认附加码，保留为待核验/需补充具体药物"
  }
}
```

#### 规则 4：伤寒并发其他疾病 / 操作后疱疹切口感染组合规则缺失兜底（`RulePending` 示例）
```json
{
  "ruleCode": "RULE-COMB-PENDING-001",
  "ruleType": "Combination",
  "targetCodeExpr": "T81.4+B00.9|A01.0+J40",
  "sourceCitation": "Phase1-组合与顺序规则缺省护栏",
  "conditionJson": {
    "any": [
      { "all": [ { "hasCode": "T81.4" }, { "hasCode": "B00.9" } ] },
      { "all": [ { "hasCode": "A01.0" }, { "hasCode": "J40" } ] }
    ]
  },
  "actionJson": {
    "setRuleStatus": "RulePending",
    "emitMessage": "存在跨主导词多编码组合候选，第一卷官方组合/顺序规则尚未加载，标记RulePending待分类规则核验"
  }
}
```

#### 规则 5：药物过量禁止归入 `T88.7` 且需核验第 20 章外因编码（用于 TC-STD-014）
```json
{
  "ruleCode": "RULE-EXCL1-T887-001",
  "ruleType": "Excludes1",
  "targetCodeExpr": "T88.7",
  "sourceCitation": "ICD-10第一卷-T88.7与第19章药物过量/中毒区分规则",
  "conditionJson": {
    "all": [
      { "hasCode": "T88.7" },
      { "hasEntity": { "dimension": "Etiology", "valueIn": ["过量", "药物过量", "中毒"] } }
    ]
  },
  "actionJson": {
    "rejectCode": "T88.7",
    "setRuleStatus": "Failed",
    "emitMessage": "T88.7仅适用于恰当使用正确药物的有害效应；诊断明确为过量(Overdose)，硬性排除T88.7并收束至T50.9/T36-T50药物中毒及第20章外因待核验"
  }
}
```

## 8.3 `.9` 具体性复核状态机与 `RulePending` 兜底策略

```mermaid
flowchart TD
    A["候选组编码以 .9 结尾 (或存在 .9 候选)"] --> B{"是否存在关联 SpecificityReview 规则?"}
    B -->|"否"| C["标记 SpecificityReview = NotConfigured / RulePending"]
    B -->|"是"| D["检查诊断已解析部位/病原体/性质"]
    D --> E{"是否完全满足某更具体子码的官方定义?"}
    E -->|"是"| F["保留或提升该具体子码，记录依据"]
    E -->|"否"| G{"是否明确满足 .8 的官方适用定义?"}
    G -->|"是"| H["允许采用 .8，保留原因"]
    G -->|"否"| I["保留 .9 或置为 ManualReviewRequired，严禁机械改写为 .8"]
```

**全局 `RulePending` 兜底铁律**：
- 只要诊断满足以下任一情况，且规则库中没有一条**状态为 `Approved` 且 `SourceCitation` 非空**的规则覆盖该组合，规则验证器**必须**返回 `RuleValidationStatus.RulePending`：
  1. 存在 ≥ 2 个独立有效编码候选组且属于不同疾病/并发症/操作关系（如 `A01.0 + J40`、`T81.4 + B00.9`、`A15.1 + U89.8`）；
  2. 存在未在索引路径及规则库中确认的多重编码顺序要求；
  3. 候选编码组仅命中索引表但缺少对应类目的 `Includes/Excludes` 官方规则条目（当 `options.requireRuleValidation = true` 时）。

---

# 九、第二段核心算法：国家临床版 2.0 受控下钻与排序体系

## 9.1 受控下钻设计原则（严格锁定第一段范围）

第二段落码的目标是解决“索引树仅到 3/4 位标准亚目码，而临床业务需要 6~11 位国家临床版 2.0 扩展码”的断层问题，同时杜绝纯文本匹配临床版导致的跨章误码。

**核心约束**：
1. **范围锁定**：默认仅在第一段通过语义校验且未被硬否决的候选组的 `SubcategoryPrefix` 集合内检索 `IcdClinicalCode`（`IsCategoryHeader = 0`）。例如：第一段得到 `B00.9`，第二段**只检索 `B00.9*` 下扩展码**，绝不会跨去匹配 `H59.800x022 操作后后疱疹感染`（彻底防护 TC-STD-012A）。
2. **状态继承**：临床扩展码继承第一段亚目码的验证状态——若第一段是 `ConditionalCandidate`（如 TC-STD-010 的 `A15.1`）或 `RulePending`，下钻得到的 `A15.109` 必须**保持相同的条件/待核验状态**，不得“洗白”为 `ExactPathMatch`。

## 9.2 第二段下钻匹配评分算法

在指定 `SubcategoryPrefix` 下的所有 `IcdClinicalCode`（通常每个亚目下仅 1~30 条，内存计算耗时 < 0.2ms）按以下确定性特征打分匹配：

1. **提取诊断临床版特征集**：合并 `CoreDisease` + `AnatomicalSite` + `Pathogen` + `PathogenSubtype` + `TestMethod/Result` + `TreatmentHistory` + `DrugResistance` + `Procedure` + `TemporalRelation` + `UnmappedModifiers`（如“增殖型”、“慢性”、“隐匿型”、“干酪性”、“涂阴”、“培阳”、“复治”、“单耐药”）。
2. **逐条比对扩展码的 `CleanDiseaseName` 与 `ExtractedTokensJson`**：
   - **冲突硬过滤**：若扩展码明确标注了与诊断**相反**的属性（如诊断为 `涂阴` 而扩展码含 `涂阳`；诊断为 `复治` 而扩展码明确写 `初治`；诊断为 `痰镜检(+)` 而扩展码写 `痰镜检(-)`），**立即淘汰该扩展码**！
   - **未提及护栏**：若扩展码要求额外的关键检查阳性（如 `涂阳`）而诊断中该检查为 `NotMentioned`，不允许作为首选推荐。
   - **正命中加分项**：
     - 完整字面精确匹配（如 `猪霍乱沙门菌肠炎` == `A02.000x010`、`白内障术后玻璃体综合征` == `H59.001`、`手术后视网膜瘢痕` == `H59.804`）→ 最高优先级（`ClinicalMatchType = ExactClinicalMatch`）；
     - 消费第一段留下的 `UnmappedModifiers` 数量（如消费“慢性”+“隐匿型”命中 `A03.900x005 慢性隐匿型菌痢`；消费“增殖型”命中 `A15.109 增殖型肺结核，痰培养(+)`）；
     - 星剑主副码匹配度（如伤寒并发脑膜炎/肺炎）。
3. **兜底输出**：若该亚目下无具体消费修饰词的扩展码，优先匹配标准亚目对应的 `.x00 / .000` 主编码（如 `A01.000`、`B00.900`），或返回 `ClinicalMatches = []`（仅输出第一段标准亚目码，不强行凑数）。

## 9.3 同 3 位类目只读交叉印证（`ClinicalCrossCheckAlert`）

为解决“索引树少数分支数据缺失或错挂，但国家临床版 2.0 同类目下存在精确词条”的问题（典型案例：**TC-STD-001 伤寒并发支气管炎**、**TC-STD-004 新生儿肠致病性大肠杆菌肠炎**），引入只读交叉印证器：

- **检索范围严格限定**：仅在第一段候选的 **3 位类目 `Category3Prefix`**（如 `A01`、`A04`、`A15`）下检索临床版 2.0，**严禁全库跨章扫描**。
- **触发条件**：当同 3 位类目下的其他亚目（`SubcategoryPrefix != 第一段亚目`）中存在能够覆盖更多诊断关键要素（如同时覆盖“伤寒+支气管炎”的 `A01.000x012`，或同时覆盖“新生儿+肠致病性+大肠杆菌+肠炎”的 `A04.000x001`）且不发生属性冲突的临床版词条时：
  - **绝对禁止**直接替换第一段结果或将错挂树标为 `Valid`；
  - 写入响应的 `clinicalCrossCheckAlerts[]` 数组，标注 `AlertType = "HigherCoverageInSameCategory3"`、`SuggestedSubcategory`、`SuggestedClinicalCode`、`Reason`（例如：“索引树42744→42745存在跨属错挂嫌疑，但临床版2.0同A04类目下存在精确词条 A04.000x001，请分类规则/人工复核确认”）。

## 9.4 五级硬性分桶排序与双层置信度体系

废除 V1.1 的黑盒加权百分比总分，排序器严格按 **`BucketRank`（越低越优先） + 桶内特征比较元组** 进行确定性排序：

| 桶级别 | 涵盖决策状态 | 排序位置 |
|---|---|---|
| **Bucket 1** | `ExactPathMatch`、`MultiPathSameCode`（规则通过或非组合单码路径完整） | 最优候选区 |
| **Bucket 2** | `RulePending`（索引路径完整有效，仅待第一卷组合/顺序规则确认） | 待核验主候选区 |
| **Bucket 3** | `ConditionalCandidate`、`UnmappedModifierPending`、`MultipleCodeCandidates`（缺关键条件或存在多分支歧义） | 有条件/歧义区 |
| **Bucket 4** | `PartialPathMatch`（仅覆盖部分核心实体，或泛化路径已被更具体路径覆盖） | 低优先级参照区 |
| **Bucket 5** | `SemanticConflict`（树错挂存疑 `Suspect`） | 仅作告警展示，不作主推 |
| *(过滤)* | `RejectedByRule` / `Invalid` | 默认隐藏（调试模式 `includeRejected=true` 可返回） |

**桶内特征比较元组**（按顺序逐项比较，全透明可解释）：
1. `IsSpecializedPathOverGeneric`（专门路径优先于泛化并发症路径，如 `H59.8` 优先于 `H59.9`）；
2. `MatchedCoreElementsRatio`（覆盖的核心疾病/病原体/部位/检查要素比例）；
3. `SupportingPathCount`（多路径归并支持路径条数）；
4. `PathSemanticCompleteness`（非空/非转引直接匹配优先，精准临床版匹配加权）；
5. `PrimaryCode` 字典序（保证同等条件下输出完全确定、可复现）。

**分维度置信度向量（禁止对外输出单一“编码正确率%”）**：
每个候选组输出 `ConfidenceVector`：`{ parseConfidence, leadTermConfidence, pathMatchConfidence, clinicalDrillDownConfidence, ruleVerificationStatus }`。

---

# 十、统一 REST API 契约、`appsettings.json` 配置与异常降级矩阵

## 10.1 API 接口清单

| 方法与路由 | 用途 |
|---|---|
| `POST /api/v1/icd/match` | **核心二段式多路径匹配接口**（同时兼容路由别名 `POST /api/v1/icd/matching`） |
| `POST /api/v1/icd/match/batch` | 批量诊断匹配（受控并发，单批上限配置化） |
| `POST /api/v1/icd/parse` | 仅执行 P1~P6 结构化解析调试（不走索引匹配） |
| `GET /api/v1/icd/match/{matchId}` | 按审计 ID 查询历史匹配全量结果与证据 |
| `GET /api/v1/icd/index/nodes/{sourceId}/path` | 查询指定 `SourceId` 的真实父链回溯 |
| `GET /api/v1/icd/index/nodes/{sourceId}/children` | 查询指定 `SourceId` 的直接子节点 |
| `GET /api/v1/icd/index/search` | 按关键词检索内存快照索引节点 |
| `GET /api/v1/icd/clinical/by-subcategory/{subcat}` | 查询某 3/4 位亚目下的国家临床版 2.0 扩展码 |
| `POST /api/v1/icd/review` | 提交人工复核操作（确认/否决路径、标记 `Suspect`、记录终码） |
| `GET /api/v1/icd/datasets/active` | 查询当前激活的 5 维版本信息与内存快照健康状态 |
| `POST /api/v1/admin/datasets/import` | 管理员上传导入 Excel 知识资产并执行 8 项离线质检 |
| `POST /api/v1/admin/datasets/{versionId}/activate` | 激活指定版本并触发进程内快照原子热切换 |
| `GET /api/v1/admin/datasets/{versionId}/quality-report` | 查看导入质检体检报告（转引解析率、语义标签冲突、疑似错挂等） |
| `POST /api/v1/admin/index/redirects/{edgeId}/review` | 审核/修正断裂或歧义转引边的目标 `TargetSourceId` |
| `POST /api/v1/admin/index/semantic-tags/review` | 审核/新增/覆盖节点语义标签并支持触发快照热切换 |
| `POST /api/v1/admin/rules/import` | 导入 JSON DSL 规则包并触发快照热切换 |

## 10.2 核心匹配接口请求与响应契约

### 请求示例 (`POST /api/v1/icd/match`)
```json
{
  "diagnosisText": "增殖型肺结核，痰培养(+)",
  "context": {
    "ageGroup": null,
    "sex": null,
    "encounterType": "Inpatient"
  },
  "options": {
    "maxLeadTermCandidates": 5,
    "enableClinicalV2DrillDown": true,
    "enableClinicalCrossCheckAlert": true,
    "requireRuleValidation": true,
    "includeAlternativePaths": true,
    "includeSuspectPaths": true,
    "includeRejected": false
  }
}
```

### 响应示例（严格对应二段式落码与完整证据链）
```json
{
  "matchId": "9f2a1d34-6b7c-4e8a-9d10-1234567890ab",
  "requestStatus": "NeedReview",
  "input": "增殖型肺结核，痰培养(+)",
  "normalizedInput": "增殖型肺结核,痰培养(+)",
  "strategyCode": "COMMON_ICD",
  "requiresManualReview": true,
  "parsedDiagnosis": {
    "entities": [
      { "entityId": "e1", "dimension": "CoreDisease", "surfaceText": "结核", "normalizedValue": "结核", "status": "PresentPositive", "textStart": 3, "textLength": 3 },
      { "entityId": "e2", "dimension": "AnatomicalSite", "surfaceText": "肺", "normalizedValue": "肺", "status": "PresentPositive", "textStart": 3, "textLength": 1 },
      { "entityId": "e3", "dimension": "ClinicalSubtype", "surfaceText": "增殖型", "normalizedValue": "增殖型", "status": "PresentPositive", "textStart": 0, "textLength": 3 }
    ],
    "testEvidences": [
      { "testType": "SputumCulture", "status": "PresentPositive", "surfaceText": "痰培养(+)" },
      { "testType": "SputumSmear", "status": "NotMentioned", "surfaceText": null }
    ]
  },
  "candidateGroups": [
    {
      "rank": 1,
      "bucketRank": 3,
      "decisionStatus": "ConditionalCandidate",
      "subcategoryCode": "A15.1",
      "secondaryCode": null,
      "isDaggerStar": false,
      "isIncomplete": false,
      "conditionWarnings": [
        "索引节点18851要求[仅被培养]，但诊断未提及痰镜检结果(NotMentioned)，不能确认非涂阳"
      ],
      "pathEvidence": [
        {
          "pathId": "P-001",
          "leadTerm": "结核",
          "sourceIds": [18793, 18843, 18847, 18851],
          "pathNames": ["结核(病)", "肺", "确定的", "仅被培养"],
          "semanticStatus": "Conditional",
          "redirectChain": []
        }
      ],
      "ruleValidation": {
        "status": "Passed",
        "matchedRuleCodes": [],
        "messages": []
      },
      "clinicalV2Candidates": [
        {
          "clinicalCode": "A15.109",
          "diseaseName": "增殖型肺结核，痰培养(+)",
          "matchType": "ConsumedUnmappedModifier",
          "consumedModifiers": ["增殖型", "痰培养(+)"],
          "inheritedDecisionStatus": "ConditionalCandidate"
        }
      ],
      "confidenceVector": {
        "parseConfidence": 0.98,
        "leadTermConfidence": 1.0,
        "pathMatchConfidence": 0.78,
        "clinicalDrillDownConfidence": 0.95
      }
    }
  ],
  "clinicalCrossCheckAlerts": [],
  "unmappedModifiersInIndex": ["增殖型"],
  "unmappedModifiersFinal": [],
  "versions": {
    "indexDataset": "IDX-2026-V1",
    "clinicalV2Dataset": "CLIN-V2.0-2022",
    "termDict": "TERM-DICT-V1.0.0",
    "ruleSet": "RULE-DEMO-V1.0.0",
    "engine": "2.1.0"
  },
  "durationMs": 14
}
```

## 10.3 `appsettings.json` 核心配置清单

```json
{
  "ConnectionStrings": {
    "IcdEngineDb": "Server=localhost;Database=IcdMatchingEngine;Integrated Security=true;TrustServerCertificate=true;"
  },
  "MatchingLimits": {
    "MaxLeadTermCandidates": 5,
    "MaxTreeDepth": 10,
    "MaxRedirectDepth": 3,
    "MaxPathsPerLeadTerm": 50,
    "MaxTotalVisitedNodes": 2000,
    "MaxBatchSize": 100
  },
  "FeatureFlags": {
    "EnableClinicalV2DrillDown": true,
    "EnableClinicalCrossCheckAlert": true,
    "StrictRulePendingOnMultiCode": true,
    "EnableExternalAiParser": false,
    "EnableVectorRetriever": false
  },
  "Snapshot": {
    "WarmupOnStartup": true,
    "FailStartupIfNoActiveDataset": false
  }
}
```

## 10.4 异常与降级矩阵

| 异常场景 | 处理策略 | 禁止行为 |
|---|---|---|
| 未激活任何 `COMMON_INDEX` 数据集 | API `/match` 返回 `503 ServiceUnavailable` 与明确引导提示 | 禁止回退到硬编码字典 |
| 未激活 `CLINICAL_V2` 数据集 | 第一段亚目码照常输出，`clinicalV2Candidates` 返回空且附加 `Warning` | 禁止伪造扩展码 |
| 规则集无覆盖当前组合编码 | 返回 `RulePending` 与候选代码组 | 禁止默认通过为 `Passed` |
| 索引树检测到环路或超限 | 截断当前分支、记录结构异常日志，不影响其余并行路径 | 禁止死循环卡死请求 |
| Phase 2 AI/向量服务超时（当启用时） | 自动降级回 Phase 1 纯规则+内存检索基线，审计记录 `Degraded=true` | 禁止跳过规则校验 |

---

# 十一、TC-STD-001 至 TC-STD-014 实测夹具与自动化测试规范

> 下表所有 `SourceId`、节点中文名与《国家临床版 2.0》对照码均经工作区真实 Excel 核验确认。集成测试必须从数据库/快照动态构造路径，**严禁在业务代码中写死任何案例分支**。

## 11.1 15 组标准回归测试夹具明细表

| 用例编号 | 测试输入 | 解析关键要求 | Stage 1 真实索引路径与预期亚目码 | 规则 / 语义校验预期 | Stage 2 临床版 2.0 预期 |
|---|---|---|---|---|---|
| **TC-STD-001** | `伤寒并发支气管炎` | `CoreDisease=伤寒`, `Complication=支气管炎`, 关系 `COMPLICATED_BY` | `34128 伤寒 → A01.0`；`49064 支气管炎 → J40`（`34128` 下无支气管炎子节点） | 保留组合竞争；未加载官方合并规则前返回 **`RulePending`** | 同 3 位类目 `A01` 交叉印证发现 **`A01.000x012 伤寒并发支气管炎`**，生成 `ClinicalCrossCheckAlert` 提示核验 |
| **TC-STD-002** | `猪霍乱沙门菌肠炎` | `CoreDisease=肠炎`, `Pathogen=沙门菌`, `Subtype=猪霍乱`, `CAUSED_BY` | 1) `42714 小肠炎 → 42794 沙门菌(猪霍乱) → A02.0`<br>2) `11051 感染 → 11537 沙门菌 → 11538 伴有(空) → 11541 胃肠炎 → A02.0` | 同编码归并 `MultiPathSameCode(A02.0)`，保留两条 `PathEvidence`；不把猪霍乱另建病 | 精确匹配 **`A02.000x010 猪霍乱沙门菌肠炎`** |
| **TC-STD-003** | `慢性隐匿型菌痢` | 缩写 `菌痢→细菌性痢疾`；保留修饰词 `慢性`、`隐匿型` | `21647 痢疾 → 21675 细菌性 → A03.9`（及 `21683 志贺菌 → A03.9`） | 索引层 `UnmappedModifiers=["慢性","隐匿型"]`；不误套阿米巴痢疾 | 在 `A03.9` 下消费两修饰词，精准落码 **`A03.900x005 慢性隐匿型菌痢`** |
| **TC-STD-004** | `新生儿肠致病性大肠杆菌肠炎` | `Pathogen=大肠杆菌`, `Subtype=肠致病性`, `NeonatalContext=PresentPositive` | 有效：`42714→42736→42738→42751(A04.4)`、`10665→10711→10720(A04.4)`；<br>错挂：`42714→42736→42738→42744 肠病毒(A08.3)→42745 肠病原性(A04.0)` | **`42744→42745` 强制标记 `SemanticConflict/Suspect`**（Virus vs Bacteria）；不推导先天性感染 | 保留 `A04.4` 候选；同类目 `A04` 交叉印证提示 **`A04.000x001 新生儿肠致病性大肠杆菌肠炎`** 待复核 |
| **TC-STD-005** | `肠道厌氧菌感染` | `Site=肠道`, `Pathogen=厌氧菌`, `Sepsis=NotMentioned` | `42714→42736→42738→42757 细菌 NEC → A04.9` 及 `42758 特指的 NEC → A04.8` | 规则否决 `A41.4`；触发 `.9` 复核，禁止将 `A04.9` 机械转为 `A04.8`，标为 `ManualReviewRequired` | 在 `A04.8` 下发现 **`A04.800x004 肠道厌氧菌感染`**（随 `A04.8` 待核验状态保留） |
| **TC-STD-006** | `葡萄球菌食物中毒` | `DiseaseType=FoodPoisoning`, `Pathogen=葡萄球菌` | 1) `49725→49736 → A05.0`<br>2) `49767→49800→49801 → A05.0`<br>3) `49767→49800→49804→49807 → A05.0` | 3 条路径归并 `MultiPathSameCode(A05.0)`；语义校验排除肠炎 `42714→42789(A04.8)` | 精准落码 **`A05.000x001 葡萄球菌食物中毒`**（主）及 `A05.000` |
| **TC-STD-007** | `肺结核（显微镜检证实）` | `TestMethod=MicroscopyUnspecified`, `TestResult=PresentPositive` | `18793→18843→18847(空)→18849(A15.0 痰镜检)` 与 `18850(A15.2 组织学)` 并列 | 禁止将“显微镜检”自动等价为痰镜检；`A15.0` 与 `A15.2` 并列 `MultipleCodeCandidates` 待澄清 | `A15.0` 存在 `A15.000x001 肺结核(显微镜检证实)`，仍保留 `A15.2` 歧义提示 |
| **TC-STD-008** | `继发性肺结核（复治，单耐药）涂阴培阳` | `TreatmentHistory=复治`, `Resistance=单耐药(SpecificDrug=NotMentioned)`, `Smear=Negative`, `Culture=Positive` | 主路径：`18793→18843→18847→18851 → A15.1`；<br>耐药：`11051→11067→11068(U89.9)→11073(U89.8)` 及 `24532→24533→24538(U89.8)` | 硬否决 `A15.0`（涂阴）与 `A16.0`（培阳）；规则降级 `U89.8`（缺具体药名）并标多码组合 `RulePending` | `A15.1` 下钻输出主候选；**严禁**将复治误套入 `A15.000x011`(初治+涂阴培阳) |
| **TC-STD-009** | `肺干酪性结核，痰镜检(+)` | `Morphology=干酪性`, `SputumSmear=PresentPositive` | `18793 结核(干酪样) → 18843 肺 → 18847(空) → 18849 → A15.0` | 非必要括号修饰词“干酪样”消费“干酪性”；穿透空节点 `18847`；禁止输出 `A15.1/A15.2/A16.0/A16.2` | 精准落码 **`A15.002 肺干酪性结核，痰镜检(+)`** |
| **TC-STD-010** | `增殖型肺结核，痰培养(+)` | `ClinicalSubtype=增殖型`, `SputumCulture=PresentPositive`, `SputumSmear=NotMentioned` | `18793→18843→18847→18851 仅被培养 → A15.1` | 痰镜检 `NotMentioned` 不能证实“仅被培养”，标为 **`ConditionalCandidate`**；不将“增殖型”改为“增生性” | 在 `A15.1` 下消费“增殖型”落码 **`A15.109 增殖型肺结核，痰培养(+)`**（继承 `ConditionalCandidate` 状态） |
| **TC-STD-011** | `白内障术后玻璃体综合征` | `CoreDisease=玻璃体综合征`, `Procedure=白内障手术`, `FOLLOWING_PROCEDURE` | `50429 综合征(空) → 50451 玻璃体(白内障手术后) → H59.0` | 空编码主导词 `50429` 正常穿透；不拆分为白内障 + 普通玻璃体病 | 精准落码 **`H59.001 白内障术后玻璃体综合征`** |
| **TC-STD-012A** | `操作后疱疹感染；感染部位未说明；疱疹类型未特指` | `FOLLOWING_PROCEDURE`, `Site=NotMentioned`, `LOCATED_AT_WOUND=NotApplicable` | `11051→11470(B00.9)` 与 `11051→11473(B00.9)`；`2192→2200(空)` 无直接子节点 | 门控阻止 `11596/11597/2717 (T81.4)`；合并双路径得 `B00.9` | 仅检索 `B00.9*` 临床码，**绝对禁止**误中眼科 `H59.800x022` |
| **TC-STD-012B** | `操作后疱疹感染；感染部位为手术切口或手术伤口；疱疹类型未特指` | `FOLLOWING_PROCEDURE` + `LOCATED_AT_WOUND` | `T81.4`（3条：`11051→11596`、`11051→11597`、`2192→2668→2717`）与 `B00.9`（2条） | 分别归并 `T81.4` 与 `B00.9`；未加载第一卷组合规则返回 **`RulePending`** | `T81.4` 下钻候选 **`T81.406 手术后切口感染`**，随组保持 `RulePending` |
| **TC-STD-013** | `手术后视网膜瘢痕` | `CoreDisease=瘢痕`, `Site=视网膜`, `FOLLOWING_PROCEDURE` | 专门路径：`1032 瘢痕 → 1064 脉络膜视网膜(H31.0) → 1065 手术后 → H59.8`；<br>泛化路径：`2192→2819 眼→2820 手术后 → H59.9` | `H59.8`（Bucket 1/2）严格压倒泛化 `H59.9`（Bucket 4）；不直接选中间节点 `H31.0` 或根 `L90.5` | 在 `H59.8` 下精准落码 **`H59.804 手术后视网膜瘢痕`** |
| **TC-STD-014** | `药物过量引起的局部过敏` | `CoreDisease=局部过敏/过敏`, `Substance=药物(SpecificDrug=NotMentioned)`, `ExposureMode=过量(Overdose)`, `CAUSED_BY`, `PoisoningIntent=NotMentioned`, `PlaceOfOccurrence=NotMentioned` | 1) `58 阿蒂斯现象或反应[局部过敏] → 59 由于(空) → 60 过量或给错或服错药物 → T50.9`（方括号别名命中）；<br>2) `14302 过量(药物) → T50.9`；<br>3) `8665 反应(空) → 8744 药物 NEC → 8752 过量或中毒 → T50.9`；<br>4) `14304→14314(另见)→1785 变态反应→1825→1826 给错或服错药物 NEC → T50.9`（子节点 `61/14303/8753/1827` 提示按具体药名见《药物和化学制剂表》） | 4 条路径归并 `MultiPathSameCode(T50.9)`；规则/语义硬排除 `T88.7`（仅限恰当使用正确药物）、`T78.2`（`Anaphylaxis` 全身休克）及 `L27.1`；`.9` 复核因缺具体药名合法保留 `T50.9`；因缺第 20 章外因意图与场所标记 **`RulePending`** | 锁定 `T50.9` 下钻落码 **`T50.900 药物、药剂和生物制品中毒，其他和未特指的`** / **`T50.900x001 药物中毒`**（继承 `RulePending`）；**严禁**误中 `T88.701 药物过敏反应` |

## 11.2 性能与质量验收指标

| 指标维度 | 第一阶段门禁目标 | 验证方法 |
|---|---|---|
| TC-STD-001 ~ 014（15 组）自动化回归通过率 | **100%**（全部断言精确通过） | `dotnet test` 集成测试 |
| 路径证据 `SourceId` 可追溯率 | **100%**（无任何无源路径编码） | 响应断言校验 |
| 硬性规则/语义冲突违规通过率 | **0%**（004 错挂、005 `A41.4`、008 `A15.0/A16.0`、012A `T81.4/H59.800x022`、014 `T88.7/T78.2/T88.701` 全拦截） | 负向用例断言 |
| 内存快照单次匹配延迟（P95 / P99） | **P95 ≤ 100ms，P99 ≤ 200ms**（纯规则+内存快照模式） | BenchmarkDotNet + 100 并发压测 |
| 51,268 + 35,867 数据导入完整性误差 | **0 条丢失，0 乱码，0 孤儿节点** | 导入后 SQL 对账校验 |

---

# 十二、Phase 1.1 至 Phase 1.8 开发实施计划与验收门禁

按以下严格顺序推进，**前一阶段验收门禁全部通过后方可进入下一阶段**：

### Phase 1.1：解决方案骨架与 SQL Server 2022 建库
- **任务**：创建 `ICD.MultiPathEngine.sln` 9 个工程与 4 个测试工程；配置 `Directory.Build.props` 与 `global.json`（.NET 10）；执行第 5 章全部 13 张表 DDL；搭建 Serilog、全局异常中间件、OpenTelemetry 骨架。
- **门禁**：`dotnet build` 0 警告 0 错误；SQL Server 13 张表及索引创建成功。

### Phase 1.2：确定性 Excel 导入器、转引/语义结构化与离线质检中心
- **任务**：实现 `CommonIndexExcelImporter`（4.2 节全部正则清洗、拆分 `IcdIndexNodeCode`、生成 `IcdIndexNodeClosure`、预解析 `IcdIndexRedirectEdge` 转引图谱、自动初标 `IcdIndexNodeSemanticTag` 语义标签、导出冷启动词典草稿）与 `ClinicalV2ExcelImporter`；实现 8 项离线质检自动扫描并写入 `IndexDataQualityIssue`；实现管理员导入/激活/质检报告与转引/语义标签审核接口。
- **门禁**：导入 `ICD诊断索引表.xlsx` 核对 **51,268** 行、最大 69 字符双码组无截断无 `?` 乱码；导入 `国家临床版 2.0` 核对 **35,867** 行；`14314→1785`、`58→59→60` 等关键转引与语义标签准确物化；`42744→42745` 在离线质检中被扫描记录。

### Phase 1.3：进程内不可变内存快照与热切换服务
- **任务**：实现 `IcdKnowledgeSnapshot` 与 `SnapshotBuilderService`（含 `NodesBySourceId`、`ChildrenByParentId`、`RedirectEdgesBySourceId`、`SemanticTagsBySourceId`、倒排词典、临床版前缀桶、自动机预热、`Interlocked.Exchange` 原子切换）；提供节点父链/子节点查询 API。
- **门禁**：内存加载耗时 < 3 秒，内存占用 < 150 MB；任意 `SourceId` 回溯路径与 Excel `完整索引名称` 语义一致；高并发读+热切换压测无锁冲突与异常。

### Phase 1.4：词典种子化与 P1～P6 结构化诊断解析器
- **任务**：整理并导入覆盖常见症状/疾病/部位/病原体/检查/术后/关系触发词的 `seed-terms.json`；实现 P1~P6 解析管道（含偏移映射、括号作用域绑定、复合缩写正则、否定作用域、隐含检查补全）。
- **门禁**：TC-STD-001 ~ 014 解析单测 100% 通过，6 种 `ClinicalAssertionStatus` 区分无误。

### Phase 1.5：Stage 1 真实索引树多路径检索与转引扩展
- **任务**：实现 `ILeadTermGenerator`、`IIndexTreeMatcher`（乱序修饰词消费、空编码穿透、空叶禁继承、关系门控）、`ResolveRedirects`（见/另见/另见情况/现译名防环）。
- **门禁**：TC-STD-002 至 014 全部真实 `SourceId` 路径精确召回，单编码多路径归并保留所有证据。

### Phase 1.6：语义错挂校验与 JSON DSL 分类规则引擎
- **任务**：实现 `IPathSemanticValidator`（跨属冲突拦截 `42744→42745`、核心病变缺失拦截 `A41.4`、疾病类型冲突拦截 `A04.8`、恰当用药冲突拦截 `T88.7`）；实现 JSON DSL 规则解析器与 `.9` 具体性复核状态机；导入第 8.2 节示范规则集。
- **门禁**：规则测试集 100% 通过；未配置规则的组合码严格输出 `RulePending`。

### Phase 1.7：Stage 2 临床版 2.0 受控下钻、交叉印证与分桶排序
- **任务**：实现 `IClinicalCodeDrillDownService`（亚目锁范围 + 冲突属性过滤 + 消费未映射修饰词）、同 3 位类目只读交叉印证（`ClinicalCrossCheckAlert`）、5 级硬分桶排序与审计落库。
- **门禁**：TC-STD-001 ~ 014 端到端全量输出精确符合第 11.1 节预期，`012A` 绝对不误中 `H59.800x022`，`010` 保持 `ConditionalCandidate`，`014` 收束至 `T50.9`/`T50.900` 且拦截 `T88.701`。

### Phase 1.8：人工复核接口、全量集成回归与并发压测交付
- **任务**：实现 `POST /api/v1/icd/review` 人工复核留痕；运行全量自动化回归套件与 100 并发基准压测；输出最终验证报告与部署手册。
- **门禁**：所有 15 组标准案例回归 100% 通过，P95 ≤ 100ms，静态检查零错误，正式具备上线交付条件。
