# CM3 第三阶段 G：正式“见”转引及完整父链复核实施计划

> 承接 §78，用户批准优先核验 P09。采用同一对话三位原生 GPT-6.2 Astra / max。仅开发离线待核条件候选；不构造正式编码、真实准确率或生产激活。

## 目标与约束

1. 从同一不可变 CM3 工作簿快照读取真实正式“见”指引，完整验证源节点及目标路径 A/G/F/H、原始 B/C/D/E，每层精确条件、唯一目标；拒绝目标多义、缺失、循环、冲突、跨版本、范围/组合歧义以及无法按原文证实的条件。仅“见”可作为转引来源，“另见”不是同义/必转，保留未消费指引。先建立单次有限、明确可证的转引类型，不启用无限递归或通用模糊查找。不得按同码、ID硬编码或凭解剖猜测拼链。
2. P09 实际源 A4080 是“踝―见 复位,骨折,腿”（中英一致、E空），真实目标 A4011→4041→4115→4117→4118；根 A4011 的“另见”保留未消费，“闭合的”是父层默认文字，明确开放子 A4117 和伴内固定 A4118 才支持开放+内固定待核。不得选闭合内固定兄弟 A4116，不得将踝自动归为胫骨/腓骨，不得分拆独立装置植入。只有同一原始证据中具体对象、动作、开放/内固定限定均满足，才允许条件候选。真实 A/G/F/H、E 及源指引可追溯，非逐字消耗的节点列 missing，保留审查状态；不形成 CompletePathReview 或赋码。
3. 在 `src/ICD.Engine.Infrastructure/Cm3/Cm3OperationPathReviewer.cs` 及独立转引 resolver 中建立保守、可泛化规则；在 `src/ICD.Engine.ImportCli/Cm3/Cm3OperationReview.cs` 仅给新转引候选投影独立可审计证据，旧候选对象字段不变；严格核验原指引节点、路径、真实来源文字与目标的独立对应，禁止输出患者文本、临床ID。归并模型若不需变更不修改，原20假设/23证据保持；若发现独立缺陷须先复现RED且向根报告。
4. 先测试失败再实现：正控正式转引+完整限制，反控另见、不同解剖对象、缺开放、缺内固定、既往/否定/计划、复合歧义、多义/循坏/断链、指引中英冲突、真实兄弟错选、不合格编码以及原非空候选/非转引控制。精确源树是必要证据，不接受仅凭病例标题、基准码或相邻关系。若仍缺关键前提，保留 NoCandidates。
5. 独立冻结成品 Release、全 Unit、Rule、限定安全 Integration（Cm3BenchmarkTests、VolumeOneTabularReviewTests、ZContextWrapperMatchingTests），原47合成和阶段1双模式、2/3A指纹，真实原/结构恢复各双跑，比较旧11条候选完整对象和所有原证据状态。新增条件路径逐条独立源审计、真双组一致、不增加完整路径。私有报告只在 LOCALAPPDATA；仓库仅合成、正式索引、匿名聚合和测试证明。无数据库、API、正式导入或持久化。
6. 按原格式更新 §79、四份接续摘要及本计划，明确剩余独立人工编码、未证提案和下一步。未在该轮批准的 P05/P12 词证不自动激活。

## 分工
- 源证及边界审核：逐查正式父链及形态，保存匿名证据报告。
- matcher/resolver及合成专项：先RED后GREEN，目标为有据的一次转引条件证据。
- CLI及独立端到端：可选证据对象、严格白名单/源校验，旧对象完全不变；真实双跑及旧基准、畸形命令拒绝。
- 根统一冻结构建、安全回归、源码指纹、记录和文档验收。

## 冻结成品验证命令
```powershell
dotnet build ICD.MultiPathEngine.slnx -c Release --artifacts-path $a --source "$a\empty-feed" '-p:NuGetAudit=false'
dotnet vstest "$a\bin\ICD.Engine.UnitTests\release\ICD.Engine.UnitTests.dll"
dotnet vstest "$a\bin\ICD.Engine.RuleTests\release\ICD.Engine.RuleTests.dll"
dotnet vstest "$a\bin\ICD.Engine.IntegrationTests\release\ICD.Engine.IntegrationTests.dll" "/TestCaseFilter:FullyQualifiedName~Cm3BenchmarkTests|FullyQualifiedName~VolumeOneTabularReviewTests|FullyQualifiedName~ZContextWrapperMatchingTests"
```
本地依赖只读缓存及独立 artifacts 输出；不执行默认导入或会写审计的测试。
