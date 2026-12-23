# CM3 第三阶段 I：具体神经探查正式 NEC 父链证据实施计划

> 承接 §80 的 P02。用户已批准本轮核验；本对话内三位原生 GPT-6.2 Astra / max 协作。首批12份真实样本仍为开发探索集，独立人工编码未提供。目标仅为严格同动作、同对象的待复核正式源证据；不确认最终适用NEC、正式编码或临床实施，不写数据库/激活/API。

## 任务及边界

1. 核验正式 CM3 同一快照 A14271→14402（探查术―另见 切开术 / Exploration-see also Incision → 神经（颅的）（周围的） NEC / nerve(cranial)(peripheral) NEC）的 B/C/D/G/F/H/E 与实际同动作完整父链、NEC明确残余类别、其他特指子枝。A14403耳的、A14404根（脊髓的）、A14349脊髓神经根及A14342喉本体等是不同对象，不能因同部位或同码借用。A10179 喉的神经外/复发性/上位于切断而非探查，保留排除证据，不借动作或代码，不把复发性等译面泛化为等价词。根的另见保留未消费，不执行切开跳转，不据此推断实施切开或神经切断。
2. 独立正式来源核验明确具体神经及归属、NEC语义与概念边界，只使用泛化公开术语，无患者身份/原记录/组合对外；如 NLM MeSH D012009、国家医保局人体部位目录，以及正式术名(不同细码版本)；外部标准的扩展码存在并不证明本地树有相同特指节点，不拿外部码回填或宣称所有版本没有更特指，按现有本地历史索引证据条件审查。若具体解剖与本地同动作残余前提不足则保留无候选。不得使用任意以“神经”结尾的一般模板或混同不同具体神经。
3. 同一原始标题及明确当前正向正文证据，动作、对象、侧别语义一致才可考虑；任何复合神经/血管探查、切断、松解、修复、监测、既往、否定、计划或其他对象/范围/入路均排除。不借其他术式对象、部位，不拆重复步骤。若明确左右两种书写需核语义不冲突，源无侧别则保留缺证旗；原证据范围及20假设/23跨度不变。外部具体神经只做明确来源的有限固定解剖证据，不构造任意别名或代码表。
4. 仅在确认同版目标唯一、源完整、独立解剖词证成立时，先写RED，再在 `Cm3OperationPathReviewer.cs` 及独立窄resolver加回退（所有既有通道零时才启用）。全链 Missing、Matched空、源可能另见未消费及具体部位/NEC尚待核，若含源指引质量优先 UnresolvedIndexEvidence，不生成 CompletePathReview 或赋码；不得按硬编码A/E选择，必须从实际 B/C/D/H/E和结构验证，重复/坏源/同码错链/相近动作/未证侧别应拒绝。原3F注册表中词证、安全机制保留；如另增来源关系，明确隔离、版本化与非等价边界。
5. CLI `Cm3OperationReview.cs` 仅必要新旗、独立同版源验证、与旧桥互斥、保留旧对象/摘要字段。结合组装元数据及证据，错误候选关闭此新通道，不改变其他候选。真实报告不含病历正文或身份。先专项RED/GREEN，统一 Release，全 Unit、Rule、安全Integration限定子集，原47合成、阶段1双报告、阶段2/3A字节、真实原/恢复各双跑；旧13完整候选对象不变，新增必须逐真源核验、不增加完整路径，不骗取候选数。真实原文与逐记录报告只在私有本机，仓库只保存匿名聚合、正式源证、合成和测试。
6. 更新原工作记录 §81 与四份接续文档。其余无候选、结构阻断、真实独立编码、知识库持久化与API仍待，未操作现网。

## 安全验收命令
```powershell
dotnet build ICD.MultiPathEngine.slnx -c Release --artifacts-path $a --source "$a\empty-feed" '-p:NuGetAudit=false'
dotnet vstest "$a\bin\ICD.Engine.UnitTests\release\ICD.Engine.UnitTests.dll"
dotnet vstest "$a\bin\ICD.Engine.RuleTests\release\ICD.Engine.RuleTests.dll"
dotnet vstest "$a\bin\ICD.Engine.IntegrationTests\release\ICD.Engine.IntegrationTests.dll" "/TestCaseFilter:FullyQualifiedName~Cm3BenchmarkTests|FullyQualifiedName~VolumeOneTabularReviewTests|FullyQualifiedName~ZContextWrapperMatchingTests"
```
不执行任何默认导入/数据库审计写入测试。
