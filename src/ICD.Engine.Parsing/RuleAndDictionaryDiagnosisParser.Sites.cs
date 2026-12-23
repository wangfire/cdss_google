using System.Collections.Frozen;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Parsing;

public sealed partial class RuleAndDictionaryDiagnosisParser
{
    // 解剖名词补充表只保存部位，不包含疾病、诊断编码或评测行号。
    private static readonly FrozenSet<string> SiteTerms = AnatomicalSiteKeywords
        .Where(x => x.Length > 1)
        .Concat(("脑桥 脑沟 髓鞘 下睑 上睑 眼睑 结膜 角膜 角巩缘 虹膜 视盘 双眼 左眼 右眼 眼眶 玻璃体 晶状体皮质 晶状体 " +
            "耳郭 耳廓 鼓室 颌下 前庭沟 翼沟 牙列 前牙 后牙 乳牙 恒牙 舌根部 舌根 牙根 牙冠 腭弓 喉肌 " +
            "二尖瓣 三尖瓣 房室瓣 心室肌 心脏传导系统 窦房结 房室结 心室 心房 心脏 腱索 静脉 动脉 " +
            "肺泡 壁层肺泡 阑尾 肛门 门脉 门静脉 胆道 胆囊 会阴 尿路 尿道口 处女膜 肾盏 精索 附睾 阴茎 女阴 宫腔 " +
            "爪甲 睫毛 肩胛 椎管 茎突 翼钩 躯干 上肢 下肢 手部 足部 小腿 大腿 上臂 前臂 腘窝 胸腔 鼻梁 " +
            "牙龈 牙槽突 鼻中隔 咽鼓管 颈部 舌尖 舌体 脑干 脑回 肾盂 肾上腺 动静脉 下腔静脉 上腔静脉 子宫内膜 肠系膜静脉 " +
            "(足母)趾 (手母)指 前房角 胫后肌腱 周围神经系统 中枢神经系统 生殖器 肝门静脉 肾静脉 腹壁 腹腔 腹部 " +
            "眶隔 迷走神经 腓浅神经 腓深神经 足底内侧神经 足底外侧神经 面神经 脊髓 角膜内皮 晶状体囊膜 视网膜血管 " +
            "耳前 耳后 肺血管 心血管 髂静脉 腔静脉 左上腔静脉 右上腔静脉 左脐静脉 右脐静脉 左房 右房 左心室 右心室 " +
            "食管黏膜 肛门括约肌 结肠脂肪垂 外生殖器 颊部 颏部 阴囊 髓部 肾盂输尿管连接部 前尿道 后尿道 跟距骨 " +
            "颈椎横突 胸椎横突 腰椎横突 肌肉骨骼系统")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .ToFrozenSet(StringComparer.Ordinal);

    public DiagnosisParseResult EnrichMentions(DiagnosisParseResult result)
    {
        // 仅扩展对外返回的实体，不改动策略使用的原始解析和置信度。
        if (result.NormalizedText.Length is < 2 or > 32 || result.DiseaseCategoryHint == "ContextOnly" ||
            result.Entities.Any(e => e.Status != ClinicalAssertionStatus.PresentPositive ||
                e.Dimension is not ("AnatomicalSite" or "NeonatalContext" or "Severity" or "Laterality" or "TemporalCourse")))
            return result;
        var entities = result.Entities.ToList();
        RecoverSiteMentions(result.NormalizedText, entities);
        return result with { Entities = entities };
    }

    private static void RecoverSiteMentions(string text, List<ParsedEntity> entities)
    {
        if (text.Contains('无') || text.Contains("否认", StringComparison.Ordinal) ||
            text.Contains("不伴", StringComparison.Ordinal) || text.Contains("未见", StringComparison.Ordinal)) return;
        for (var pos = 0; pos < text.Length; pos++)
        {
            // 先识别完整器械名，避免将器械内部的器官字当作病变部位。
            var rest = text.AsSpan(pos);
            var device = rest.StartsWith("义眼座") ? "义眼座" : rest.StartsWith("义眼") ? "义眼" :
                rest.StartsWith("眼镜") ? "眼镜" : null;
            string? term = device;
            // 附器须有相邻的器官先行词，不单独推定所属系统。
            if (rest.StartsWith("附器") && pos >= 2 && text[pos - 1] is '和' or '及' &&
                entities.Any(e => e.Dimension == "AnatomicalSite" && e.TextStart + e.TextLength == pos - 1))
                term = "附器";
            if (term == null)
            {
                for (var length = Math.Min(8, rest.Length); length >= 2; length--)
                {
                    var part = text.Substring(pos, length);
                    if (!SiteTerms.Contains(part) && !AnatomicalSiteHierarchy.IsKnownHierarchicalSite(part)) continue;
                    // 附件和纵隔也可能表示附属物或分隔结构，源性和分型词不作病变位置。
                    var suffix = rest[length..];
                    if (part == "附件" || part == "纵隔" && pos != 0 || suffix.StartsWith("源性") ||
                        suffix.StartsWith("型") || suffix.StartsWith("根型") || suffix.SequenceEqual("化") ||
                        part is "静脉" or "动脉" && suffix.StartsWith("性") ||
                        part == "血管" && text[..pos].EndsWith("新生")) break;
                    term = part;
                    break;
                }
            }
            // 并列连接词、双侧限定和节段序数可确定单字或复合部位的边界。
            if (term == null && pos >= 2 && text[pos - 1] is '和' or '及' or '、' &&
                "手足肩髋踝肘腕膝".Contains(rest[0]) &&
                entities.Any(e => e.Dimension == "AnatomicalSite" && e.TextStart + e.TextLength == pos - 1))
                term = rest[0].ToString();
            if (term == null && rest.Length > 1 && "肩髋踝肘腕膝".Contains(rest[0]) &&
                (rest[1] is '和' or '及' or '、' || rest[1..].StartsWith("足部")))
                term = rest[0].ToString();
            if (term == null && rest.Length >= 4 && rest[0] == '第' && "一二三四五六七八九".Contains(rest[1]) &&
                "颈胸腰骶".Contains(rest[2]) && rest[3] == '椎')
                term = text.Substring(pos, 4);
            if (term == null && pos > 0 && text[pos - 1] == '双' && "肾肺耳眼".Contains(rest[0]) &&
                rest.Length > 1 && rest[1] == '双') term = rest[0].ToString();
            // 单字只在短语边界补充，排除器械和复合器官中的片段。
            if (term == null && text.Length <= 8 &&
                (rest.Length == 1 && "牙舌趾鼻耳睫腿唇踵肝肾胸".Contains(rest[0]) ||
                 pos == 0 && "牙舌趾鼻耳唇咽喉颏眶腹胆肝肾胸".Contains(rest[0]) &&
                 !rest.StartsWith("胸腺") && !rest.StartsWith("腹股沟") && !rest.StartsWith("胆固醇") &&
                 !rest.StartsWith("喉镜") && !rest.StartsWith("鼻咽")))
                term = rest[0].ToString();
            // 年龄前缀后仍是短语边界。并列区域和损伤、形态后缀提供单字部位的右边界。
            if (term == null && (pos == 0 || entities.Any(e =>
                    e.Dimension == "NeonatalContext" && e.TextStart + e.TextLength == pos)) &&
                "腹胸骨脑手面".Contains(rest[0]) && rest.Length > 1 &&
                (rest[1..].StartsWith("受压") || rest[1..].StartsWith("外伤") ||
                 rest[1..].StartsWith("外露") || rest[1..].StartsWith("胀") || rest[1..].StartsWith("汗")))
                term = rest[0].ToString();
            if (term == null) continue;
            var end = pos + term.Length;
            var overlaps = entities.Where(e => e.TextStart < end && e.TextStart + e.TextLength > pos).ToArray();
            if (overlaps.Any(e => e.Dimension != "AnatomicalSite" || e.TextStart < pos ||
                e.TextStart + e.TextLength > end || e.TextLength >= term.Length)) continue;
            foreach (var prior in overlaps) entities.Remove(prior);
            var role = device == null ? "AnatomicalSite" : "Device";
            entities.Add(new ParsedEntity($"mention{pos}", role, term, term,
                (device == null ? "SITE_" : "DEVICE_") + term, ClinicalAssertionStatus.PresentPositive,
                0.85m, "explicit-mention", pos, term.Length));
            pos = end - 1;
        }
    }
}
