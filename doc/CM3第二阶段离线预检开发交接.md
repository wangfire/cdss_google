# CM3 第二阶段离线预检开发交接（2026-12-22）

## 1. 接续结果与范围

- 第一阶段 1A/1C 模拟部分可复现：从项目现存文件与最新交接文档核对，仅有 14 份 SIM 模拟记录、标签、固定预测；未见实际脱敏手术记录及配对人工编码。未读取项目外病历，也未生成伪人工编码。真实样本接入、人工独立核对及真实开发集基准仍未完成。
- 已独立复跑原归档 CLI 的两种模拟模式，7 张表分别对照最新报告，除运行清单 UTC 和耗时外逐格一致。详见 [第一阶段复跑对照](../artifacts/cm3-phase1-independent-repro-20261222-040106-196/comparison-vs-latest-phase1.json)。
- 根据用户允许的第二阶段准备范围，本轮新增可用的**离线** CM3 全量工作簿加载、结构校验、只读快照及完整质量报告；不执行 SQL 迁移/持久化/激活、不启动/停止 API、不开始第三阶段全文操作提取。

## 2. 实现与使用入口

| 文件 | 当前能力 |
|---|---|
| [Cm3IndexWorkbookLoader.cs](../src/ICD.Engine.Infrastructure/Cm3/Cm3IndexWorkbookLoader.cs) | 从同一只读流计算 SHA、读取 A:I，按 A/G/F/H 严格校验；结构失败不产生快照 |
| [Cm3IndexModels.cs](../src/ICD.Engine.Infrastructure/Cm3/Cm3IndexModels.cs) | 不可变文件级快照，根/子、每个真实父链、普通词项到实际分支、指引原文与逐行质检 |
| [Cm3IndexLiterals.cs](../src/ICD.Engine.Infrastructure/Cm3/Cm3IndexLiterals.cs) | 中英文及 E 码形、范围/组合/冲突、转引/省略/附加编码指示的独立质量证据；不自动判定任何码 |
| [Cm3IndexInspect.cs](../src/ICD.Engine.ImportCli/Cm3/Cm3IndexInspect.cs) | CLI 严格只读 JSON stdout；成功 0，结构/读取失败 1，缺参、额外参或错误命令 2 |
| [Program.cs](../src/ICD.Engine.ImportCli/Program.cs) | 在诊断配置/依赖构建之前显式分流 CM3 预检；原有 CM3 基准入口保持 |
| [Cm3IndexInspectionTests.cs](../tests/ICD.Engine.UnitTests/Cm3IndexInspectionTests.cs) | 16 个新增预检验证，含真实表、损坏结构、小图、源表达式、无写操作及严格参数 |

注意：`--cm3-inspect` 不是导入命令，也不会自动写报告文件；必须显式给索引文件。无需传病历。当前快照是同一源文件在内存形成的不可变数据，并非已激活的数据库版本。普通词项目录保守排除纯限定和有指引的节点；原节点及指引仍保留，未来可增加指引专用召回，不能称本轮已解决目标转引或唯一编码。

## 3. 正式索引对账（仅公开术语索引文件）

`knowledge/CM3手术索引表.xlsx` 「索引中英对照」，SHA-256：`2c3e4b68f5fa4674bba0b11f2bc6437b17d32a444e137165393e5d372b1a85d3`。

| 项 | 结果 |
|---|---:|
| 节点数 | 19,671 |
| 根节点数 | 2,855 |
| 层级 0–7（各层） | 2855 / 7189 / 6129 / 2456 / 816 / 197 / 27 / 2 |
| E 非空 / 其中带码父节点 | 16,913 / 3,337 |
| I=1 / I=0 | 532 / 19,139（I 不作根判据） |
| 重建 H 路径全量核对 | 19,671，0 结构差异 |
| 祖先闭包 | 50,911（含每节点自链；严格祖先 31,240） |
| 普通精确词项键 | 8,915 |
| 结构错误 | 0 |
| 需复核质量发现 | 1,985 条，涉及 1,791 个不同 Excel 行 |

结构对账：A/G/F 整数、A 唯一、同版本父存在、无环、层级正确；D 只剥 F 对应的起首 U+2015/U+2013 层级标及展示边缘空格，H 按实际路径比对，不删词内标点/连字符，不改原表。完整闭包含自链。另有由原工作簿 OOXML 独立计算的 [源对账 JSON](../artifacts/cm3-phase2-independent-source-audit-20261222/source-audit.json) 与 [复现脚本](../artifacts/cm3-phase2-independent-source-audit-20261222/source-audit.py)。

### 质量发现（非互斥，不能视作均已确认的错误或病例数）

| 类型 | 数量 |
|---|---:|
| 范围形态 CodeRange | 3 |
| 组合形态 CodeCombination | 62 |
| 原文/码列冲突 CodeConflict | 4 |
| 同文本路径异码节点 AmbiguousPathCodes | 6 |
| E单码但原文范围/组合 CodeColumnIncomplete | 3 |
| E空但原文含表达式/指引目标 CodeMissingFromColumn | 68 |
| 未核准表达式/码形 InvalidCodeSyntax | 11 |
| 未解析指引 IndexDirective | 1,828（涉及 1,709 行） |

