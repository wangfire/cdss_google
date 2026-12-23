using System.Collections.Frozen;
using System.Collections.Immutable;

namespace ICD.Engine.Application.Services;

/// <summary>
/// 解剖部位标准上位隶属关系表（Part-Of 多级层级 + 通用构词推演）。
/// 仅在当前主导词索引子树不存在精确子部位节点时用于受控上位回退（Exact-First, Parent-Fallback-Only），
/// 严禁替代或覆盖已有精确子部位节点。
/// </summary>
public static class AnatomicalSiteHierarchy
{
    private static readonly FrozenDictionary<string, ImmutableArray<string>> ParentSitesByChild =
        new Dictionary<string, ImmutableArray<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["声带"] = ["声门", "喉"],

            // 脊柱椎段族（有序：脊柱/脊椎优先，骨次之用于两级穿透与仅含「骨」节点的主导词树）
            ["颈椎"] = ["脊柱", "脊椎", "骨"],
            ["胸椎"] = ["脊柱", "脊椎", "骨"],
            ["腰椎"] = ["脊柱", "脊椎", "骨"],
            ["骶椎"] = ["脊柱", "脊椎", "骨"],
            ["尾椎"] = ["脊柱", "脊椎", "骨"],
            ["胸腰椎"] = ["脊柱", "脊椎", "骨"],
            ["腰骶椎"] = ["脊柱", "脊椎", "骨"],
            ["颈胸椎"] = ["脊柱", "脊椎", "骨"],
            ["脊柱"] = ["骨"],
            ["脊椎"] = ["骨"],

            // 颌骨族（存在「颌」子节点优先归入「颌」，否则回退至「骨」）
            ["下颌"] = ["颌", "骨"],
            ["下颌骨"] = ["颌", "骨"],
            ["上颌"] = ["颌", "骨"],
            ["上颌骨"] = ["颌", "骨"],

            // 肌腱族
            ["肌腱"] = ["腱", "腱鞘"],
            ["跟腱"] = ["腱", "腱鞘"],
            ["屈肌腱"] = ["腱", "腱鞘"],
            ["伸肌腱"] = ["腱", "腱鞘"],
            ["指肌腱"] = ["腱", "腱鞘"],
            ["趾肌腱"] = ["腱", "腱鞘"],
            ["股四头肌腱"] = ["腱", "腱鞘"],
            ["髌腱"] = ["腱", "腱鞘"],
            ["肱二头肌腱"] = ["腱", "腱鞘"],

            // 具体骨骼名词（若子树自身已有精确子节点如「骶骨」「骨盆」，Exact-First 会自动优先精确节点）
            ["股骨"] = ["骨"],
            ["肱骨"] = ["骨"],
            ["胫骨"] = ["骨"],
            ["腓骨"] = ["骨"],
            ["尺骨"] = ["骨"],
            ["桡骨"] = ["骨"],
            ["肋骨"] = ["骨"],
            ["胸骨"] = ["骨"],
            ["鼻骨"] = ["骨"],
            ["锁骨"] = ["骨"],
            ["肩胛骨"] = ["骨"],
            ["髌骨"] = ["骨"],
            ["耻骨"] = ["骨"],
            ["坐骨"] = ["骨"],
            ["髂骨"] = ["骨"],
            ["掌骨"] = ["骨"],
            ["指骨"] = ["骨"],
            ["跖骨"] = ["骨"],
            ["趾骨"] = ["骨"],
            ["跟骨"] = ["骨"],
            ["楔骨"] = ["骨"],
            ["颧骨"] = ["骨"],
            ["腭骨"] = ["骨"],
            ["颅骨"] = ["骨"],
            ["顶骨"] = ["骨"],
            ["额骨"] = ["骨"],
            ["颞骨"] = ["骨"],
            ["枕骨"] = ["骨"],
            ["蝶骨"] = ["骨"],
            ["筛骨"] = ["骨"],
            ["泪骨"] = ["骨"],
            ["犁骨"] = ["骨"],
            ["舌骨"] = ["骨"],
            ["腕骨"] = ["骨"],
            ["跗骨"] = ["骨"],
            ["距骨"] = ["骨"],
            ["舟骨"] = ["骨"],
            ["骰骨"] = ["骨"],
            ["月骨"] = ["骨"],
            ["三角骨"] = ["骨"],
            ["豌豆骨"] = ["骨"],
            ["大多角骨"] = ["骨"],
            ["小多角骨"] = ["骨"],
            ["头状骨"] = ["骨"],
            ["钩骨"] = ["骨"],
            ["尾骨"] = ["骨"],
            ["骶骨"] = ["骨"],
            ["骨盆"] = ["骨"],
            ["颌骨"] = ["骨"],

