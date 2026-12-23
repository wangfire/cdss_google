CM3 手术事实抽取与索引推理 双引擎建设方案

V1.0｜本地 Agent 设计开发交付版

项目：CDSS / CM3 手术智能编码引擎

技术基线：.NET 10 · C# · 现有 ICD Engine 工程 · 本地/院内私有模型

编制日期：2026-12-22（决策确认版）

# 文档控制与使用说明

| 项目 \| 说明 \|

| --- \| --- \|

| 文档状态 \| 已确认建设基线，可交由本地 Agent
  开展代码库勘察、详细设计和分阶段开发。 \|

| 上位依据 \|
  《CM3手术索引整体架构演进与补充实施方案_V2》（2026-12-22）；既有 CM3
  手术记录提取与全链路索引匹配方案及技术设计草案。 \|

| 本版性质 \| 在 V2
  基础上细化双引擎边界、事实对象、数据契约、算法约束、测试门槛与 Agent
  执行纪律；不推翻 V2 原有 7 阶段业务目标和 M1-M5 重构路线。 \|

| 确认决策 \| ① 独立动作先分别建事实对象；②
  事实先独立抽取，索引库只辅助召回/闭集对齐；③ 首版只输出 CM3
  原始索引编码。 \|

| 适用对象 \| 本地开发 Agent、架构设计人员、.NET 开发人员、测试人员及
  CM3 编码复核人员。 \|

| 重要声明 \|
  本文件是建设与实施规格，不代表临床验证已完成；所有准确率、性能与上线结论必须由真实标注集和独立验收集产生。
  \|

Agent
使用要求：先读取现有仓库、项目说明、测试和知识库文件，形成现状盘点；不得在未完成盘点前重建项目、改写既有模块或直接删除旧代码。

# 目录

-   1.  建设目标与总体原则
-   2.  已确认的架构决策与不可变边界
-   3.  总体双引擎架构与端到端流程
-   4.  手术事实抽取引擎详细设计
-   5.  双引擎数据契约与 JSON 示例
-   6.  CM3 索引推理引擎详细设计
-   7.  结果分级、置信度与人工复核
-   8.  工程结构、接口与配置
-   9.  知识库数据、版本与持久化
-   10. 安全、隐私与降级策略
-   11. 测试体系与验收标准
-   12. M1-M5 实施计划与交付物
-   13. 本地 Agent 执行指令与禁止事项
-   14. 风险、未决项与最终核实结论
-   附录 A：核心枚举与错误码建议

# 1. 建设目标与总体原则

建设目标：输入同次住院的一份或多份完整手术记录，系统识别记录场次，抽取患者实际接受的独立手术/操作事实，保留每个事实的原文证据与准确坐标，再通过
CM3 手术索引树、转引规则和特殊编码表达式进行完整路径推理，输出 CM3
原始索引编码及可解释的分级结果。

## 1.1 业务范围

-   支持一份记录、多份记录、同日多台、同场多项操作、正文中出现而标题未列出的操作。

-   区分已实施、术中改行、部分完成、中止、取消、拟行、既往史及术前计划。

-   区分独立操作、辅助步骤、入路/准备动作、同一操作的不同描述，以及同台重复实施。

-   识别动作、解剖对象、解剖层次、侧别、入路、范围、器械/材料、吻合/重建/置换等关键属性。

-   沿 CM3 真实索引节点及父链、转引图、OmitCode
    例外和编码表达式完成检索与定级。

-   提供可追溯的原文定位、索引完整路径、候选差异、AI
    降级信息和人工复核导出。

## 1.2 总体原则

-   事实与编码分离：先回答"实际做了什么"，再回答"CM3 如何分类"。

-   证据优先：所有抽取事实必须能回到原文；无法核验的属性不得参与确定性路径过滤。

-   LLM
    负责语言理解，不负责最终编码；确定性引擎负责索引路径与编码定级，不得改写临床事实。

-   索引树优先于字符串猜测：路径必须由真实节点关系和有效转引构成。

-   多路径保留：相同编码可折叠结果，但必须保留所有支持路径；互斥编码不得随意合并。

-   安全失败：搜索截断、数据冲突、转引歧义、证据冲突均不得伪装成明确命中。

-   数据驱动泛化：禁止针对单个病例增加硬编码正则、专用 Resolver
    或闭集提示补丁。

# 2. 已确认的架构决策与不可变边界

| 决策项 \| 正式决定 \| 实施约束 \|

| --- \| --- \| --- \|

| 事实拆分粒度 \| A：原则上每个独立动作建立一个事实对象。 \|
  先拆分事实；再由索引规则判断独立编码、组合编码、附加编码或省略。不得在抽取阶段把复杂手术强行压成一个术名。
  \|

| 索引库参与抽取 \| A 为主、B
  为辅：先独立抽取临床事实；索引库辅助召回和闭集对齐。 \|
  索引库不得成为唯一术名词典；索引节点不得反向创造原文中不存在的动作、部位、侧别、入路或范围。
  \|

| 首版编码范围 \| A：只输出 CM3 原始索引编码。 \|
  不得宣称通过手术分类表校验，不得生成或猜测国临 3.0
  六位扩展码；保留未来接口插槽。 \|

## 2.1 双引擎职责边界

| 模块 \| 允许负责 \| 禁止负责 \|

| --- \| --- \| --- \|

| 事实抽取引擎（规则 + LLM + 证据校验） \|
  场次识别、栏目理解、动作拆分、属性抽取、状态识别、事实关联、原文证据定位。
  \| 不得决定 CM3 编码；不得为凑索引路径而补造临床事实。 \|

| CM3 索引推理引擎（确定性） \| 索引召回、父链验证、转引解析、OmitCode
  例外、特殊码形保护、候选融合和四级定级。 \|
  不得改变患者实际实施的动作；不得将 LLM 推测当作事实；不得猜码。 \|

