using System.Text.RegularExpressions;

namespace ICD.Engine.Parsing.Cm3;

public sealed record Cm3BodyExtraction(Cm3BodyEvidence[] Items, string Status);

public sealed record Cm3BodyEvidence(string Text, int Start, int Length, string State, string Role);

/// <summary>Extracts literal evidence within a bounded operative body, not confirmed independent procedures or codes.</summary>
public static class Cm3BodyEvidenceExtractor
{
    private const string Space = @"[ \t\u3000]*";
    private const string Number = @"(?:[（(][一二三四五六七八九十0-9０-９]{1,3}[）)](?:[、.．])?|[一二三四五六七八九十0-9０-９]{1,3}[、.．)）]|[①-⑳])";
    private const string Prefix = Space + "(?:" + Number + Space + "){0,2}";
    private const string Header = @"手术(?:操作)?(?:经过|步骤|程序|过程)|操作(?:经过|步骤|过程|程序)";
    private const string Protected = @"患者(?:姓名|信息)|姓名|性别|年龄|住院号|病历号|身份证号|联系方式|联系电话|"
        + @"手术名称(?:及方式)?|手术方式|术式|术前(?:诊断|医嘱)|术后(?:诊断|医嘱|处理)|术中诊断|"
        + @"主刀(?:医师)?|术者(?:签名|签字)?|手术者|手术医师|助手|手术人员|麻醉(?:师|医师|方式)|医师签名|签名|签字|记录人|"
        + @"手术(?:评价|评估|小结|总结|时间|日期|结束时间)|病理(?:报告|结果)|第二(?:场(?:次)?|次手术(?:记录)?)|另一次手术(?:记录)?";
    private const string Potential = "PotentialProcedure";
    private const string Auxiliary = "AuxiliaryStep";
    private const string Context = "Context";
    private const string Performed = "PerformedEvidence";