            // 解剖系统术语族（严格按「系统 ↔ 道/器官」隔离映射，配合 Exact-First 优先精确系统节点）
            ["泌尿生殖系统"] = ["泌尿生殖道", "泌尿生殖器官", "泌尿生殖器", "泌尿生殖系", "泌尿生殖"],
            ["泌尿生殖系"] = ["泌尿生殖系统", "泌尿生殖道", "泌尿生殖器官", "泌尿生殖器", "泌尿生殖"],
            ["生殖系统"] = ["生殖器官", "生殖道", "生殖器", "生殖系"],
            ["生殖系"] = ["生殖器官", "生殖系统", "生殖道", "生殖器"],
            ["男性生殖系统"] = ["男性生殖器官", "男性生殖器", "生殖器官", "生殖道", "生殖系"],
            ["女性生殖系统"] = ["女性生殖器官", "女性生殖器", "生殖器官", "生殖道", "生殖系"],
            ["男性生殖器官"] = ["男性生殖器", "生殖器官", "生殖道"],
            ["女性生殖器官"] = ["女性生殖器", "生殖器官", "生殖道"],
            ["泌尿系统"] = ["泌尿器官", "泌尿道", "泌尿系", "泌尿"],
            ["消化系统"] = ["消化道", "消化器官", "胃肠道"],
            ["呼吸系统"] = ["呼吸道", "呼吸器官", "呼吸"],

            // 妇科常见临床解剖部位上位映射
            ["宫腔"] = ["子宫"],
            ["附件"] = ["输卵管", "卵巢", "女性生殖器官"],
            ["盆腔"] = ["女性生殖器官", "女性生殖器", "生殖器官"],
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> KnownSystemSites = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "泌尿生殖系统", "泌尿生殖系", "生殖系统", "生殖系", "男性生殖系统", "女性生殖系统",
        "泌尿系统", "消化系统", "呼吸系统"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> GenderScopedSystemSites = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "男性生殖系统", "女性生殖系统", "男性生殖器官", "女性生殖器官"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> UrinaryOrgans = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "肾", "肾盂", "肾盏", "肾实质", "输尿管", "膀胱", "尿道"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> MaleGenitalOrgans = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "睾丸", "附睾", "前列腺", "精囊", "输精管", "精索", "阴茎", "阴囊", "包皮"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> FemaleGenitalOrgans = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "卵巢", "输卵管", "子宫", "宫腔", "附件", "子宫内膜", "子宫颈", "宫颈", "阴道", "外阴", "前庭大腺", "盆腔"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> AllGenitalOrgans = MaleGenitalOrgans
        .Concat(FemaleGenitalOrgans)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> GenitourinaryOrgans = UrinaryOrgans
        .Concat(AllGenitalOrgans)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> DigestiveOrgans = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "食管", "胃", "十二指肠", "小肠", "空肠", "回肠", "阑尾", "结肠", "直肠", "肛门", "肝", "胆囊", "胆管", "胰", "腹膜"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> RespiratoryOrgans = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "鼻", "鼻窦", "咽", "喉", "气管", "支气管", "肺", "胸膜", "纵隔"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, FrozenSet<string>> OrgansBySystem =
        new Dictionary<string, FrozenSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["泌尿系统"] = UrinaryOrgans,
            ["泌尿系"] = UrinaryOrgans,
            ["泌尿道"] = UrinaryOrgans,
            ["泌尿器官"] = UrinaryOrgans,
            ["泌尿器官或泌尿道"] = UrinaryOrgans,
            ["男性生殖系统"] = MaleGenitalOrgans,
            ["男性生殖器官"] = MaleGenitalOrgans,
            ["男性生殖器"] = MaleGenitalOrgans,
            ["女性生殖系统"] = FemaleGenitalOrgans,
            ["女性生殖器官"] = FemaleGenitalOrgans,
            ["女性生殖器"] = FemaleGenitalOrgans,
            ["生殖系统"] = AllGenitalOrgans,
            ["生殖系"] = AllGenitalOrgans,
            ["生殖器官"] = AllGenitalOrgans,
            ["生殖道"] = AllGenitalOrgans,
            ["生殖器"] = AllGenitalOrgans,
            ["泌尿生殖系统"] = GenitourinaryOrgans,
            ["泌尿生殖系"] = GenitourinaryOrgans,
            ["泌尿生殖道"] = GenitourinaryOrgans,
            ["泌尿生殖器官"] = GenitourinaryOrgans,
            ["泌尿生殖器"] = GenitourinaryOrgans,
            ["消化系统"] = DigestiveOrgans,
            ["消化道"] = DigestiveOrgans,
            ["消化器官"] = DigestiveOrgans,
            ["呼吸系统"] = RespiratoryOrgans,
            ["呼吸道"] = RespiratoryOrgans,
            ["呼吸器官"] = RespiratoryOrgans,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> SpinalSiteTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "脊柱", "脊椎", "脊", "颈椎", "胸椎", "腰椎", "骶椎", "尾椎", "胸腰椎", "腰骶椎", "颈胸椎", "骶骨", "尾骨", "椎骨", "椎体"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetParentSites(string siteToken, out ImmutableArray<string> parentSites)
    {
        if (string.IsNullOrWhiteSpace(siteToken))
        {
            parentSites = default;
            return false;
        }

        // 严格限定为明确收录的解剖部位层级字典，禁止通配后缀吞并前置修饰词（如 后天性股骨 / 颅内和椎）
        return ParentSitesByChild.TryGetValue(siteToken.Trim(), out parentSites);
    }