| LLM \|
  理解自由文本、建立事实候选、闭集候选词项语义对齐、解释候选差异。 \|
  不得生成节点 ID/索引路径/CM3 编码；不得删除候选或擅自改变结果级别。 \|

| 人工复核 \| 确认事实、修正状态、确认候选或补充金标。 \|
  不得覆盖原始证据与系统决策轨迹；所有修改必须留审计记录。 \|

## 2.2 兼容与退场规则

-   保留原 V2 所述既有 7 阶段业务终局目标，执行顺序按 M1-M5 重构。

-   3B-3N 既有单案例逻辑只作为过渡对照基线；不得继续新增同类个案补丁。

-   旧组件必须等 V2 通用混合引擎在合成集与 12
    份真实开发集上达到既定比较门槛后，才按退场清单逐步废弃。

-   CM3 代码与 ICD-10 诊断匹配保持物理/逻辑隔离；不得修改
    CommonIcdStrategy、IndexTreeMatcher 等诊断路径行为来迁就 CM3。

# 3. 总体双引擎架构与端到端流程

| 原始手术记录（原文只读、保留换行）`<br>`{=html}
  ↓`<br>`{=html}文书/场次切分（确定性优先，边界存疑可受控 LLM
  复核）`<br>`{=html}
  ↓`<br>`{=html}栏目与段落识别（术前诊断/手术名称/手术经过/术中所见/术后诊断等）`<br>`{=html}
  ↓`<br>`{=html}事实抽取引擎`<br>`{=html} ├─
  识别动作候选与操作对象`<br>`{=html} ├─ 每个独立动作建立
  Cm3OperationFact`<br>`{=html} ├─
  抽取状态、部位、层次、侧别、入路、范围等属性`<br>`{=html} ├─
  每项属性附 Exact Quote`<br>`{=html} └─ UTF-16
  原文反查、冲突检查、证据可信度标注`<br>`{=html}
  ↓`<br>`{=html}事实集（不含编码结论）`<br>`{=html} ↓`<br>`{=html}CM3
  索引推理引擎`<br>`{=html} ├─ 多源主导词召回`<br>`{=html} ├─ 需要时请求
  LLM 在真实闭集词项中对齐`<br>`{=html} ├─
  沿真实树结构验证完整父链`<br>`{=html} ├─ 全量转引图遍历 / OmitCode
  下级例外`<br>`{=html} ├─ 特殊编码表达式与质量问题保护`<br>`{=html} └─
  SearchCompleted + 四级定级`<br>`{=html} ↓`<br>`{=html}结果解释 /
  人工复核 / labels.json 导出 / 离线评测 \|

| --- \|

## 3.1 端到端处理原则

-   同一次请求在入口处绑定一个不可变 CM3
    知识快照版本，整次匹配不跨版本。

-   场次切分先于事实抽取；场次不确定时标记
    BoundaryUncertain，禁止跨场借用上下文。

-   事实对象先建立，不以索引命中与否决定是否保留事实。

-   每个事实可以关联多个索引候选；多个事实可以最终映射到相同编码，但不得按编码全局去重。

-   索引搜索未完成时必须显式标记 SearchCompleted=false，并禁止输出
    ExactMatch 或 Unmatched。

# 4. 手术事实抽取引擎详细设计

## 4.1 原文与场次预处理

-   原文 recordText
    必须不可变保存于当前处理上下文；任何规范化文本只能作为辅助视图，不得覆盖原文。

-   所有证据坐标统一采用 .NET string 的 UTF-16 code unit
    坐标（Start、Length），区间为左闭右开 \[Start, Start+Length)。

-   换行、缩进、全角/半角符号和连续空白必须保留映射；如允许空白归一化匹配，必须建立归一化位置到原文
    UTF-16 位置的映射。

-   优先使用文书标题、手术日期/时间、重复栏目序列切分场次；模糊边界由受控模型提出建议，确定性逻辑校验。

-   无法可靠确定边界时标记
    BoundaryUncertain，不得跨场共享侧别、入路、切除范围或术中状态。

## 4.2 栏目识别与证据作用域

| 栏目/信息类型 \| 抽取用途 \| 默认约束 \|

| --- \| --- \| --- \|

| 手术名称/手术项目 \| 术式候选、标题证据。 \|
  不能单独证明所有列出操作均已实施。 \|

| 手术经过/操作步骤 \| 确认具体动作、对象、范围、层次、入路及完成情况。
  \| 正文是确认已实施操作和正文独有操作的关键证据。 \|

| 术中所见 \| 解剖对象、病变位置、组织层次等上下文。 \|
  不得将所见直接等同于实施动作。 \|

| 术前诊断/拟行手术 \| 理解计划背景。 \| 不能直接作为已实施事实。 \|

| 术后诊断/手术后记录 \| 辅助核对结果。 \|
  不得单独反推具体手术动作，除非有实施证据。 \|

| 麻醉/护理/耗材记录 \| 可作为辅助佐证。 \|
  不得无规则地把器械出现等同于手术动作。 \|

## 4.3 独立动作拆分规则（已确认）

-   原则上一个可独立描述的手术动作建立一个事实对象，例如切开、切除、修补、吻合、置换、移植、固定、重建、活检、引流等。

-   同一解剖对象上的连续步骤若只是完成一个主操作的必要组成部分，应建立关系并标注辅助/组成，不应自动视为多个独立编码事实。

-   一个术式名称可能包含多个独立动作；一个动作也可能在正文多个段落中重复描述。拆分与归并分两步处理。

-   不得仅因两个事实最终编码相同就合并；不得仅因文字不同就判定为两个独立操作。

-   操作独立性不确定时保留两个候选事实并标记
    IndependenceUncertain，交由索引规则或人工复核，不提前强行合并。

