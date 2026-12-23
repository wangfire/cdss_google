namespace ICD.Engine.Application.Models;

public static class IndexExpression
{
    // 通用词素，不保存任何完整诊断或编码。仅允许词尾替换，避免改写词内同形字。
    private static readonly (string From, string To)[] Endings =
    [
        ("受压", "压迫"), ("瘘管", "瘘"), ("瘫", "瘫痪"), ("型药物瘾", "瘾"),
        ("颤动", "纤颤")
    ];

    private static readonly string[] Qualifiers = ["急性", "慢性", "永久性", "新诊断", "重度", "完全性"];

    // 仅在完整名称召回失败时派生检索词，保留原始文本及解析实体供后续审核。
    public static string SearchForm(string value)
    {
        foreach (var prefix in Qualifiers)
            if (value.Length > prefix.Length + 1 && value.StartsWith(prefix, StringComparison.Ordinal))
                value = value[prefix.Length..];
        if (value.Length > 3 && value.EndsWith("重症", StringComparison.Ordinal))
            value = value[..^2];
        if (value.StartsWith("弛缓性", StringComparison.Ordinal))
            value = "松弛性" + value[3..];
        foreach (var (from, to) in Endings)
            if (value.Length > from.Length && value.EndsWith(from, StringComparison.Ordinal))
                return value[..^from.Length] + to;
        return value;
    }

    // 保留括号内容。只有显式并列表达才合并连词，避免破坏普通词中的“和”。
    public static string Normalize(string text)
    {
        var value = text.Replace("综合症", "综合征").Replace("驰缓", "弛缓").Replace('粘', '黏').Replace('癎', '痫')
            .Replace("（", "").Replace("）", "").Replace("(", "").Replace(")", "");
        return value.Contains('、') ? value.Replace("、", "").Replace("和", "") : value;
    }
}
