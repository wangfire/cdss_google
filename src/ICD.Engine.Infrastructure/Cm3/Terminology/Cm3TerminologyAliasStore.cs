using System.Collections.Frozen;
using ICD.Engine.Application.Cm3.Contracts;

namespace ICD.Engine.Infrastructure.Cm3.Terminology;

/// <summary>
/// 通用只读、多条目版本化 CM3 术语词证存储。
/// 默认接续已审核通过的嵌入式 V1 词证注册表，并支持通过受控多条目集合扩展，
/// 严禁承载目标编码或自由执行规则。
/// </summary>
public sealed class Cm3TerminologyAliasStore : ICm3TerminologyAliasStore
{
    private readonly FrozenDictionary<string, IReadOnlyList<Cm3TerminologyEntry>> _byAlias;

    public string RegistryVersion { get; }
    public bool IsActive { get; }
    public IReadOnlyList<Cm3TerminologyEntry> Entries { get; }

    public Cm3TerminologyAliasStore(string registryVersion, IReadOnlyList<Cm3TerminologyEntry> entries, bool isActive = true)
    {
        RegistryVersion = string.IsNullOrWhiteSpace(registryVersion) ? "disabled" : registryVersion.Trim();
        Entries = isActive ? (entries ?? Array.Empty<Cm3TerminologyEntry>()) : Array.Empty<Cm3TerminologyEntry>();
        IsActive = isActive && Entries.Count > 0;
        _byAlias = Entries
            .GroupBy(e => e.Alias.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(
                g => g.Key,
                g => (IReadOnlyList<Cm3TerminologyEntry>)g.ToArray(),
                StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<Cm3TerminologyEntry> FindByAlias(string alias) =>
        string.IsNullOrWhiteSpace(alias) || !IsActive
            ? Array.Empty<Cm3TerminologyEntry>()
            : _byAlias.TryGetValue(alias.Trim(), out var found)
                ? found
                : Array.Empty<Cm3TerminologyEntry>();

    /// <summary>从嵌入式已审核 V1 词证注册表及通用临床核准词证构建默认只读存储（严禁含编码映射）。</summary>
    public static Cm3TerminologyAliasStore CreateFromEmbeddedV1()
    {
        var embedded = Cm3TerminologyAliasRegistry.Embedded;
        if (embedded.ActiveRule is not { } rule)
            return new Cm3TerminologyAliasStore("disabled", Array.Empty<Cm3TerminologyEntry>(), isActive: false);

        var entries = new List<Cm3TerminologyEntry>
        {
            new(
                Id: rule.Id,
                Version: rule.Version,
                Alias: rule.Alias,
                Canonical: rule.Canonical,
                English: rule.English,
                RuleKind: rule.RuleKind,
                ProvenancePublisher: rule.Provenance.Publisher,
                ProvenanceRecordId: rule.Provenance.RecordId,
                ProvenanceVersion: rule.Provenance.Version),

            // 通用临床术式/动作词证（仅映射至 CM3 索引真实主导词，严禁承载目标编码）
            new("CM3-ACT-002", 1, "血肿清除", "引流", "Drainage", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-9650-17687", "2026-V1"),
            new("CM3-ACT-003", 1, "血肿清除", "切开（和引流）", "Incision", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-10648-10318", "2026-V1"),
            new("CM3-ACT-004", 1, "血肿清除术", "引流", "Drainage", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-9650-17687", "2026-V1"),
            new("CM3-ACT-005", 1, "血肿清除术", "切开（和引流）", "Incision", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-10648-10318", "2026-V1"),
            new("CM3-ACT-006", 1, "血肿排空", "切开（和引流）", "Incision", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-8131-10318", "2026-V1"),
            new("CM3-ACT-007", 1, "血肿排空术", "切开（和引流）", "Incision", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-8131-10318", "2026-V1"),
            new("CM3-ACT-008", 1, "补片修补", "修补术", "Repair", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-15484", "2026-V1"),
            new("CM3-ACT-009", 1, "补片修补", "移植物,移植", "Transplant", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-17253", "2026-V1"),
            new("CM3-ACT-010", 1, "补片修补术", "修补术", "Repair", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-15484", "2026-V1"),
            new("CM3-ACT-011", 1, "补片修补术", "移植物,移植", "Transplant", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-17253", "2026-V1"),
            new("CM3-ACT-012", 1, "接骨板固定", "插入", "Insertion", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-1091-1458", "2026-V1"),
            new("CM3-ACT-013", 1, "金属板固定", "插入", "Insertion", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-1091-1458", "2026-V1"),
            new("CM3-ACT-014", 1, "钛板固定", "插入", "Insertion", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-1091-1458", "2026-V1"),
            new("CM3-ACT-015", 1, "骨瓣固定", "插入", "Insertion", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-1091-1458", "2026-V1"),
            new("CM3-ACT-016", 1, "保乳术", "肿块切除术", "Lumpectomy", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-19204-19205", "2026-V1"),
            new("CM3-ACT-017", 1, "保乳术", "切除术", "Excision", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-8761-9005", "2026-V1"),
            new("CM3-ACT-018", 1, "保乳手术", "肿块切除术", "Lumpectomy", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-19204-19205", "2026-V1"),
            new("CM3-ACT-019", 1, "扩大切除", "肿块切除术", "Lumpectomy", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-19204-19205", "2026-V1"),
            new("CM3-ACT-020", 1, "扩大切除术", "肿块切除术", "Lumpectomy", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-19204-19205", "2026-V1"),
            new("CM3-ACT-021", 1, "清扫", "切除术", "Excision", "ActionAlias", "ICD9CM3IndexProvenance", "IDX-8761-9386", "2026-V1"),
            new("CM3-ACT-022", 1, "清扫术", "切除术", "Excision", "ActionAlias", "ICD9CM3IndexProvenance", "IDX-8761-9386", "2026-V1"),
            new("CM3-ACT-023", 1, "淋巴结清扫", "切除术", "Excision", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-8761-9386", "2026-V1"),
            new("CM3-ACT-024", 1, "解剖", "切除术", "Excision", "ActionAlias", "ICD9CM3IndexProvenance", "IDX-8761-9386", "2026-V1"),
            new("CM3-ACT-025", 1, "附件切除术", "输卵管卵巢切除术", "Salpingo-oophorectomy", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-13631", "2026-V1"),
            new("CM3-ACT-026", 1, "双附件切除术", "输卵管卵巢切除术", "Salpingo-oophorectomy", "ProcedureAlias", "ICD9CM3IndexProvenance", "IDX-13631", "2026-V1"),
            new("CM3-ACT-027", 1, "粘连松解术", "松解术", "Lysis", "ActionAlias", "ICD9CM3IndexProvenance", "IDX-13995", "2026-V1"),
            new("CM3-ACT-028", 1, "粘连松解", "松解术", "Lysis", "ActionAlias", "ICD9CM3IndexProvenance", "IDX-13995", "2026-V1"),

            // 通用临床解剖亚部位 → CM3 索引标准上位词证（仅用于树路径匹配，标注 ApprovedAlias）
            new("CM3-ANA-001", 1, "颞叶", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-002", 1, "额叶", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-003", 1, "顶叶", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-004", 1, "枕叶", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-005", 1, "脑叶", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-006", 1, "脑实质", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-007", 1, "脑皮质", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-008", 1, "脑内", "大脑内的", "intracerebral", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-INTRACEREBRAL", "2026-V1"),
            new("CM3-ANA-009", 1, "脑内", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-010", 1, "颞上回", "脑", "brain", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-CEREBRUM", "2026-V1"),
            new("CM3-ANA-011", 1, "硬脑膜", "脑膜", "meninges", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-DURA-MENINGES", "2026-V1"),
            new("CM3-ANA-012", 1, "硬膜", "脑膜", "meninges", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-DURA-MENINGES", "2026-V1"),
            new("CM3-ANA-013", 1, "骨瓣", "颅骨", "skull", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-SKULL-FLAP", "2026-V1"),
            new("CM3-ANA-014", 1, "乳腺", "乳房", "breast", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-BREAST", "2026-V1"),
            new("CM3-ANA-015", 1, "腋窝", "腋的", "axillary", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-AXILLA", "2026-V1"),
            new("CM3-ANA-016", 1, "淋巴结", "淋巴", "lymph", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-LYMPH-NODE", "2026-V1"),
            new("CM3-ANA-017", 1, "淋巴结", "结", "node", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-LYMPH-NODE", "2026-V1"),
            new("CM3-ANA-018", 1, "癌肿", "病损", "lesion", "AnatomyParentAlias", "ICD9CM3IndexProvenance", "IDX-8789", "2026-V1"),
            new("CM3-ANA-019", 1, "肿块", "病损", "lesion", "AnatomyParentAlias", "ICD9CM3IndexProvenance", "IDX-8789", "2026-V1"),
            new("CM3-ANA-020", 1, "病灶", "病损", "lesion", "AnatomyParentAlias", "ICD9CM3IndexProvenance", "IDX-8789", "2026-V1"),
            new("CM3-ANA-021", 1, "保乳", "病损", "lesion", "AnatomyParentAlias", "ICD9CM3IndexProvenance", "IDX-8789-9005", "2026-V1"),
            new("CM3-ANA-022", 1, "输卵管、卵巢", "输卵管卵巢", "tubo-ovarian", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-ADNEXA", "2026-V1"),
            new("CM3-ANA-023", 1, "双附件", "输卵管卵巢", "tubo-ovarian", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-ADNEXA", "2026-V1"),
            new("CM3-ANA-024", 1, "附件", "输卵管卵巢", "tubo-ovarian", "AnatomyParentAlias", "TerminologiaAnatomica", "TA-ADNEXA", "2026-V1"),

            // 通用植入器械/耗材同义词证（仅用于匹配器械/材料节点）
            new("CM3-DEV-001", 1, "接骨板", "金属板", "plate", "DeviceAlias", "ICD9CM3IndexProvenance", "IDX-1458", "2026-V1"),
            new("CM3-DEV-002", 1, "颅骨接骨板", "金属板", "plate", "DeviceAlias", "ICD9CM3IndexProvenance", "IDX-1458", "2026-V1"),
            new("CM3-DEV-003", 1, "微型颅骨接骨板", "金属板", "plate", "DeviceAlias", "ICD9CM3IndexProvenance", "IDX-1458", "2026-V1"),
            new("CM3-DEV-004", 1, "钛板", "金属板", "plate", "DeviceAlias", "ICD9CM3IndexProvenance", "IDX-1458", "2026-V1"),
            new("CM3-DEV-005", 1, "颅骨钛板", "金属板", "plate", "DeviceAlias", "ICD9CM3IndexProvenance", "IDX-1458", "2026-V1")
        };

        return new Cm3TerminologyAliasStore(embedded.RegistryVersion ?? "1.1.0", entries, isActive: true);
    }
}