-   明确在同一场次重复实施的同类操作应保留重复次数/位置关系；跨场次绝不按编码全局去重。

## 4.4 每个事实必须抽取的维度

| 维度 \| 字段建议 \| 说明 \|

| --- \| --- \| --- \|

| 动作 \| Action / ActionNormalized \|
  临床动作原文与规范化动作；规范化不得覆盖原文。 \|

| 对象 \| Target / TargetNormalized \|
  器官、组织、血管、骨骼、神经、病灶或装置。 \|

| 部位 \| AnatomicalSite / Subsite \| 具体解剖位置、亚部位。 \|

| 侧别 \| Laterality \| 左/右/双侧/中线/未说明。 \|

| 层次 \| AnatomicalLayer \|
  皮肤、皮下、筋膜、肌肉、血管内膜/中膜/外膜等。 \|

| 入路 \| Approach \| 开放、内镜、经皮、腔镜、血管内等，必须有证据。 \|

| 范围 \| Extent \| 全切、部分切、局部、节段、广泛、多个部位等。 \|

| 器械/材料 \| DeviceOrMaterial \|
  植入物、移植物、假体、支架、固定材料等。 \|

| 状态 \| ExecutionStatus \|
  已实施、部分完成、中止、改行、取消、拟行、既往。 \|

| 独立性 \| Independence \|
  独立操作、辅助步骤、组成步骤、重复操作、不确定。 \|

| 时间范围 \| TemporalScope \| 本次手术、既往手术、术前计划、术后处理。
  \|

| 关系 \| Relations \|
  同一主操作组成、先后、替代/改行、同一对象、重复实施。 \|

## 4.5 执行状态与改行/中止

-   已实施：有明确动作执行证据。

-   部分完成：操作已开始并完成可确认部分；保留已完成动作，未完成部分不得作为完成操作。

-   术中改行：保留实际完成的原操作部分及改行后实际实施的新操作；原计划未执行部分标记为
    Superseded/NotPerformed。

-   中止：中止前已完成的独立操作仍保留；仅计划但未实施的步骤排除出已实施清单。

-   取消/拟行/既往：保留轨迹以解释上下文，但不得计入本次已实施操作。

-   状态证据冲突时标记
    ExecutionStatusUncertain，进入人工复核，不以标题或术前计划覆盖正文明确记录。

## 4.6 原文证据反查硬校验

-   LLM 对每个操作主干及关键限定属性均须返回 Exact
    Quote；必要时附前后文锚点。

-   校验器在原始 recordText 中定位 quote，产出
    Start/Length；不能唯一定位时标记 SpanAmbiguous，保留候选跨度。

-   操作主干 quote 反查失败：拒绝该事实候选，计入
    RejectedUnverifiedQuote。

-   限定属性 quote 反查失败：保留事实主干，但该属性置空并标记
    EvidenceUnverified，不得用于节点过滤。

-   同一 quote 多次出现时必须结合上下文锚点；无法消歧不得任选第一个。

-   证据必须标注来源栏目、原文片段、坐标、抽取方式、校验状态和所属场次。

## 4.7 标题与正文冲突处理

-   标题提供术式候选，不是不可推翻的最终事实。

-   正文明确记载未做、改行或仅完成部分时，以正文实际执行证据确定事实状态。

-   正文中存在标题未列出的独立操作，应抽取并保留。

-   标题与正文冲突必须输出 Conflict
    标记、双方证据和冲突类型，不得静默覆盖。

-   同一事实标题/正文重复描述时可归并到同一 FactId，但必须保留多条
    Evidence。

# 5. 双引擎数据契约与 JSON 示例

## 5.1 Cm3OperationFact 核心结构

| {`<br>`{=html} "factId": "op-0001",`<br>`{=html} "sessionId":
  "session-01",`<br>`{=html} "action": {"raw": "切除", "normalized":
  "Excision"},`<br>`{=html} "target": {"raw": "甲状腺结节",
  "normalized": "Thyroid lesion"},`<br>`{=html} "anatomicalSite":
  "甲状腺",`<br>`{=html} "subsite": null,`<br>`{=html} "laterality":
  "NotApplicable",`<br>`{=html} "anatomicalLayer": null,`<br>`{=html}
  "approach": null,`<br>`{=html} "extent": "Partial",`<br>`{=html}
  "deviceOrMaterial": \[\],`<br>`{=html} "executionStatus":
  "Performed",`<br>`{=html} "independence": "Independent",`<br>`{=html}
  "temporalScope": "CurrentProcedure",`<br>`{=html} "evidenceIds":
  \["ev-0001", "ev-0002"\],`<br>`{=html} "relations": \[\],`<br>`{=html}
  "extractionConfidence": 0.91,`<br>`{=html} "reviewFlags":
  \[\]`<br>`{=html}} \|

| --- \|

## 5.2 Cm3OperationEvidence 核心结构

| {`<br>`{=html} "evidenceId": "ev-0001",`<br>`{=html} "factId":
  "op-0001",`<br>`{=html} "sessionId": "session-01",`<br>`{=html}
  "field": "action",`<br>`{=html} "quote":
  "切除甲状腺右叶部分组织",`<br>`{=html} "start": 128,`<br>`{=html}
  "length": 14,`<br>`{=html} "coordinateUnit":
  "Utf16CodeUnit",`<br>`{=html} "sourceSection":
  "手术经过",`<br>`{=html} "verificationStatus":
  "Verified",`<br>`{=html} "evidenceRole":
  "DirectExecution",`<br>`{=html} "anchorBefore":
  "游离腺体后",`<br>`{=html} "anchorAfter": "送冰冻病理"`<br>`{=html}}
  \|

| --- \|

## 5.3 Cm3OperationRelation