    public static bool IsKnownHierarchicalSite(string siteToken)
        => !string.IsNullOrWhiteSpace(siteToken) && ParentSitesByChild.ContainsKey(siteToken.Trim());

    public static bool IsSpinalSite(string siteToken)
    {
        if (string.IsNullOrWhiteSpace(siteToken))
            return false;

        var trimmed = siteToken.Trim();
        if (SpinalSiteTokens.Contains(trimmed))
            return true;

        return TryGetParentSites(trimmed, out var parents) &&
               parents.Any(p => p is "脊柱" or "脊椎");
    }

    public static bool IsKnownSystemSite(string siteToken)
        => !string.IsNullOrWhiteSpace(siteToken) && KnownSystemSites.Contains(siteToken.Trim());

    public static bool IsGenderScopedSystemSite(string siteToken)
        => !string.IsNullOrWhiteSpace(siteToken) && GenderScopedSystemSites.Contains(siteToken.Trim());

    public static bool IsRespiratoryOrgan(string siteToken)
        => !string.IsNullOrWhiteSpace(siteToken) && RespiratoryOrgans.Contains(siteToken.Trim());

    public static bool IsGenitourinaryOrgan(string siteToken)
        => !string.IsNullOrWhiteSpace(siteToken) && GenitourinaryOrgans.Contains(siteToken.Trim());

    public static bool IsDigestiveOrgan(string siteToken)
        => !string.IsNullOrWhiteSpace(siteToken) && DigestiveOrgans.Contains(siteToken.Trim());

    public static string? TryInferGenitalGender(string siteToken)
    {
        if (string.IsNullOrWhiteSpace(siteToken))
            return null;
        var trimmed = siteToken.Trim();
        if (MaleGenitalOrgans.Contains(trimmed))
            return "男";
        if (FemaleGenitalOrgans.Contains(trimmed))
            return "女";
        return null;
    }

    public static bool IsOrganUnderSystem(string organToken, string systemToken)
    {
        if (string.IsNullOrWhiteSpace(organToken) || string.IsNullOrWhiteSpace(systemToken))
            return false;

        var normOrgan = organToken.Trim();
        var normSystem = systemToken.Trim();
        if (string.Equals(normOrgan, normSystem, StringComparison.OrdinalIgnoreCase))
            return false;

        if (OrgansBySystem.TryGetValue(normSystem, out var organs))
            return organs.Contains(normOrgan);

        foreach (var kv in OrgansBySystem)
        {
            if (normSystem.Contains(kv.Key, StringComparison.OrdinalIgnoreCase) && kv.Value.Contains(normOrgan))
                return true;
        }

        return false;
    }
}
