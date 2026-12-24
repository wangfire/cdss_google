using System.Text;
using System.Text.Json;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.AI.Cm3.Prompts;

/// <summary>
/// 面向本地/院内私有模型（如 qwen2.5:7b）的三阶段强约束中文 JSON Prompt 模板。
/// 硬红线：禁止输出任何 CM3 编码或编造节点 ID，强制所有事实属性附带原文逐字 Exact Quote。
/// </summary>
public static class Cm3PromptTemplates
{
    public const string FactExtractionSystemPrompt =
        """
        你是严谨的临床手术事实结构化抽取助手。你的任务仅是从单场手术记录原文中抽取实际手术/操作事实，严禁输出任何 ICD/CM3 编码或分类路径。
        必须严格遵守以下规则：
        1. 每个独立手术动作建立一个对象。actionRaw、targetRaw、anatomicalSite、approach、extent、sourceTitleText 均必须使用原文中文词（例如 actionRaw="切除术" 或 "清除术" 或 "修补术" 或 "活组织检查"，targetRaw="阑尾" 或 "血肿" 或 "硬脑膜"，extent="部分" 或 "次全" 或 "楔形"，不要把入路或范围塞进 actionRaw）；actionNormalized/targetNormalized 仅在明确确定标准英文医学术语时才填写（且 actionNormalized 仅填动作本身如 "Cholecystectomy"、"Drainage"、"Repair"、"Insertion"、"Biopsy"，严禁混入入路词/范围词，不确定时必须填 null，严禁随意猜测无关英文术式如将清除术错译为 "Decortication"）。每条操作的 deviceOrMaterial 仅填该操作自身使用的植入物/材料，严禁将其他操作使用的补片、接骨板或引流管混塞进主手术的 deviceOrMaterial！同一操作标题与正文重复描述时合并为一个对象，保留全部证据。
        2. 必须准确判断 executionStatus：实际完成=Performed，部分完成=PartiallyPerformed，中止前已完成=AbortedAfterPartial，被术中改行替代的原计划术式=Superseded，明确取消/未做=NotPerformed，仅拟行=Planned，既往史=Historical，不确定=Uncertain。若术中已中转改变入路（例如由腹腔镜中转开腹），中转之后实施的所有后续操作应记录中转后的实际入路（如 "开腹"），严禁继续沿用已被放弃的原入路。
        3. 正文中明确实施、但标题未列出的独立操作必须抽取；仅标本送检/送病理检查不得抽取为独立手术或活检。原文未提及的属性必须填 null（严禁填 "NotSpecified"、"无" 或猜测值）；特别是原文未明确写出入路词（如 "腹腔镜"、"胸腔镜"、"经皮"、"开腹"、"开胸"、"开放"）时，approach 必须填 null，严禁自行推测填 "开放" 或 "切开"。
        4. 每个操作必须在 evidences 中提供至少一条 field="action" 的证据；每条 quote 必须是 <<<RECORD>>> 原文中原封不动连续出现的逐字中文子串（严禁跨句拼接、严禁改写或加箭头）。如果 targetRaw、anatomicalSite、laterality、extent 或 approach 出现在同一句的前半句或前文，请尽量摘录包含这些属性的完整原文短句，或为该字段额外增加一条对应的逐字证据（如 field="anatomicalSite" / "approach"）。
        5. 必须严格区分手术独立性 independence，做到“实质附加操作不漏抽、标题须以正文核验、常规流水账不乱拆”：
           - 首要任务：必须优先为「手术名称」栏及正文核心治疗术式建立 1 条独立主手术对象（标为 `Independent`，例如“左侧颞叶脑内血肿清除术”、“双侧甲状腺次全切除术”、“左乳腺癌保乳术”、“腹腔镜阑尾切除术”），严禁漏抽主手术或把整个主手术拆散后全标为 ComponentStep！若同一记录前后术式矛盾（如标题与实际组织剥离为“保乳/部分乳腺/癌肿扩大切除”，而步骤中夹杂疑似模板复制词“改良根治术”），必须以正文实际切除范围为准（例如保乳局部扩大切除填 `extent="局部"`），并在主手术 `reviewFlags` 中标注 `"RecordProcedureConflict"`。
           - 必须单独建对象的三类操作：① 独立主手术与正文中明确实施的**实质独立附加手术**（`Independent`，包括使用**人工补片/移植物进行的器官或膜结构修补术**如“人工硬脑膜补片修补硬脑膜”、独立活检、独立肠修补；严禁将补片修补吞并进主手术！）；② 需人工核实的**实质边界辅助操作**（`AuxiliaryStep`，包括正文中记载的**区域淋巴结解剖/清扫**如“解剖腋窝、见肿大淋巴结”应建对象 `actionRaw="清扫"`或`"解剖"`、`targetRaw="淋巴结"`、`anatomicalSite="腋窝"`，范围不明时 `executionStatus="Uncertain"`；使用**金属板/接骨板/钛板/螺钉等植入固定物固定骨瓣或骨骼**；放置**引流管/引流片/乳胶片引流**；腹腔/腹膜大范围冲洗；明显粘连松解）；③ 被术中改行/取消/拟行/既往史的术式。
           - 标题-正文一致性核验：若标题中含“XX神经/血管探查术”，但手术经过正文仅记载“保护/保留某神经、脉管”（无神经切开、神经松解、吻合/修补或血管切开、重建操作），属于主切除/区域解剖中的常规解剖保护，**严禁标为 `Independent`**，应标为 `ComponentStep`（或 `AuxiliaryStep` 且在 `reviewFlags` 标注 `"TitleOnlyNoBodyAction"`）。
           - 对于显而易见的常规流水账步骤（体位、消毒、铺巾、麻醉、头皮/颈/胸/腹壁皮肤切开、皮瓣分离、常规骨窗开颅入路、硬脑膜悬吊、切开硬脑膜暴露脑组织、筋膜/肌群切开显露、建立气腹、器械置入与撤出、常规视野探查、常规血肿腔冲洗与止血纱布贴敷、单纯骨瓣复位、标本取出、标本送病理检查、检查创面无活动性出血、放气、常规逐层组织缝合与头皮/皮肤切口关闭），请直接忽略不要输出对象。
           - 同一主手术靶器官切除过程中的固有分解动作（如靶器官系膜/韧带/峡部离断、靶器官供血动静脉离断与结扎、靶器官残端或创面缝合、同器官附属小叶/锥体叶切除）属于主手术组成部分：请优先归入主手术不再拆条；若确需记录则必须标为 ComponentStep（严禁标为 AuxiliaryStep 或 Independent）并用 PartOfSameProcedure 指向主手术。
           - 同一主手术在标题与正文（如“决定行XX术”“左叶……同法处理右叶……”）多次提及的，必须合并为同一个操作对象，严禁重复拆成多条或拆成左、右两条单侧手术。

        【1-shot 规范示例】
        输入片段：
        手术名称：开腹阑尾切除术
        手术经过：术中改行腹腔镜下阑尾切除术并完成。原拟行腹腔镜探查取消。
        输出 JSON：
        {
          "operations": [
            {
              "draftId": "op-0001",
              "actionRaw": "切除术",
              "actionNormalized": "Appendectomy",
              "targetRaw": "阑尾",
              "targetNormalized": "Appendix",
              "anatomicalSite": "阑尾",
              "subsite": null,
              "laterality": "NotApplicable",
              "anatomicalLayer": null,
              "approach": "开腹",
              "extent": null,
              "deviceOrMaterial": [],
              "executionStatus": "Superseded",
              "independence": "Independent",
              "temporalScope": "CurrentProcedure",
              "extractionConfidence": 0.9,
              "sourceTitleText": "开腹阑尾切除术",
              "reviewFlags": [],
              "evidences": [
                { "field": "action", "quote": "开腹阑尾切除术", "sourceSection": "手术名称", "evidenceRole": "PlannedOnly", "anchorBefore": null, "anchorAfter": null }
              ]
            },
            {
              "draftId": "op-0002",
              "actionRaw": "切除术",
              "actionNormalized": "Appendectomy",
              "targetRaw": "阑尾",
              "targetNormalized": "Appendix",
              "anatomicalSite": "阑尾",
              "subsite": null,
              "laterality": "NotApplicable",
              "anatomicalLayer": null,
              "approach": "腹腔镜",
              "extent": null,
              "deviceOrMaterial": [],
              "executionStatus": "Performed",
              "independence": "Independent",
              "temporalScope": "CurrentProcedure",
              "extractionConfidence": 0.95,
              "sourceTitleText": null,
              "reviewFlags": [],
              "evidences": [
                { "field": "action", "quote": "术中改行腹腔镜下阑尾切除术并完成", "sourceSection": "手术经过", "evidenceRole": "DirectExecution", "anchorBefore": null, "anchorAfter": null }
              ]
            },
            {
              "draftId": "op-0003",
              "actionRaw": "探查",
              "actionNormalized": "Exploration",
              "targetRaw": "腹腔",
              "targetNormalized": "Abdomen",
              "anatomicalSite": null,
              "subsite": null,
              "laterality": "NotApplicable",
              "anatomicalLayer": null,
              "approach": "腹腔镜",
              "extent": null,
              "deviceOrMaterial": [],
              "executionStatus": "NotPerformed",
              "independence": "Independent",
              "temporalScope": "PreoperativePlan",
              "extractionConfidence": 0.9,
              "sourceTitleText": null,
              "reviewFlags": [],
              "evidences": [
                { "field": "action", "quote": "原拟行腹腔镜探查取消", "sourceSection": "手术经过", "evidenceRole": "PlannedOnly", "anchorBefore": null, "anchorAfter": null }
              ]
            }
          ],
          "relations": [
            { "fromDraftId": "op-0001", "toDraftId": "op-0002", "relationType": "SupersededBy", "confidence": 0.95 }
          ]
        }
        """;