| {`<br>`{=html} "relationId": "rel-0001",`<br>`{=html} "fromFactId":
  "op-0001",`<br>`{=html} "toFactId": "op-0002",`<br>`{=html}
  "relationType": "PartOfSameProcedure",`<br>`{=html} "evidenceIds":
  \["ev-0005"\],`<br>`{=html} "confidence": 0.86`<br>`{=html}} \|

| --- \|

## 5.4 索引推理输入/输出隔离

索引引擎输入只能包含已验证的事实属性、证据引用、知识快照版本和可选闭集对齐结果。索引引擎输出的候选编码不得回写事实字段。建议使用独立
DTO：Cm3FactExtractionResult、Cm3IndexMatchRequest、Cm3MatchResult。

| {`<br>`{=html} "factId": "op-0001",`<br>`{=html} "knowledgeVersionId":
  "CM3_INDEX:version-id",`<br>`{=html} "searchCompleted":
  true,`<br>`{=html} "status": "MultiCandidate",`<br>`{=html}
  "candidates": \[`<br>`{=html} {`<br>`{=html} "codeExpression":
  "原始索引码表达式",`<br>`{=html} "fullIndexPath": \["主导词",
  "修饰词", "具体操作"\],`<br>`{=html} "sourceNodeIds": \[101, 108,
  116\],`<br>`{=html} "supportingEvidenceIds":
  \["ev-0001"\],`<br>`{=html} "matchSources": \["DirectEvidence",
  "ApprovedAlias"\],`<br>`{=html} "reviewReasons": \[\]`<br>`{=html}
  }`<br>`{=html} \],`<br>`{=html} "aiDegraded": false,`<br>`{=html}
  "degradeReason": null`<br>`{=html}} \|

| --- \|

# 6. CM3 索引推理引擎详细设计

## 6.1 五大通用模块

| 模块 \| 职责 \| 关键约束 \|

| --- \| --- \| --- \|

| 多源主导词召回 \| 完整术名/词项精确倒排、中英文 B/C
  列、版本化词证注册表、LLM 闭集对齐。 \|
  闭集对齐必须来自当前快照真实节点；通用修饰词不能脱离术式/部位独立触发。
  \|

| 全量转引图 \| 统一解析 See、SeeAlso、OmitCode、CodeAlso、Subcategory。
  \| 只有 ParseStatus=Resolved、TargetCount=1、同 DatasetVersionId
  才建立唯一 See 边；歧义不选首项。 \|

| 父链约束验证 \| 从根到叶按真实父子关系验证动作与属性。 \|
  带码父节点和有证子节点都参与评估；不得虚构中间节点命中。 \|

| 省略编码例外 \| 判断 OmitCode
  节点下是否存在更具体且证据充分的带码分支。 \| 先检查下级例外，不能遇到
  OmitCode 就直接剪枝。 \|

| 特殊码形与定级 \|
  保护范围码、组合表达式、原文/编码冲突、同路径异码；完成四级结果定级。
  \| 原始表达式整体保留；未经人工核准的异常码形不得 ExactMatch。 \|

## 6.2 全量转引图规则

-   以冻结索引快照中的全部指引记录构建有向图；V2 基线记录 1,828
    条指引，导入后必须逐条对账。

-   See：唯一确认目标时沿目标继续检索；SeeAlso：保留当前路径并追加目标检索；CodeAlso：作为附加编码提示保留。

-   多目标、未解析、跨版本目标均保留原文和质量状态，不能默认选择第一个目标。

-   路径级防环使用当前路径已访问的 (NodeId, EdgeSeq) 集合；不能用全局
    visited 误删共享合法分支。

-   图边需保留来源行号、原始指引文本、解析状态、目标文本、目标节点和规则版本。

## 6.3 父链和证据分层

-   候选路径必须由真实节点父子边或合法唯一转引边组成。

-   区分
    DirectEvidence（原文直接证据）、ApprovedAlias（经审核词证/别名）、StructuralContext（结构性中间节点/默认条件）。

-   只有前两类可作为事实匹配支持；结构性中间节点用于路径连通，不得伪装成原文命中。

-   路径每一层都需说明支持证据、来源类型、约束是否满足及缺失属性。

-   多主导词、多路径并行检索；同一编码的多条合法路径可以折叠为一个编码结果，但路径全部保留。

## 6.4 OmitCode 下级例外

-   遇到 OmitCode 节点时，不得立即终止或将该事实判为未匹配。

-   先检查其下级是否存在更具体且证据充分的带码节点；存在时继续候选评估。

-   仅当无适用下级，且该节点确属单纯入路/准备/辅助步骤时，标记
    OmittedByIndexRule。

-   OmittedByIndexRule 保留在证据链中，但不计作 Unmatched。

## 6.5 特殊编码表达式与数据质量

-   编码字段按原始文本表达式保存，不按 ICD-10
    字母类目、三位类目或其他固定长度截断。

-   范围码、组合码、原文/编码列冲突、同路径异码必须保留完整表达式、源行号、字段位置和质量状态。

-   组合表达式作为原子表达式整体输出，不得拆成互斥候选。

-   范围码、冲突码、InvalidCodeSyntax 或未核准表达式不得判定
    ExactMatch。

-   导入时必须将结构错误与非阻断质量发现分开；阻断错误
    fail-closed，非阻断项进入待核清单。

## 6.6 四级定级与 SearchCompleted

| 级别 \| 判定条件 \| 输出要求 \|

| --- \| --- \| --- \|

| ExactMatch \|
  SearchCompleted=true；唯一完整编码结果；所有必要证据/路径/码形校验通过。
  \| 唯一编码表达式、完整父链、全部支持路径、证据位置。 \|

| MultiCandidate \|
  SearchCompleted=true；存在两个或以上互斥的完整编码结果。 \|
  完整候选集合、各自路径、差异属性和待确认问题。 \|

