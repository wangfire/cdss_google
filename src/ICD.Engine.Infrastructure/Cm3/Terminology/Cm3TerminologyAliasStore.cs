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

    /// <summary>从嵌入式已审核 V1 词证注册表构建默认只读存储。</summary>
    public static Cm3TerminologyAliasStore CreateFromEmbeddedV1()
    {
        var embedded = Cm3TerminologyAliasRegistry.Embedded;
        if (embedded.ActiveRule is not { } rule)
            return new Cm3TerminologyAliasStore("disabled", Array.Empty<Cm3TerminologyEntry>(), isActive: false);

        var entry = new Cm3TerminologyEntry(
            Id: rule.Id,
            Version: rule.Version,
            Alias: rule.Alias,
            Canonical: rule.Canonical,
            English: rule.English,
            RuleKind: rule.RuleKind,
            ProvenancePublisher: rule.Provenance.Publisher,
            ProvenanceRecordId: rule.Provenance.RecordId,
            ProvenanceVersion: rule.Provenance.Version);

        return new Cm3TerminologyAliasStore(embedded.RegistryVersion ?? "1.0.0", [entry], isActive: true);
    }
}