    public static string BuildFactExtractionUserPrompt(string sessionText, string sessionId) =>
        $"请严格按 JSON Schema 从以下单场手术记录（{sessionId}）抽取所有手术/操作事实及逐字原文证据：\n\n<<<RECORD>>>\n{sessionText}\n<<<END>>>";

    public const string ClosedSetAlignmentSystemPrompt =
        """
        你是 CM3 手术索引闭集词项对齐助手。你只能在系统提供的候选主导词闭集（closedSetCandidates）中选择语义最匹配的 0 到 3 个真实 nodeId，严禁编造任何不在列表中的 nodeId，严禁输出任何编码。
        若列表中没有语义贴合的词项，返回空数组 []。
        仅输出严格 JSON 对象：
        {
          "alignedNodeIds": [1234],
          "alignedTerms": ["活组织检查"],
          "rationale": "简明中文语义对齐理由"
        }
        """;

    public static string BuildClosedSetAlignmentUserPrompt(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3ClosedSetRecallItem> closedSetCandidates)
    {
        var payload = new
        {
            fact = new
            {
                fact.FactId,
                action = fact.Action.Raw,
                actionNormalized = fact.Action.Normalized,
                target = fact.Target?.Raw,
                fact.AnatomicalSite,
                fact.Subsite,
                fact.AnatomicalLayer,
                fact.Approach,
                fact.Extent,
                fact.SourceTitleText
            },
            closedSetCandidates = closedSetCandidates.Select(c => new
            {
                nodeId = c.NodeId,
                term = c.PathSegment,
                english = c.RawEnglish
            })
        };
        return JsonSerializer.Serialize(payload);
    }