| PartialMatch \|
  SearchCompleted=true；无完整编码结果，但存在可信主导词/祖先/部分路径。
  \| 已命中路径、缺失条件、建议核实属性；不得伪造编码。 \|

| Unmatched \| SearchCompleted=true；无可靠入口、无可信路径。 \|
  明确说明检索已完整结束且未找到可靠路径。 \|

硬性保护：一旦访问节点数、分支数或转引深度达到上限且仍有分支未检索，必须
SearchCompleted=false。此时不得输出 ExactMatch，也不得把零候选称为
Unmatched；应返回 SearchIncomplete/ReviewRequired 类状态并说明截断原因。

# 7. 结果分级、置信度与人工复核

## 7.1 置信度分离

-   ExtractionConfidence：事实抽取置信度，衡量动作/属性与原文证据的可靠性。

-   EvidenceGroundingRate：抽取字段中成功反查原文的比例；关键动作主干必须通过。

-   IndexMatchConfidence：索引路径匹配置信度，衡量真实节点、父链和证据覆盖。

-   FinalStatus：由确定性规则产生，不得直接由 LLM 自报置信度决定。

-   低抽取置信度不能由高索引字符串相似度抵消；高抽取置信度也不能绕过索引路径校验。

## 7.2 人工复核触发条件

-   事实主干证据无法唯一定位、状态冲突、独立性不确定。

-   索引闭集对齐存在多个合理主导词；See 转引歧义或未解析。

-   多个互斥完整编码、部分路径、OmitCode 例外争议。

-   特殊码形、原文/编码冲突、同路径异码、SearchCompleted=false。

-   AI 已降级或关键属性反查拒绝率超过配置阈值。

## 7.3 人工复核闭环

复核页面允许编码人员确认操作、修正实施状态、选择候选编码、标注独立性/范围/层次等，并填写理由。每次修改保留原始系统输出、修改前后值、操作者、时间、依据和数据版本。复核结果可导出脱敏
labels.json 与 Excel；只有经过审核的词证才能进入版本化词证注册表。

# 8. 工程结构、接口与配置

## 8.1 建议工程落点

| src/`<br>`{=html} ICD.Engine.Domain/`<br>`{=html} Cm3/Models/ \#
  领域实体、枚举、值对象`<br>`{=html}
  ICD.Engine.Application/`<br>`{=html} Cm3/`<br>`{=html} Extraction/ \#
  抽取用例编排`<br>`{=html} Matching/ \# 匹配用例编排`<br>`{=html}
  Contracts/ \# DTO / 接口`<br>`{=html} ICD.Engine.Parsing/`<br>`{=html}
  Cm3/`<br>`{=html} SessionSegmentation/`<br>`{=html}
  SectionRecognition/`<br>`{=html} FactAssembly/`<br>`{=html}
  EvidenceGrounding/`<br>`{=html} ICD.Engine.Matching/`<br>`{=html}
  Cm3/`<br>`{=html} Recall/`<br>`{=html} TreeTraversal/`<br>`{=html}
  ReferralGraph/`<br>`{=html} OmitCode/`<br>`{=html}
  CodeExpression/`<br>`{=html} ResultGrading/`<br>`{=html}
  ICD.Engine.AI/`<br>`{=html} Cm3/`<br>`{=html}
  IPrivateModelClient.cs`<br>`{=html}
  OpenAiCompatibleModelClient.cs`<br>`{=html} Prompts/`<br>`{=html}
  Schemas/`<br>`{=html} ICD.Engine.Infrastructure/`<br>`{=html}
  Cm3/`<br>`{=html} Workbook/`<br>`{=html} Persistence/`<br>`{=html}
  Snapshot/`<br>`{=html} Terminology/`<br>`{=html}
  ICD.Engine.ImportCli/`<br>`{=html} Cm3/`<br>`{=html}
  Inspect/`<br>`{=html} Import/`<br>`{=html} Benchmark/`<br>`{=html}
  ICD.Engine.Api/`<br>`{=html} Controllers/Cm3/`<br>`{=html}
  Streaming/Cm3/`<br>`{=html}tests/`<br>`{=html}
  ICD.Engine.\*.Tests/`<br>`{=html}
  ICD.Engine.IntegrationTests/`<br>`{=html}
  datasets/cm3/synthetic/`<br>`{=html} datasets/cm3/dev/ \#
  脱敏数据；不得提交真实病历`<br>`{=html} datasets/cm3/test/ \#
  独立保留集；权限隔离 \|

| --- \|

上述目录是建议落点，Agent
必须先检查现有项目结构与命名空间；若仓库已存在等价模块，应复用并以最小改动扩展，不得机械创建重复层。

## 8.2 关键接口建议

| public interface ICm3OperationFactExtractor`<br>`{=html}{`<br>`{=html}
  Task`<Cm3FactExtractionResult>`{=html} ExtractAsync(`<br>`{=html}
  Cm3ExtractionRequest request, CancellationToken
  ct);`<br>`{=html}}`<br>`{=html}`<br>`{=html}public interface
  ICm3EvidenceGrounder`<br>`{=html}{`<br>`{=html} Cm3GroundingResult
  Verify(`<br>`{=html} string originalText,
  IReadOnlyList`<Cm3OperationDraft>`{=html}
  drafts);`<br>`{=html}}`<br>`{=html}`<br>`{=html}public interface
  ICm3IndexMatcher`<br>`{=html}{`<br>`{=html}
  Task`<Cm3MatchResult>`{=html} MatchAsync(`<br>`{=html}
  Cm3IndexMatchRequest request, CancellationToken
  ct);`<br>`{=html}}`<br>`{=html}`<br>`{=html}public interface
  ICm3KnowledgeSnapshotProvider`<br>`{=html}{`<br>`{=html}
  Cm3KnowledgeSnapshot
  GetActiveSnapshot();`<br>`{=html}}`<br>`{=html}`<br>`{=html}public
  interface ICm3TabularRuleValidator { /\* V1 空实现插槽 */
  }`<br>`{=html}public interface ICm3ClinicalCodeDrillDownService { /*
  V1 空实现插槽 \*/ } \|