    private static readonly Regex BodyHeader = Rule("^" + Prefix + "(?:" + Header + ")" + Space + @"(?:[:：]|(?=\r?$))");
    private const string Boundary = @"(?:\G|^|(?<=[。，；;,！？!?]))";
    private const string FieldTail = @"(?:[:：]|(?=\r?$))";
    private static readonly Regex CourseHeader = Rule("^" + Prefix + "经过" + Space + FieldTail);
    private static readonly Regex SectionEnd = Rule(Boundary + Prefix + "(?:(?<gross>大体(?:病理|所见))|" + Protected + ")" + Space + FieldTail);
    private static readonly Regex HardBoundary = Rule(Boundary + Prefix + "(?:" + Protected + ")" + Space + FieldTail);
    private static readonly Regex Title = Rule("^" + Prefix + @"(?:手术名称(?:及方式)?|手术方式|术式)" + Space + @"[:：]" + Space + @"(?<name>[^\r\n]{1,300})");
    private static readonly Regex FirstNumber = Rule("^" + Space + @"(?:[1１一][、.．)）]|[（(][1１一][）)]|①)" + Space + @"(?<step>[^\r\n]+)");
    private static readonly Regex SecondNumber = Rule("^" + Space + @"(?:[2２二][、.．)）]|[（(][2２二][）)]|②)" + Space + @"(?<step>[^\r\n]+)");
    private static readonly Regex StepPrefix = Rule("^" + Prefix);
    private static readonly Regex Subheading = Rule("^(?:" + Header + @"|腹腔镜手术|开放手术|伤口处理|切口)" + Space + @"(?:[:：]|$)");
    private static readonly Regex Setup = Rule(@"^(?:(?:全身|局部|局麻|全麻|常规|按常规|麻醉)[^；。！？]{0,32})?(?:麻醉(?:成功|满意|后)|消毒|铺(?:巾|无菌)|摆放体位|无菌铺)");
    private static readonly Regex Sensitive = Rule(@"签名|签字|身份证|病历号|住院号|联系方式|联系电话|家庭住址|(?:姓名|患者信息|家属姓名)" + Space + @"[:：]");
    private static readonly Regex KnownNameTail = Rule(@"(?:手术|术)(?:[+＋/、与和].{1,80}|皮肤)?$");
    private static readonly Regex StatementPrefix = Rule(@"^(?:(?:经[^，,。；;]{1,30}后)?(?:行|施行|实施|予行|予以|拟行|实施了|进行))" + Space);
    private static readonly Regex Present = Rule(@"^(?:实际(?:上)?|现(?:予|行)|已(?:行|完成|施行|切除|置入)|术中(?:予|行)|遂|随即|随后|接着|另行|改行|再次)");
    private static readonly Regex Continuing = Rule(@"^(?:并(?:行|予|未|非)?|以及|及|或|且|也|亦)");
    private const string ActionAfterDenial = @"行|施行|实施|进行|做|切除|清除|清扫|置入|放置|引流|修补|缝合|拔除|切开|松解|取出|吻合|切断|探查|检查|输血|穿入";
    private const string DenialStart = @"(?:未|不(?:需(?:要)?|能)?|没有|无法|无需|否认)(?:曾|能|予以|予|再|实际|继续|完整|全部|彻底|进一步){0,2}";
    private static readonly Regex Negated = Rule(DenialStart + Space + "(?:" + ActionAfterDenial + @")|^(?:取消|拒绝施行)");
    private static readonly Regex DenialPrefix = Rule("^(?:(?:并|也|亦|仍|实际|术中|本次)" + Space + "){0,2}" + DenialStart + @"(?:施行|实施|进行|行|做)?" + Space);
    private static readonly Regex Planned = Rule(@"^(?:(?:并|也|仍|术中|术后|术前)" + Space + @"){0,2}(?:拟(?:行|予|切除|置入)|计划(?!外)|打算|必要时|酌情|建议|考虑|待进一步|若[^，,。；;]{0,30}(?:则|考虑))"
        + @"|拟行|计划(?:行|予)|决定行|建议(?:行|予|中止|终止|停止)|考虑(?:行|予)");
    private static readonly Regex CallingOff = Rule(@"(?:中止|终止|停止)(?:(?:本次|本台|进一步)的?)?手术");
    private static readonly Regex Historical = Rule(@"^(?:既往|曾(?:行|做过|接受)|原手术|旧手术|过去曾)|手术史|吻合(?:处|口)(?:缝线(?:松动|脱落)|组织坏死)");
    private static readonly Regex Observation = Rule(@"^(?:术中(?:所见|见|仅见)|镜下见|(?:腔镜|探查|检查)见|潜在|见|可见|未见|显示|所见|无(?:明显|活动性|渗血)|体位|[一二三四五六七八九十0-9]*期)|无活动性出血$|[开伞]口(?:清晰)?可见$");
    private static readonly Regex Doubt = Rule(@"(?:(?:同意|拟同意)予|待核|未能确认|不能确认|不详|表述不清|(?:计划外)?中止手术|终止手术|停止手术|改行[^，,。；;]{1,40}术$)");
    private static readonly Regex Direct = Rule(@"切除(?!术|后|的|标本|范围|计划)|切断|切下|清除|吸除|摘除|修补|修复|重建|成[形型]|剥脱|吻合|复位|"
        + @"松解|清创|清扫|分(?:粘|离粘连)|剥离粘连|(?:修剪|剪除)(?:坏死|失活)[^，,。；;]{0,14}(?:组织|肌腱)|活检|取(?:样|材|石|异物|出)|置入|放置|留置|植入|拔除|钻入|转入|"
        + @"取出|栓塞|消融|移植|置换|扩张|通液|[排抽]出[^，,。；;]{0,10}(?:瘀血|血块|积液)|"
        + @"检查(?:宫腔|子宫底|子宫角|肠腔|膀胱腔)|探查(?:左|右|双)?[^，,。；;]{0,10}(?:神经|血管)|"
        + @"(?:螺钉|钢板|接骨板)[^，,。；;]{0,10}固定|缝合(?:断裂|损伤)?[^，,。；;]{0,8}(?:韧带|肌腱|血管)");
    private static readonly Regex Routine = Rule(@"麻醉|消毒|铺巾|铺无菌|调整体位|取[^，,。；;]{0,6}卧位|"
        + @"切开(?:皮肤|皮下|筋膜|切口|颈白线)|逐层切开|[^，,。；;]{0,8}作.{0,10}切口|"
        + @"气腹|(?:置入|放入|插入)[^，,。；;]{0,10}(?:腹腔镜|镜体|套管|戳卡|分离钳)|镜体退出|退出(?:腹腔镜|镜体)|退出镜体|穿刺|穿入|骨瓣(?:复位|固定)|挤压血肿|"
        + @"显露|暴露|钝性分离|分离(?:皮瓣|肌群)|冲洗|止血|闭合夹|结扎|检查创面|清点(?:器械|敷料)|包扎|"
        + @"(?:逐层|美容|皮内)?缝合(?:筋膜|皮下|皮肤|延长术口|术口|切口|穿刺孔)|关闭(?:切口|皮肤)|"
        + @"引流(?:纱条|乳胶片)|(?:引流管|纱条)[^，,。；;]{0,8}固定|(?:置|放)[^，,。；;]{0,12}(?:引流|乳胶片)|"
        + @"(?:取出|送|送检)[^，,。；;]{0,12}(?:标本|病理|套管|镜子)|送快速病检|暂(?:时|用)|临时|定位针|[CcＣ]臂");
    private static readonly Regex MoreThanRoutine = Rule(@"(?:脓腔|血肿腔|腔内)[^，,。；;]{0,30}(?:置|放|留)[^，,。；;]{0,16}(?:引流管|导管)|"
        + @"修补|修复|重建|成[形型]|切除(?!术|后|的|标本|范围)|清除|清扫|松解|(?:永久|留置)[^，,。；;]{0,16}固定|"
        + @"(?:螺钉|钢板)[^，,。；;]{0,10}固定|缝合[^，,。；;]{0,8}(?:韧带|肌腱|血管)");
    private static readonly Regex DeviceIn = Rule(@"(?:置入|插入|钻入|转入|打入|穿入|置放|以|用).{0,18}(?:克氏针|导针|定位针|钢针)");
    private static readonly Regex DeviceOut = Rule(@"(?:拔除|拔出|取出|移除).{0,12}(?:克氏针|导针|定位针|钢针)");
    private static readonly string[] TemporaryDeviceNames = ["克氏针", "导针", "定位针", "钢针"];

