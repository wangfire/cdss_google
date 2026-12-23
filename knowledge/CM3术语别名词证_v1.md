# CM3 术语别名词证 CM3-TERM-BIOPSY v1

范围：仅记录公开术语来源与本项目正式索引核证。没有病历、标签、患者参考码或外部编码映射。核验日期：2026-12-22。

## 词义来源

- [Regenstrief Institute LOINC® LP20669-5（Biopsy）](https://loinc.org/LP20669-5)：公开条目 Active；Part Type 为 Fragments For Synonyms。zh-CN 的正式译名是「活组织检查」，同义词列表含「活检」。条目创建日期 2000-06-07，不是译词的单独发布日期。项目复核观察到标作 2.80 的公开快照；[2.80 发行公告](https://loinc.org/news/loinc-version-2-80-hotfix-is-now-available)为 2025-02-26。另一次直接打开公开条目未显示版本标记，但同一词对可见。[发行目录](https://loinc.org/downloads)的 2.83（2026-08-19）是当前目录版，不据此声称已取得 2.83 条目版本化数据或译词首次发布日。
- [中华医学会消化病学分会《炎症性肠病诊断与治疗的共识意见（2018年，北京）》](https://csg.cma.org.cn/csg/a/iyuvld)，2018-05-01，二级节“结肠镜检查”：原文「黏膜活组织检查(以下简称活检)」。[同分会发布的2020年胃黏膜癌前病变专家共识](https://csg.cma.org.cn/csg/a/ab6n76)，2020-11-24，DOI 10.3760/cma.j.cn311367-20200915-00554，原文「病理活组织检查（以下简称活检）」。仅互证缩写，不采用这些共识讨论的器官、方法或诊疗建议。
- [美国国家癌症研究所术语词典：Biopsy](https://www.cancer.gov/publications/dictionaries/cancer-terms/def/biopsy)区别不同取材方法。因此通用名称本身不证明开放、经皮、闭合或其他方式。

LOINC® 术语资料归 Regenstrief Institute, Inc. 和 LOINC Committee；[来源及许可](https://loinc.org/license)。本索引仅保留词义所需的最小术语引文和来源标识。LP20669-5 不用作 CM3 原码，不引入外部术语库、其他同义词或运行时查询。

## 本地正式表核证

知识源：[CM3手术索引表.xlsx](CM3手术索引表.xlsx)，SHA-256 `2c3e4b68f5fa4674bba0b11f2bc6437b17d32a444e137165393e5d372b1a85d3`。

| Excel | A | G | F | B 原文 | C 原文 | D 原文 | E 原字段 | H 原文 |
|---:|---:|---:|---:|---|---|---|---|---|
| 5295 | 5294 | 0 | 0 | 活组织检查 | Biopsy | 活组织检查 | 空 | 活组织检查 |
| 5427 | 5426 | 5294 | 1 | ―甲状腺 NEC 06.11 | – thyroid gland NEC 06.11 | ―甲状腺 NEC | 06.11 | 活组织检查$甲状腺 NEC |

Excel 5428–5430 / A5427–5429 是该部位子级以下分别表示闭合性、经皮和开放的节点，不作为此别名结果。同表 Excel 2403 的 A2390→2402 是穿刺下的「骨（活检）」，C 字面 `bone(blopsy)`，不用于建立短词证据，也不自动改写源文。

## 审计判据

正常逐字、3C词面和3D双语范围均无候选后，只允许同组原文中的确切「活检」与逐字同一器官；从当前有效快照寻找 B/D「活组织检查」、C「Biopsy」真根及实际直接、无入路/范围/转引的器官子级。D 末尾 NEC 可以用于识别检索词边界，但不会消耗或改写该限定。E 只显示源字段。不会沿用更深层、填入入路或把部位归一到不同器官；明示相反侧、不同范围、多操作或否定不进入此渠道。每条仅供人工复核，整链 Missing，`SourceTerminologyAliasEvidence` 与 `SurfaceFormUnverified` 同现；仅源未表达而原片确有侧别时另加 `SourceLateralityUnspecified`。不赋码。