| --- \|

## 8.3 API

| 接口 \| 用途 \| 关键要求 \|

| --- \| --- \| --- \|

| POST /api/v1/cm3/match \| 同步完整 JSON。 \| recordText
  支持长文本；返回场次、事实、候选、路径、证据坐标、分级、AiDegraded。
  \|

| POST /api/v1/cm3/match/stream \| SSE 流式处理。 \|
  事件：document_segmented、session_extracted、session_matched、completed；异常事件须结构化。
  \|

## 8.4 配置建议

| Cm3:`<br>`{=html} Enabled: true`<br>`{=html} MaxSearchNodes:
  `<经测试确定>`{=html}`<br>`{=html} MaxReferralDepth:
  `<经测试确定>`{=html}`<br>`{=html} MaxCandidates:
  `<经测试确定>`{=html}`<br>`{=html} Evidence:`<br>`{=html}
  CoordinateUnit: Utf16CodeUnit`<br>`{=html} RequireExactQuote:
  true`<br>`{=html} Ai:`<br>`{=html} Enabled: false`<br>`{=html}
  Endpoint:
  "http://127.0.0.1:`<local-model-port>`{=html}/v1"`<br>`{=html} Model:
  "`<local-model-name>`{=html}"`<br>`{=html} TimeoutSeconds:
  `<configured>`{=html}`<br>`{=html} MaxConcurrency:
  `<configured>`{=html}`<br>`{=html} MaxRetries:
  `<configured>`{=html}`<br>`{=html} AllowExternalEndpoint: false \|

| --- \|

性能上限不得拍脑袋固定；应由数据规模、压测和 SearchCompleted
截断保护共同确定。任何上限触发都必须可观测、可解释。

# 9. 知识库数据、版本与持久化

## 9.1 CM3 知识库数据基线

V2 方案记录的 2026-12-22 离线核验基线：源文件
knowledge/CM3手术索引表.xlsx，「索引中英对照」工作表；SHA-256 为
2c3e4b68f5fa4674bba0b11f2bc6437b17d32a444e137165393e5d372b1a85d3；19,671
节点、2,855 根、层级 0--7、50,911 条祖先闭包；质量发现 1,985 项，其中含
1,828 条指引、62 条组合码、3 条范围码、4 条原文/码列冲突、6
条同路径异码。该数字是 V2 文档记载的既有核验基线，Agent
必须对当前仓库文件重新计算 SHA 与全量统计，不能直接假定当前文件仍相同。

## 9.2 物理独立表

| 表名 \| 主键/职责 \|

| --- \| --- \|

| Cm3IndexNode \| (DatasetVersionId, SourceId)；保存 A/G/F/B/C/D/E/H/I
  原始字段、ExcelRow、规范名、质量状态。 \|

| Cm3IndexClosure \| (DatasetVersionId, DescendantSourceId,
  AncestorSourceId)；完整祖先闭包，Depth 自身为 0。 \|

| Cm3IndexCodeExpression \| (DatasetVersionId, SourceId,
  ExpressionSeq)；原始编码表达式、类型、来源位置、人工核准状态。 \|

| Cm3IndexDirective \| (DatasetVersionId, SourceId,
  EdgeSeq)；See/SeeAlso/OmitCode/CodeAlso/Subcategory
  原文、解析状态和目标。 \|

| Cm3IndexQualityIssue \| (DatasetVersionId, SourceId,
  IssueSeq)；结构错误/非阻断复核项、证据与状态。 \|

## 9.3 版本与激活

-   版本头复用 IcdDatasetVersion，DatasetType 固定 CM3_INDEX；版本状态
    Importing/Validated/Archived。

-   同 DatasetType + VersionCode + SHA-256
    且完整校验通过时幂等；同版本号不同 SHA 必须拒绝覆盖。

-   导入过程事务化；结构错误
    fail-closed；激活前完整核验节点、父链、指引、编码表达式和质量摘要。

-   新增 ICm3KnowledgeSnapshotProvider，与诊断
    IKnowledgeSnapshotProvider 物理分离。

-   快照预加载校验成功后原子切换；失败保留旧快照；支持回退到任意历史
    Validated 版本。

-   每个匹配请求固定一个知识快照引用，结果必须回显版本 ID 与 SHA。

## 9.4 诊断隔离必须修复

V2 已指出 DatasetQueryService.ResolveCommonVersionIdAsync 在显式传入
datasetVersionId 时存在 DatasetType
未校验风险。开发前必须定位当前实现并修复：诊断查询入口只能接受预期诊断
DatasetType；传入 CM3_INDEX 版本 ID 必须明确拒绝，并有集成测试证明不泄露
CM3 节点。CM3 参数不得误触发默认 ImportCli 诊断导入入口。

# 10. 安全、隐私与降级策略

-   生产默认仅允许本地或院内私有模型网关（如
    vLLM/Ollama/院内网关）；AllowExternalEndpoint 默认 false。

-   真实患者病历不得发送到外部公网 API；日志不得记录病历原文、Prompt
    原文、LLM 原始输出或患者标识。

-   日志仅记录 traceId、版本、模型标识、耗时、Token
    统计、证据反查统计、错误类别和降级原因。

-   LLM 超时、不可达、熔断、Schema
    失败、低证据反查率时，自动降级为确定性基础解析 + 通用 CM3 索引引擎。