    public static Cm3BodyExtraction Extract(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new([], "NoStructuredBody");

        var heading = BodyHeader.Match(text);
        if (!heading.Success)
        {
            var shortHeader = CourseHeader.Match(text);
            if (shortHeader.Success && Title.Matches(text).Any(title => title.Index < shortHeader.Index))
                heading = shortHeader;
        }

        var start = heading.Success ? heading.Index + heading.Length : FindNumberedBody(text);
        if (start < 0)
            return new([], "NoStructuredBody");

        var titles = Title.Matches(text).Where(m => m.Index < start).Select(m => Key(m.Groups["name"].Value)).ToArray();
        var items = new List<Cm3BodyEvidence>();
        while (start < text.Length)
        {
            var stop = SectionEnd.Match(text, start);
            ReadBody(text, start, stop.Success ? stop.Index : text.Length, titles, items);

            // A gross-findings subsection cannot supply performed procedures. A later explicit steps
            // header may reopen the operative body, but never across a signature, evaluation or new session.
            if (!stop.Success || !stop.Groups["gross"].Success) break;
            var after = stop.Index + stop.Length;
            var next = BodyHeader.Match(text, after);
            var fence = HardBoundary.Match(text, after);
            if (!next.Success || fence.Success && fence.Index < next.Index) break;
            start = next.Index + next.Length;
        }

        if (items.Count == 0)
            return new([], "NoEvidence");
        var actual = items.Where(i => i.State == Performed && i.Role == Potential)
            .Select(i => Key(i.Text)).ToHashSet(StringComparer.Ordinal);
        var contradictory = items.Any(i => i.State == "Negated" && actual.Contains(Key(DenialPrefix.Replace(i.Text, "", 1))));
        return new(items.ToArray(), items.Any(i => i.State == "Uncertain") || contradictory ? "ReviewRequired" : "EvidenceExtracted");
    }

    private static void ReadBody(string text, int start, int end, string[] titles, List<Cm3BodyEvidence> items)
    {
        int sentenceStart = items.Count, begin = start, parentheses = 0;
        string? inherited = null;

        for (int i = start; i <= end; i++)
        {
            var c = i == end ? '\n' : text[i];
            if (c is '(' or '（' or '[' or '【') parentheses++;
            if ((c is ')' or '）' or ']' or '】') && parentheses > 0) parentheses--;
            var hard = c is '\n' or '\r' or '。' or '！' or '？' or '!' or '?';
            var soft = parentheses == 0 && c is ',' or '，' or '；' or ';';
            if (!hard && !soft) continue;

            var item = ReadPiece(text, begin, i, titles, inherited);
            if (item is not null) items.Add(item);
            inherited = c is ',' or '，' ? item?.State ?? inherited : null;
            if (hard)
            {
                MarkTemporaryPairs(items, sentenceStart);
                sentenceStart = items.Count;
                parentheses = 0;
            }
            begin = i + 1;
        }
    }

