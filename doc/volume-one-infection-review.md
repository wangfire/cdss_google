# 第一卷感染词条与第三卷限定路径复核

## 证据边界

第一卷 A56.1 的标题包括盆腔腹膜的衣原体感染，包含项还列出附睾炎、睾丸炎及女性盆腔炎性疾病。因此主码本身不能证明性别。N74.4* 的名称明确限定女性衣原体性盆腔炎性疾病。[WHO 第一卷 A56.1](https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=A56) 和 [N74.4*](https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=N74.4)

本地第三卷 45401 → 45408 → 45409 对应 Chlamydia, chlamydial → female → pelviperitonitis。普通 peritonitis 在同一主导词下另有分支，不能删除盆腔限定。[NHS ICD-10 第五版第三卷 C](https://classbrowser.nhs.uk/ICD-10-5TH-Edition/vol3/KRA_C.html)

CDC 将盆腔腹膜炎列在女性上生殖道炎症谱内，衣原体为相关病原之一。此关系不能反向证明所有盆腔腹膜感染均已诊断为女性盆腔炎性疾病。[CDC 盆腔炎性疾病指南](https://www.cdc.gov/std/treatment-guidelines/pid.htm)

## 运行与更新

在仓库根目录运行 ./export-volume-infections.ps1，从本地第一卷标准诊断工作簿前两张工作表的 A、B 列生成 VolumeOneInfections.tsv。更新工作簿后需核对表序与列定义，重新生成并编译。资源仅收录具有单一亚目码且符合指定感染句式的条目。

运行时完整匹配病原、明示部位与感染词，并核对解析实体。第一卷存在歧义时不生成主码。另行核对第三卷真实父子节点与第一卷主码，遇到多条符合的路径停止附加提示。缺少性别时保持未知，明确相反性别时排除该分支。感染与炎症仅用于生成复核问题，不进入同义词库。

调用方应先检查 RequestStatus、RequiresManualReview 和 InfectionReview。PrimaryCode 是第一卷依据，SourceIds 与 PathNames 是待核实路径，ConditionalSecondaryCode 只能在 MissingConditions 得到核实后重新判断。第一卷完整匹配生成独立单主码候选，证据通道为 VolumeOneExact，不虚构第三卷节点。主码经过分类规则分档，同档排序优先考虑第一卷完整证据。性别与炎症未确认时，首选主码不能自动扩展为剑星组合。当前实现只处理原文完整符合句式的诊断，附加限定不会被剥离。
