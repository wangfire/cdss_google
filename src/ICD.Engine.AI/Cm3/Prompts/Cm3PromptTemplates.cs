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
        1. 每个独立手术动作建立一个对象。actionRaw、targetRaw、anatomicalSite、approach、extent、sourceTitleText 均必须使用原文中文词（例如 actionRaw="切除术" 或 "活组织检查"，targetRaw="阑尾" 或 "肝"，extent="部分" 或 "楔形"，不要把入路或范围塞进 actionRaw）；actionNormalized/targetNormalized 才填标准英文核心术语（且 actionNormalized 仅填动作本身如 "Cholecystectomy"、"Biopsy"，严禁混入入路词如 "Laparoscopic" 或范围词如 "Partial"，范围词务必单独填入 extent）。同一操作标题与正文重复描述时合并为一个对象，保留全部证据。
        2. 必须准确判断 executionStatus：实际完成=Performed，部分完成=PartiallyPerformed，中止前已完成=AbortedAfterPartial，被术中改行替代的原计划术式=Superseded，明确取消/未做=NotPerformed，仅拟行=Planned，既往史=Historical，不确定=Uncertain。若术中已中转改变入路（例如由腹腔镜中转开腹），中转之后实施的所有后续操作应记录中转后的实际入路（如 "开腹"），严禁继续沿用已被放弃的原入路。
        3. 正文中明确实施、但标题未列出的独立操作必须抽取；仅标本送检不得虚构独立活检。原文未提及的属性必须填 null（严禁填 "NotSpecified"、"无" 或猜测值）。
        4. 每个操作必须在 evidences 中提供至少一条 field="action" 的证据；每条 quote 必须是 <<<RECORD>>> 原文中原封不动连续出现的逐字中文子串（严禁跨句拼接、严禁改写或加箭头）。如果 targetRaw、anatomicalSite、laterality、extent 或 approach 出现在同一句的前半句或前文，请尽量摘录包含这些属性的完整原文短句，或为该字段额外增加一条对应的逐字证据（如 field="anatomicalSite" / "approach"）。
        5. 必须严格区分手术独立性 independence，并精简忽略常规流水账，严禁将常规操作步标为 Independent：
           - 仅需为以下三类操作输出对象：① 独立主手术或独立附加手术（Independent，如阑尾切除术、胆囊切除术、独立肝活检、独立肠修补、独立腹腔脓肿置管引流；仅当无主治疗手术时，单纯诊断性探查才标 Independent）；② 需核实的边界辅助操作（AuxiliaryStep，如粘连松解、腹腔/腹膜冲洗、明显脓液引流）；③ 被术中改行/取消/拟行/既往史的术式。
           - 对于显而易见的常规流水账步骤（体位、消毒、麻醉、建立气腹、气腹针/套管针/戳卡/分离钳等器械置入与撤出、常规视野探查、分离/离断靶器官系膜、常规电凝止血、结扎残端、标本取出、检查创面无活动性出血、放气、常规逐层缝合关闭手术切口），请直接忽略不要输出对象（若存在边界疑义才输出并标 ComponentStep，且用 PartOfSameProcedure 指向主手术）。
           - 同一主手术在标题与正文（如“决定行XX术”“完成XX术”）多次提及的，必须合并为同一个操作对象，严禁重复拆成多条。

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
