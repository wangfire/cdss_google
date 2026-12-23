# CM3 第三阶段 F：正式术语词证库与无候选审核实施计划

> 承接工作记录 §77，用户已批准沿正式术语证据库及剩余缺口的路线继续。本轮使用同一对话内三位原生 GPT-6.2 Astra/max 子智能体。首批12份仍为开发探索集，无独立人工编码，不得将辅助候选当作人工标签、正式赋码或真实准确率。

**目标**：将既有正式词证转入可审、可复验、版本化的离线结构化注册表，形成可管理的待审核队列；真实既有11条候选路径保持不变，不因增加词证管理能力而强填新码。

## 任务及验收边界

1. 在 `src/ICD.Engine.Infrastructure/Cm3/` 新增固定、只读的结构化词证及校验组件；接入 `Cm3OperationPathReviewer.cs` 现有词证回退。词证必须具有独立身份、版本、标准概念、正式来源/许可、精确别名、标准文字、语种及适用规则；仅已证实的活检词证 CM3-TERM-BIOPSY v1 可参与待核候选。禁止自由执行规则、码值或目标节点回填、运行时联网/外部导入/自动激活。未知、不完整、冲突及篡改的注册表应关闭术语回退，不影响原普通/词面/双语索引候选。明确区分词义证据与本地索引路径证据。
2. 先在 `tests/ICD.Engine.UnitTests/Cm3OperationPathReviewerTests.cs` 及注册表专项测试中建立不合法、缺失、冲突及正控的 RED，后实现 GREEN；已有 CM3-TERM-BIOPSY v1 对象、前提、侧别、入路、NEC 均沿用，不增加真实完整路径。新词证提案不参与匹配。
3. 审查3E的10个可检索但无合格路径、2个阻断。只用本机最小化记录与官方CM3源表核对相应语义类别、真实路径前提、独立词证与非等价边界。公开来源只发泛化通用术语查询，不发送病例文本或身份。实际逐记录及候选提案保存在本机受控目录；仓库只保存匿名统计、必要公共词证、合成数据。记录缺少索引、缺词证、结构/范围/入路/动作等原因，提交人工核对建议，不将同码或相近词作为同义证据。
4. 冻结后独立 Release 构建，运行全 Unit、Rule 和安全 Integration 子集（Cm3BenchmarkTests、VolumeOneTabularReviewTests、ZContextWrapperMatchingTests），不执行写入审计的其他 Integration，不执行默认 ImportCli、数据库导入/激活或API。重跑47合成输入、真实原始及恢复控制各两次，比较字节一致及所有既有11条路径的原字段、假设/证据序号/跨度/状态；重跑阶段1历史基准并核对阶段2及3A源码与输出。验证新证据失效只关闭词证分支，不改变其他匹配。
5. 输出原工作记录 §78、四份CM3接续文档顶部摘要、本轮计划及匿名审计/测试证明；人工独立编码、完整父链限定、真实评分与隔离持久化仍单列未完成。

## 分工
- 词证注册表、matcher 及专项测试：源证组。
- 10无候选/2阻断本地核查、通用术语正式出处与待审提案：解析组；禁止修改匹配权重。
- 独立核验：安全 CLI 双跑、原输入指纹、候选与旧基准对照。
- 根：冻结后独立成品构建、全安全回归、证据核验与文档收尾。

## 可重复命令
以仓库为工作目录，创建独立 `artifacts/cm3-phase3F-independent-<timestamp>/empty-feed`，使用缓存依赖：
```powershell
dotnet build ICD.MultiPathEngine.slnx -c Release --artifacts-path $a --source "$a\empty-feed" '-p:NuGetAudit=false'
dotnet vstest "$a\bin\ICD.Engine.UnitTests\release\ICD.Engine.UnitTests.dll"
dotnet vstest "$a\bin\ICD.Engine.RuleTests\release\ICD.Engine.RuleTests.dll"
dotnet vstest "$a\bin\ICD.Engine.IntegrationTests\release\ICD.Engine.IntegrationTests.dll" "/TestCaseFilter:FullyQualifiedName~Cm3BenchmarkTests|FullyQualifiedName~VolumeOneTabularReviewTests|FullyQualifiedName~ZContextWrapperMatchingTests"
```
不对现网数据库、API或正式知识库进行任何写入。正式运行结果、数值和文件链接以本轮最终证据为准。