    private static int FindNumberedBody(string text)
    {
        foreach (Match first in FirstNumber.Matches(text))
        {
            if (!Title.Matches(text).Any(t => t.Index < first.Index) || !Setup.IsMatch(first.Groups["step"].Value)) continue;
            var next = SecondNumber.Match(text, first.Index + first.Length);
            if (!next.Success || !string.IsNullOrWhiteSpace(text[(first.Index + first.Length)..next.Index])) continue;
            var step = next.Groups["step"].Value;
            if (Direct.IsMatch(step) || Routine.IsMatch(step)) return first.Index;
        }
        return -1;
    }

    private static Cm3BodyEvidence? ReadPiece(string source, int start, int end, string[] titles, string? inherited)
    {
        while (start < end && char.IsWhiteSpace(source[start])) start++;
        while (end > start && char.IsWhiteSpace(source[end - 1])) end--;
        if (start == end) return null;
        var raw = source[start..end];
        var prefix = StepPrefix.Match(raw).Length;
        start += prefix;
        raw = source[start..end];
        var subheading = Subheading.Match(raw).Length;
        start += subheading;
        while (start < end && char.IsWhiteSpace(source[start])) start++;
        raw = source[start..end];
        if (!raw.Any(char.IsLetter) || Sensitive.IsMatch(raw)) return null;

        var direct = Direct.IsMatch(raw);
        var routine = Routine.IsMatch(raw);
        var named = KnownNameTail.IsMatch(raw);
        var role = (direct || named) && (!routine || MoreThanRoutine.IsMatch(raw)) ? Potential : routine ? Auxiliary : Context;
        Cm3BodyEvidence Found(string state, string evidenceRole) => new(raw, start, end - start, state, evidenceRole);

        var denial = Negated.Match(raw);
        var plan = Planned.Match(raw);
        var callingOff = CallingOff.IsMatch(raw);
        if (plan.Success && (!denial.Success || plan.Index < denial.Index))
            return Found("Planned", callingOff ? Context : role);
        if (denial.Success) return Found("Negated", role);
        if (Historical.IsMatch(raw)) return Found("History", Context);
        if (Observation.IsMatch(raw)) return Found("Observation", Context);
        if (callingOff) return Found("Uncertain", Context);
        if (Doubt.IsMatch(raw)) return Found("Uncertain", role);

        if (IsTitleEcho(raw, titles) || named && !direct && !routine)
            return Found("Uncertain", Potential);

        if ((direct || routine) && inherited is ("Negated" or "Planned" or "History" or "Uncertain") && !Present.IsMatch(raw))
            return Found(Continuing.IsMatch(raw) && inherited != "History" ? inherited : "Uncertain", role);

        return direct || routine ? Found(Performed, role) : Found("Uncertain", Context);
    }

    private static bool IsTitleEcho(string text, string[] titles)
    {
        var key = Key(StatementPrefix.Replace(text, "", 1));
        if (titles.Contains(key, StringComparer.Ordinal)) return true;
        // A title repeated after a generic “行” remains a label, not a separately described action.
        return titles.Any(title => key.EndsWith("行" + title, StringComparison.Ordinal));
    }

    private static void MarkTemporaryPairs(List<Cm3BodyEvidence> items, int start)
    {
        foreach (var device in TemporaryDeviceNames)
        {
            int placement = -1;
            for (int i = start; i < items.Count; i++)
            {
                var item = items[i];
                if (item.State != Performed || !item.Text.Contains(device, StringComparison.Ordinal)) continue;
                if (DeviceOut.IsMatch(item.Text) && placement >= 0)
                {
                    items[placement] = items[placement] with { Role = Auxiliary };
                    items[i] = item with { Role = Auxiliary };
                    placement = -1;
                }
                else if (DeviceIn.IsMatch(item.Text))
                    placement = i;
            }
        }
    }

    private static string Key(string text)
        => new(text.Where(c => !char.IsWhiteSpace(c) && c is not ('。' or '；' or ';')).ToArray());

    private static Regex Rule(string pattern) => new(pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline);
}
