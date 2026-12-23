# CM3 第三阶段 H：限定盆腔粘连松解双语父链证据实施计划

> 承接 §79，用户批准优先 P12。三位原生 GPT-6.2 Astra / max 在同一对话内分别负责源证、实现与端到端验收。真实12份仍为开发探索集，独立人工编码缺失。本轮只做可核证的条件候选，不确定最终码或真实准确率。

## 任务和边界

1. 同一正式 CM3 工作簿逐格核 A13995→13999→14020（松解术/Lysis→粘连/adhesions→骨盆/pelvic）；准确保留 B/C/D/E/G/F/H/Excel行，核目标唯一、实际父链、无冲突、源独立双语词面（A601另一真实根，B/D盆腔、C pelvic）及不等价对象。公共来源只查泛化词义，如 LOINC LP7467-6 Pelvis 中文语言变体、NLM MeSH D010388 对内盆及盆骨区分；名词Pelvis不等于任意形容词/全局同义。不得以公共标准代替本地 CM3、按码回填、借邻源的器官或方法。仅同一表独立词面+目标完整父链足以证明有条件语义关系时才进入实现；若证据不足保持无候选。既有3F词证 registry 不自动新增或变更。
2. 明确复核范围：只准完整单一“盆腔粘连松解”语义且保留原证据、角色、状态、动作与对象，不能借标题复合的镜检或未经确认正文把目标变为腹腔镜；不混“腹膜（骨盆）”、腹的、卵巢/附件/输卵管/子宫、盆骨、腹盆腔、多操作、多部位及否定、既往、计划、冲突；不可按同码合并。A14021 是真正腹腔镜子枝，但本次证据不允许补入路；无明确入路只允许父层待核，不假设开放。所有非原字面消费的节点仍 Missing、Matched空、适当的质量证据，不得 CompletePathReview 或赋码。
3. 在 `src/ICD.Engine.Infrastructure/Cm3/Cm3OperationPathReviewer.cs` 或独立受控解析器先做 RED，再实现最窄、无硬编码ID/E、动态验证独立本地双语见证的完整父链回退。仅以前所有路径策略均无候选且源证完整唯一才可触发。合成必须覆盖真实词面、他源同名/同码/异常、精确源证缺失、不同对象或入路/条件、冲突、重复，多义和旧非空结果优先。若需新旗标/结构，CLI `Cm3OperationReview.cs` 仅必要白名单与独立来源/目标合法性核验，不改变旧候选对象及其他摘要。与3D/3E/3G词证桥互斥。先测试 RED，再最小实现 GREEN，不写病历到 repo。
4. 根独立冻结Release、安全全 Unit、Rule 和安全 Integration 子集（CM3BenchmarkTests、VolumeOneTabularReviewTests、ZContextWrapperMatchingTests），重跑既有47合成、阶段1双报告、2/3A字节指纹；两组真实原/结构恢复各双跑，20假设/23证据和原12候选对象均不变；若新增必须逐项核真实源证和非字面证据，不能增加完整匹配、结构阻断解锁或编码。真实逐记录明细仅 LOCALAPPDATA，仓库仅正式索引证据、合成、测试和匿名聚合。无数据库写入、默认CLI导入、激活或API。
5. 追加原工作记录 §80、四份接续文档顶部摘要及本轮计划。保留P05及其他未决、人工实施事实/独立编码等后续工作。

## 冻结验收
```powershell
dotnet build ICD.MultiPathEngine.slnx -c Release --artifacts-path $a --source "$a\empty-feed" '-p:NuGetAudit=false'
dotnet vstest "$a\bin\ICD.Engine.UnitTests\release\ICD.Engine.UnitTests.dll"
dotnet vstest "$a\bin\ICD.Engine.RuleTests\release\ICD.Engine.RuleTests.dll"
dotnet vstest "$a\bin\ICD.Engine.IntegrationTests\release\ICD.Engine.IntegrationTests.dll" "/TestCaseFilter:FullyQualifiedName~Cm3BenchmarkTests|FullyQualifiedName~VolumeOneTabularReviewTests|FullyQualifiedName~ZContextWrapperMatchingTests"
```
