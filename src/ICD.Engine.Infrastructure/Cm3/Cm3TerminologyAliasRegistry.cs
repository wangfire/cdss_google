using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ICD.Engine.Infrastructure.Cm3;

internal sealed record Cm3TerminologyProvenance(string Publisher, string RecordId, string Url, string Version,
    string ReleasedOn, string Language);

internal sealed record Cm3TerminologyLicense(string Name, string Url, string Attribution);

internal sealed record Cm3TerminologyAliasRule(string Id, int Version, string Status, string RuleKind,
    string Alias, string Canonical, string English, Cm3TerminologyProvenance Provenance, Cm3TerminologyLicense License);

/// <summary>A versioned, read-only terminology citation and approval gate, not a code map or a rule engine.</summary>
internal sealed class Cm3TerminologyAliasRegistry
{
    private const string ResourceName = "ICD.Engine.Infrastructure.Cm3.Cm3TerminologyAliasRegistry.v1.json";
    private const string SchemaVersion = "cm3-terminology-alias-registry-v1";
    private const string ApprovedRegistryVersion = "1.0.0";
    internal const string ApprovedRuleKind = "DirectRouteNeutralOrganBiopsy";
    private const int MaxBytes = 16 * 1024;

    // Exact bytes of the reviewed UTF-8, BOM-less V1 resource, including its LF line endings.
    private const string ApprovedSha256 = "5AC48CB7AEFA116851471C2CB5BD458E8ECFEC125261ADE1AD06FD627F5B7038";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Only this reviewed term pair can be active. "approved" in JSON alone is not authorization.
    // The release date is the LOINC 2.80 release date, not a publication date of the Chinese terms.
    // This is a local linguistic citation only; verify full license notice and third-party terms before distribution.
    private static readonly Cm3TerminologyAliasRule ApprovedRule = new("CM3-TERM-BIOPSY", 1, "approved",
        ApprovedRuleKind, "活检", "活组织检查", "Biopsy",
        new("Regenstrief Institute", "LP20669-5", "https://loinc.org/LP20669-5", "2.80", "2025-02-26", "zh-CN"),
        new("LOINC License", "https://loinc.org/license", "Regenstrief Institute, Inc. and the LOINC Committee"));

    private static readonly Cm3TerminologyAliasRegistry Disabled = new(null);
    private static readonly Lazy<Cm3TerminologyAliasRegistry> Shipped = new(LoadEmbedded);

    internal static Cm3TerminologyAliasRegistry Embedded => Shipped.Value;
    internal string Status => ActiveRule is null ? "Disabled" : "Active";
    internal string? RegistryVersion => ActiveRule is null ? null : ApprovedRegistryVersion;
    internal Cm3TerminologyAliasRule? ActiveRule { get; }

    private Cm3TerminologyAliasRegistry(Cm3TerminologyAliasRule? activeRule) => ActiveRule = activeRule;

    private static Cm3TerminologyAliasRegistry LoadEmbedded()
    {
        try
        {
            using var stream = typeof(Cm3TerminologyAliasRegistry).Assembly.GetManifestResourceStream(ResourceName);
            return ReadVerifiedResource(stream);
        }
        catch (Exception problem) when (IsRecoverableReadError(problem))
        {
            return Disabled;
        }
    }

    // Inspection/validation of a stream does not change the immutable active embedded release.
    internal static Cm3TerminologyAliasRegistry Read(Stream? stream) => ReadCore(stream, verifyReleasedBytes: false);

    internal static Cm3TerminologyAliasRegistry ReadVerifiedResource(Stream? stream) =>
        ReadCore(stream, verifyReleasedBytes: true);

    private static Cm3TerminologyAliasRegistry ReadCore(Stream? stream, bool verifyReleasedBytes)
    {
        try
        {
            if (stream is null || !stream.CanRead) return Disabled;
            var bytes = ReadBounded(stream);
            if (bytes is null || bytes.Length == 0) return Disabled;
            if (verifyReleasedBytes && !CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(bytes), Convert.FromHexString(ApprovedSha256)))
                return Disabled;

            _ = StrictUtf8.GetCharCount(bytes);
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 8
            });
            return ReadRegistry(json.RootElement);
        }
        catch (Exception problem) when (IsRecoverableReadError(problem))
        {
            // The caller can still run the independent ordinary CM3 review stages.
            return Disabled;
        }
    }

    private static bool IsRecoverableReadError(Exception problem) =>
        problem is IOException or UnauthorizedAccessException or NotSupportedException or
            InvalidOperationException or ArgumentException or JsonException;

    private static byte[]? ReadBounded(Stream stream)
    {
        using var bytes = new MemoryStream();
        Span<byte> buffer = stackalloc byte[1024];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            if (count < 0 || count > buffer.Length || bytes.Length + count > MaxBytes) return null;
            bytes.Write(buffer[..count]);
        }
        return bytes.ToArray();
    }

    private static Cm3TerminologyAliasRegistry ReadRegistry(JsonElement element)
    {
        if (!ExactObject(element, out var root, "schemaVersion", "registryVersion", "entries") ||
            Text(root["schemaVersion"]) != SchemaVersion || Text(root["registryVersion"]) != ApprovedRegistryVersion ||
            root["entries"].ValueKind != JsonValueKind.Array || root["entries"].GetArrayLength() != 1)
            return Disabled;

        // V1 admits exactly one approved entry, not mixtures of approved and proposed rows.
        if (!ExactObject(root["entries"][0], out var entry, "id", "version", "status", "ruleKind", "alias",
                "canonical", "english", "provenance", "license") ||
            entry["version"].ValueKind != JsonValueKind.Number || entry["version"].GetRawText() != "1" ||
            !ExactObject(entry["provenance"], out var source, "publisher", "recordId", "url", "version", "releasedOn", "language") ||
            !ExactObject(entry["license"], out var license, "name", "url", "attribution"))
            return Disabled;

        var readRule = new Cm3TerminologyAliasRule(Text(entry["id"]), 1, Text(entry["status"]),
            Text(entry["ruleKind"]), Text(entry["alias"]), Text(entry["canonical"]), Text(entry["english"]),
            new(Text(source["publisher"]), Text(source["recordId"]), Text(source["url"]),
                Text(source["version"]), Text(source["releasedOn"]), Text(source["language"])),
            new(Text(license["name"]), Text(license["url"]), Text(license["attribution"])));
        return readRule == ApprovedRule ? new(readRule) : Disabled;
    }

    private static bool ExactObject(JsonElement element, out Dictionary<string, JsonElement> fields, params string[] names)
    {
        fields = new(StringComparer.Ordinal);
        if (element.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in element.EnumerateObject())
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !fields.TryAdd(property.Name, property.Value))
                return false;
        return fields.Count == names.Length;
    }

    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