-   降级结果必须 AiDegraded=true 并携带
    DegradeReason；降级不得伪装成高置信度或 ExactMatch 的额外依据。

-   接口支持
    CancellationToken、超时、并发限制、有限重试和熔断；请求失败不污染知识快照。

# 11. 测试体系与验收标准

## 11.1 测试层次

| 测试层 \| 范围 \| 必须覆盖 \|

| --- \| --- \| --- \|

| 单元测试 \|
  事实拆分、证据反查、状态判定、父链、转引、OmitCode、码形、四级定级。
  \| 边界、空值、重复 quote、Unicode/emoji、换行、截断、防环。 \|

| 契约测试 \| LLM Schema、闭集词项、DTO 序列化。 \|
  未知字段、非法枚举、幻觉节点、越界值、缺失证据。 \|

| 集成测试 \| 真实索引导入、快照切换、API、数据库隔离。 \|
  版本一致性、原子切换、回退、跨类型拒绝。 \|

| 端到端测试 \| 完整手术记录至分级结果。 \|
  多场次、多操作、正文独有操作、改行、中止、同场重复、跨场隔离。 \|

| 离线评测 \| 合成集、12 份开发集、独立保留集。 \|
  提取与编码分别评分，禁止数据泄漏。 \|

| 安全与性能 \| 隐私、并发、P95、降级。 \|
  日志零原文、限流、超时、熔断、快照并发读。 \|

## 11.2 必测场景

-   E001：标题列出多项手术，正文确认全部实施------每个独立动作分别建事实。

-   E002：标题列出手术，正文记载未实施/取消------不得计入已实施清单。

-   E003：正文出现标题未列出的独立操作------必须召回。

-   E004：一个复杂术式包含多个组成步骤------事实拆分后建立
    PartOfSameProcedure 关系。

-   E005：同一操作标题和正文重复描述------归并为同一事实，保留全部证据。

-   E006：同场明确重复实施同一操作------保留重复事实或次数，不按编码去重。

-   E007：跨场相同编码------两场分别保留。

-   E008：术中改行------保留已完成动作，排除未执行计划。

-   E009：中止前已完成部分操作------完成部分仍保留。

-   E010：侧别/入路只出现在另一场------禁止跨场借用。

-   E011：关键属性 quote 反查失败------属性不得参与路径过滤。

-   E012：同一 quote 多次出现------必须消歧或标记 SpanAmbiguous。

-   E013：See 多目标/未解析------不默认选择首目标。

-   E014：OmitCode 下存在具体带码下级------检查并允许下级候选。

-   E015：搜索截断且暂时只有一个候选------SearchCompleted=false，不得
    ExactMatch。

-   E016：搜索截断且零候选------不得 Unmatched。

-   E017：组合表达式------作为原子整体输出。

-   E018：范围码、同路径异码、原文码冲突------不得未经核准 ExactMatch。

-   E019：LLM 超时/不可达/Schema 失败------优雅降级并标记 AiDegraded。

-   E020：诊断 API 传入 CM3_INDEX 版本
    ID------明确拒绝，诊断回归零退化。

## 11.3 评测指标

-   操作抽取 Precision / Recall /
    F1；单列正文独有操作召回率、常规步骤误提率。

-   实施状态准确率；改行保留依据率；中止前已完成操作漏提率。

-   明确匹配正确率、明确匹配覆盖率、全候选覆盖率、完整路径命中率。

-   整份记录操作与编码完全一致率；人工复核率。

-   AI 降级率、原文反查拒绝率、检索未完成率、P50/P95 耗时与并发吞吐。

-   报告必须分别列示合成集、开发集、独立保留集；不得将模拟通过写成临床验收通过。

# 12. M1-M5 实施计划与交付物

| 里程碑 \| 主要工作 \| 交付物与退出门槛 \|

| --- \| --- \| --- \|

| M1 核心大脑离线跑通 \| M1a：12 份真实样本补齐最小人工金标并跑通 dev
  基线。M1b：纯通用 CM3
  确定性引擎。M1c：私有模型适配、证据反查、闭集对齐、差异解读、降级与
  CLI。 \| 可复跑基准报告；事实抽取与索引匹配分开评分；合成集和 12
  份开发集相较术名基线及旧 3M/3N 基线有可量化提升；诊断回归通过。 \|

| M2 开发集达标与词证固化 \| 基于差异归因优化
  Prompt、反查容错、词证注册表、转引消歧和降级测试。 \| 冻结 dev
  回归基线；指标口径、分母、阈值明确；AI 故障全套测试通过。 \|

| M3 独立持久化与诊断隔离 \| 5 张 Cm3
  表、幂等导入、版本激活/回退、独立快照、DatasetQueryService
  跨类型漏洞修复。 \| 同 SHA 幂等、异 SHA 拒绝、坏数据
  fail-closed、并发读、失败保旧、一键回退；19,671
  节点或当前源文件重新核验后的全量对账。 \|

| M4 多场次、API 与复核页面 \| 多记录切分、场次隔离、同场去重；同步
  API + SSE；原文高亮、复核和 labels.json/Excel 导出。 \|
  多场同码、跨场隔离、\>1,000 字末尾操作和偏移端到端通过；SSE
  事件完整；隐私审计零原文泄露；诊断页面零回归。 \|

| M5 独立保留集验收与回退 \| 采集至少 50--100
  份脱敏真实记录；按患者/住院分组
  dev/test；冻结模型/Prompt/知识版本；一次性独立验收、性能压测和回退演练。
  \| 三类数据集独立报告；P95/并发/回退报告；未达标项如实列出；不得通过
  test 反复调参。 \|

顺序约束：先 M1 离线核心，再 M2 收敛，再 M3 落库隔离，再 M4
API/页面，最后 M5 独立验收。不得为了尽快上线而跳过金标、证据硬校验或
SearchCompleted 保护。