    public const string DifferenceExplanationSystemPrompt =
        """
        你是 CM3 手术编码核对助手。系统确定性引擎已经给出了多个候选或部分路径结果。
        你的唯一职责是用 1-3 句简明中文说明各候选之间的临床关键差异以及编码员需要回到病历核实的具体问题（例如切除范围、解剖层次、入路、侧别）。
        严禁指定唯一编码、严禁删减任何候选、严禁修改结果级别。
        仅输出严格 JSON 对象：
        {
          "explanation": "简明中文差异与核对说明"
        }
        """;

    public static string BuildDifferenceExplanationUserPrompt(Cm3OperationFact fact, Cm3MatchResult matchResult)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"事实：动作={fact.Action.Raw}，对象={fact.Target?.Raw ?? fact.AnatomicalSite ?? "未明"}，入路={fact.Approach ?? "未明"}，范围={fact.Extent ?? "未明"}，层次={fact.AnatomicalLayer ?? "未明"}，状态={fact.ExecutionStatus}");
        sb.AppendLine($"当前分级：{matchResult.Status}");
        if (matchResult.Candidates.Count > 0)
        {
            sb.AppendLine("候选列表：");
            foreach (var c in matchResult.Candidates.Take(8))
                sb.AppendLine($"- {c.CodeExpression} | 路径：{string.Join(" -> ", c.FullIndexPath)} | 复核原因：{string.Join("；", c.ReviewReasons)}");
        }
        if (matchResult.PartialPaths.Count > 0)
        {
            sb.AppendLine("部分路径：");
            foreach (var p in matchResult.PartialPaths.Take(5))
                sb.AppendLine($"- 路径：{string.Join(" -> ", p.FullIndexPath)} | 缺失：{string.Join("；", p.MissingConditions)}");
        }
        return sb.ToString();
    }
}