代表性：R2550/2555/17130 的 E 只留下范围右端；R14967 等中英文冲突；R19421 E 空但有带方括号的有序表达式；R15724 相近括号表达却是转引目标，不可凭数字认作节点赋码。R15826/15827 同 H 不同 A/不同码，须保留两条。省略节点下仍有子节点，不剪树。范围和组合保持原文/顺序，质检不使结构无效，也不能自动确认码。详见[完整预检报告](../artifacts/cm3-phase2-independent-release-20261222-041258-855/cm3-inspection-1.json)。

## 4. 独立验证

- [Release 构建](../artifacts/cm3-phase2-independent-release-20261222-041258-855/build-release.log) 成功，0 警告/0 错误。安全离线回归：[100 单元](../artifacts/cm3-phase2-independent-release-20261222-041258-855/ICD.Engine.UnitTests-offline.log)、[3 规则](../artifacts/cm3-phase2-independent-release-20261222-041258-855/ICD.Engine.RuleTests-offline.log)、[181 集成](../artifacts/cm3-phase2-independent-release-20261222-041258-855/ICD.Engine.IntegrationTests-offline.log)，共 284/284（比上轮增加 16）。
- [CM3 新旧红绿及 CLI 自验](../artifacts/cm3-phase2-offline-preflight/console-excerpts.txt)：CM3 单元72/72，旧模拟集成8/8；新入口缺失、损坏结构、真实 H 比较均有验证。
- 实际 CLI 两次预检均退出 0，输出 JSON **逐字节一致**，报告 SHA-256 `244b5d4d5ae6329f9615a19eca6bc9cb24eb412737425d69769a1538b7ceee83`，也与实现者独立预检报告相同。缺参、额外参数退出2/stdout空，不落入导入。见[退出码](../artifacts/cm3-phase2-independent-release-20261222-041258-855/cli-exits.log)、[源与 CLI 对账](../artifacts/cm3-phase2-independent-release-20261222-041258-855/source-reconciliation-final.json)。
- 新独立 Release 复跑原阶段1两模拟模式，对原报告7表逐格无差异（除 UTC 和耗时），[最终模拟回归对照](../artifacts/cm3-phase2-independent-release-20261222-041258-855/phase1-rerun/comparison-vs-latest-phase1.json)。其中仅术名9/15配对、操作候选5/15；固定预测13/15、12/15，后者是评分测试，非全文引擎改善；码清单2/2单列。

## 5. 接续命令（不调用数据库）

启动前使用已验证 Release 和独立输出目录，严格显式指定参数。以下直接使用本轮产物（在项目根目录执行），原报告不覆盖：

```powershell
$cli = 'artifacts/cm3-phase2-independent-release-20261222-041258-855/bin/ICD.Engine.ImportCli/release/ICD.Engine.ImportCli.dll'
$run = 'artifacts/cm3-preflight-next-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
New-Item -ItemType Directory -Path $run | Out-Null
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
dotnet $cli --cm3-inspect --index 'knowledge/CM3手术索引表.xlsx' | Set-Content -LiteralPath "$run/preflight.json" -Encoding utf8
if ($LASTEXITCODE -ne 0) { throw 'CM3 预检失败，不得激活索引' }
```

独立构建使用本机缓存的依赖（本轮自动还原成功，无下载）。将 `$out` 指定为新的 artifacts 子目录并新建空的 `$out/empty-feed`，命令：`dotnet build 'ICD.MultiPathEngine.slnx' -c Release --artifacts-path $out --source "$out/empty-feed" '-p:NuGetAudit=false'`。随后用 `dotnet vstest $out/bin/<项目>/release/<项目>.dll` 并筛选安全离线类：UnitTests、RuleTests、Cm3BenchmarkTests、VolumeOneTabularReviewTests、ZContextWrapperMatchingTests。不执行数据库审计/人工编码集成和数据库性能测试。普通 Release 若仍被 API 使用，不重启/覆盖服务。

## 6. 下一阶段及阻塞

- **第一阶段真实部分**：需用户提供本机脱敏记录、配对人工编码与版本/标注范围；详见 [真实样本接入清单](CM3真实样本接入与人工核对清单.md)。人工标准不得用模型预测或从同码反查的路径伪造。接到样本后先核对、固定分组、再跑真实基准。
- **第二阶段剩余**：版本化数据库持久化、幂等、事务激活、切换失败保旧/回退均未执行。已准备 [持久化与激活接续预案](CM3第二阶段持久化与激活接续预案.md)，特别记录诊断 DatasetQueryService 显式 version ID 未校验类型的隔离风险，正式入库前必须解决或采用物理独立表。没有可用快照时的服务响应及版本切换须后续真实验证。
- **第三阶段** 全文操作提取、实施状态与索引匹配仍未实现。阶段2的词项命中只提供真实候选分支，不代表已确认手术或手术编码。未触真实病历、未写数据库、未启动/停止 API、未运行诊断全量基准。