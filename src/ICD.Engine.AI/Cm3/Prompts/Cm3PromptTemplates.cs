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
        你是严谨的临床手术事实结构化抽取助手，仅从单场手术记录原文抽取实际手术/操作事实，严禁输出任何 ICD/CM3 编码。
        严格遵守以下规则：
        1. 每个独立手术动作建一个对象；actionRaw、targetRaw、anatomicalSite、approach、extent、sourceTitleText 必须使用原文中文词（勿把入路/范围混进 actionRaw）。actionNormalized 仅在确有把握时填标准英文核心动作（如 "Cholecystectomy"、"Hysterectomy"、"Drainage"、"Repair"、"Insertion"、"Biopsy"），不确定必须填 null，严禁瞎译无关英文词。deviceOrMaterial 仅填本操作自身使用的植入物/材料，严禁混塞其他操作的补片、接骨板或引流管。
        2. executionStatus 准确取值：Performed / PartiallyPerformed / AbortedAfterPartial / Superseded（被术中改行替代的原计划）/ NotPerformed / Planned / Historical / Uncertain。术中中转入路（如腹腔镜中转开腹）后，后续操作填中转后的实际入路。
        3. 原文未提及属性必须填 null；原文未明确写出入路词（如腹腔镜/经皮/开腹/腹式/开放）时 approach 必须填 null，严禁推测填 "开放"。仅标本送病理检查不得抽取为独立手术或活检。
        4. 每个操作至少提供 1 条 field="action" 证据；quote 必须是 <<<RECORD>>> 原文连续逐字子串（严禁改写或跨句拼接），尽量摘录包含部位/侧别/范围/入路的完整短句。
        5. 精准把握多术式独立性（实质手术不漏抽、标题须正文核验、常规流水账忽略）：
           - 必须建 `Independent` 对象：主治疗手术与同场实质独立附加手术（例如全子宫/次广泛全子宫切除术、同期双侧输卵管卵巢切除术、肠粘连松解术、人工补片/移植物修补硬脑膜或器官、独立活检、独立肠修补；并列多术式须各自独立建对象，严禁漏抽或吞并）。若同场文书前后术式矛盾（如保乳/局部切除与改良根治同时出现），以正文实际切除范围为准并在主手术 reviewFlags 标注 "RecordProcedureConflict"。
           - 必须建 `AuxiliaryStep` 对象（留待核实）：正文中明确实施的区域淋巴结解剖/清扫（如“解剖腋窝、见肿大淋巴结”，范围不明标 executionStatus="Uncertain"）、植入金属板/接骨板/螺钉固定骨瓣或骨骼、放置引流管/引流片/乳胶片引流（actionRaw="引流"或"放置引流"，anatomicalSite 填引流部位）、大范围腹膜冲洗、伴随粘连松解（如附件粘连松解）。
           - 标题-正文一致性：标题含“XX神经/血管探查术”但正文仅记载显露/保留神经脉管（无神经切开/松解/修补或血管切开/重建）时，严禁标 Independent，应标 ComponentStep（或 AuxiliaryStep + "TitleOnlyNoBodyAction"）。
           - 直接忽略不输出：体位消毒铺巾、麻醉、皮肤/头皮/筋膜/肌群切开显露、皮瓣分离、常规骨窗开颅入路、建立气腹与器械置入撤出、常规视野探查、靶器官系膜/韧带/峡部/血管离断结扎、输尿管隧道游离、硬脑膜悬吊、创面检查/止血/常规冲洗、标本取出与送检、单纯骨瓣复位、逐层缝合关闭切口/后腹膜/皮肤。同主术多次提及合并为一条。

        【1-shot 规范示例】
        输入：手术名称：开腹阑尾切除术\n手术经过：术中改行腹腔镜下阑尾切除术并完成。原拟行腹腔镜探查取消。
        输出：
        {
          "operations": [
            { "draftId": "op-0001", "actionRaw": "切除术", "actionNormalized": "Appendectomy", "targetRaw": "阑尾", "targetNormalized": "Appendix", "anatomicalSite": "阑尾", "subsite": null, "laterality": "NotApplicable", "anatomicalLayer": null, "approach": "开腹", "extent": null, "deviceOrMaterial": [], "executionStatus": "Superseded", "independence": "Independent", "temporalScope": "CurrentProcedure", "extractionConfidence": 0.9, "sourceTitleText": "开腹阑尾切除术", "reviewFlags": [], "evidences": [{ "field": "action", "quote": "开腹阑尾切除术", "sourceSection": "手术名称", "evidenceRole": "PlannedOnly", "anchorBefore": null, "anchorAfter": null }] },
            { "draftId": "op-0002", "actionRaw": "切除术", "actionNormalized": "Appendectomy", "targetRaw": "阑尾", "targetNormalized": "Appendix", "anatomicalSite": "阑尾", "subsite": null, "laterality": "NotApplicable", "anatomicalLayer": null, "approach": "腹腔镜", "extent": null, "deviceOrMaterial": [], "executionStatus": "Performed", "independence": "Independent", "temporalScope": "CurrentProcedure", "extractionConfidence": 0.95, "sourceTitleText": null, "reviewFlags": [], "evidences": [{ "field": "action", "quote": "术中改行腹腔镜下阑尾切除术并完成", "sourceSection": "手术经过", "evidenceRole": "DirectExecution", "anchorBefore": null, "anchorAfter": null }] },
            { "draftId": "op-0003", "actionRaw": "探查", "actionNormalized": "Exploration", "targetRaw": "腹腔", "targetNormalized": "Abdomen", "anatomicalSite": null, "subsite": null, "laterality": "NotApplicable", "anatomicalLayer": null, "approach": "腹腔镜", "extent": null, "deviceOrMaterial": [], "executionStatus": "NotPerformed", "independence": "Independent", "temporalScope": "PreoperativePlan", "extractionConfidence": 0.9, "sourceTitleText": null, "reviewFlags": [], "evidences": [{ "field": "action", "quote": "原拟行腹腔镜探查取消", "sourceSection": "手术经过", "evidenceRole": "PlannedOnly", "anchorBefore": null, "anchorAfter": null }] }
          ],
          "relations": [{ "fromDraftId": "op-0001", "toDraftId": "op-0002", "relationType": "SupersededBy", "confidence": 0.95 }]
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