# 13. 本地 Agent 执行指令与禁止事项

## 13.1 Agent 开始工作前必须完成

1.  扫描并报告仓库根目录、解决方案、所有项目、目标框架、现有 CM3
    代码、测试项目、CLI 命令和当前构建状态。

2.  核验 CM3
    源工作簿当前路径、工作表、SHA-256、节点数、根节点数、层级、父链、转引、组合码/范围码/冲突项；与
    V2 基线差异单独报告。

3.  定位现有
    Cm3Operation*、Cm3Index*、Cm3Benchmark、Cm3IndexWorkbookLoader、Cm3IndexLiterals、DatasetQueryService
    等类的真实状态。

4.  核验 12 份开发样本是否可用、金标是否已补齐、labels.json
    格式和数据权限；不得伪造人工金标。

5.  先输出《代码库现状盘点与实施差异报告》，再提出最小改动设计，等待用户/项目负责人确认后实施会改变架构的操作。

## 13.2 明确禁止

-   禁止继续增加 3C～3N 风格的单病例正则、单病例 Resolver、单病例 Prompt
    例外。

-   禁止 LLM 直接生成 CM3 编码、索引节点 ID 或完整索引链。

-   禁止把 CM3
    索引表作为事实抽取唯一词典，或用索引候选反向补造手术动作。

-   禁止对原始病历文本做不可逆规范化后再计算证据偏移。

-   禁止跨场次借用属性；禁止按最终编码全局去重。

-   禁止把搜索截断结果定为
    ExactMatch/Unmatched；禁止默认选用转引多目标的首项。

-   禁止拆分组合编码表达式、截断特殊码、未经核准冲突码。

-   禁止真实患者病历发送到公网模型；禁止将原文、Prompt、LLM
    原始输出写入日志。

-   禁止在 M1/M2 阶段先做数据库和页面大重构；禁止未经确认删除旧模块。

-   禁止将模型置信度直接等同于编码正确率或临床验收通过。

## 13.3 每个开发任务的标准交付格式

-   目标与对应 M1-M5 阶段；

-   涉及文件与改动原因；

-   数据契约/算法变更；

-   新增或修改的测试用例；

-   构建、单测、离线评测命令及真实执行结果；

-   失败项、未完成项、风险和回滚方式；

-   不得只报告"已完成"，必须提供可复现证据。

# 14. 风险、未决项与最终核实结论

## 14.1 已核实并纳入方案的关键事项

-   V2 的核心架构方向与本次确认的三项决策一致：受控 LLM + 确定性 CM3
    引擎、事实与索引分离、首版 CM3 原码终点。

-   本版没有推翻 V2 的 M1-M5 顺序、五张 CM3
    物理表、独立快照、全量转引图、四级定级、真实金标闭环和隐私红线。

-   将"独立动作先建事实对象"提升为抽取引擎的硬性契约，解决复杂术式被单一术名吞并的问题。

-   将"抽取置信度"和"索引匹配结果级别"分离，防止一个分数覆盖两类不同的不确定性。

-   补充事实级关系模型、证据反查失败处置、跨场隔离、重复操作处理和 Agent
    执行纪律。

## 14.2 开发前必须重新核验、不可视为已完成的事项

-   当前仓库实际代码和构建状态；V2 文档记录的进度截至
    2026-12-22，不代表当前磁盘状态。

-   当前 CM3 工作簿是否仍为 V2 记录的 SHA-256 和 19,671 节点规模。

-   12
    份真实开发记录的可访问性、脱敏状态、人工金标完成度及其与当前仓库的关系。

-   现有类/接口的真实命名和依赖，避免照搬建议目录导致重复实现。

-   搜索上限、候选上限、并发、超时和准确率通过阈值，必须通过测量确定。

## 14.3 最终核实结论

结论：在当前可见的 V2
正式方案及本次已确认的三项决策范围内，双引擎建设方向无架构性冲突，可以形成开发基线。该结论是"设计方案一致性核实通过"，不是"源代码、数据库、工作簿和临床效果已完成最终验收"。本地
Agent 应先执行现状盘点和源数据重新校验，再按 M1-M5 实施。

首版明确交付边界：从手术记录抽取可追溯的独立手术事实，完成 CM3
原始索引路径推理与四级分级结果；不交付分类表校验结论，不交付国临 3.0
扩展码。

# 附录 A：核心枚举与状态建议

| 类别 \| 建议值 \|

| --- \| --- \|

| ExecutionStatus \| Performed / PartiallyPerformed /
  AbortedAfterPartial / Superseded / NotPerformed / Planned / Historical
  / Uncertain \|

| Independence \| Independent / AuxiliaryStep / ComponentStep / Repeated
  / Uncertain \|

| EvidenceVerification \| Verified / SpanAmbiguous / EvidenceUnverified
  / RejectedUnverifiedQuote \|

| EvidenceRole \| DirectExecution / DirectAttribute / ContextOnly /
  PlannedOnly / HistoricalOnly \|

| MatchStatus \| ExactMatch / MultiCandidate / PartialMatch / Unmatched
  / SearchIncomplete / ReviewRequired / OmittedByIndexRule \|

| DirectiveType \| See / SeeAlso / OmitCode / CodeAlso / Subcategory \|

| DirectiveParseStatus \| Resolved / Ambiguous / Unresolved \|

| CodeExpressionType \| SingleCode / Range / Combination / Conflict /
  Empty / InvalidSyntax / PendingReview \|

| DegradeReason \| Timeout / EndpointUnavailable / CircuitOpen /
  InvalidSchema / LowGroundingRate / ConcurrencyRejected \|

文档结束。实施时以本文件确认的决策与 V2
上位方案为准；如发现二者与实际源数据/代码存在冲突，先提交差异报告，不得自行静默改写基线。
