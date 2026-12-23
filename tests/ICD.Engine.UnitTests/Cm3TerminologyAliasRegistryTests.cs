using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ICD.Engine.Infrastructure.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3TerminologyAliasRegistryTests
{
    private const string ResourceName = "ICD.Engine.Infrastructure.Cm3.Cm3TerminologyAliasRegistry.v1.json";
    private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly Infrastructure = typeof(Cm3IndexWorkbookLoader).Assembly;

    private const string Valid = """
        {
          "schemaVersion": "cm3-terminology-alias-registry-v1",
          "registryVersion": "1.0.0",
          "entries": [
            {
              "id": "CM3-TERM-BIOPSY",
              "version": 1,
              "status": "approved",
              "ruleKind": "DirectRouteNeutralOrganBiopsy",
              "alias": "活检",
              "canonical": "活组织检查",
              "english": "Biopsy",
              "provenance": {
                "publisher": "Regenstrief Institute",
                "recordId": "LP20669-5",
                "url": "https://loinc.org/LP20669-5",
                "version": "2.80",
                "releasedOn": "2025-02-26",
                "language": "zh-CN"
              },
              "license": {
                "name": "LOINC License",
                "url": "https://loinc.org/license",
                "attribution": "Regenstrief Institute, Inc. and the LOINC Committee"
              }
            }
          ]
        }
        """;

    [Fact]
    public void ExactVersionedEmbeddedResourceSuppliesOnlyTheApprovedAlias()
    {
        using var stream = Infrastructure.GetManifestResourceStream(ResourceName);
        Assert.NotNull(stream);
        var verified = InvokeRead("ReadVerifiedResource", stream);
        Assert.Equal("Active", Member<string>(verified, "Status"));
        var registry = RegistryType().GetProperty("Embedded", Statics)!.GetValue(null)!;
        var rule = registry.GetType().GetProperty("ActiveRule", Members)!.GetValue(registry);
        Assert.NotNull(rule);
        Assert.Equal("CM3-TERM-BIOPSY", Member<string>(rule, "Id"));
        Assert.Equal(1, Member<int>(rule, "Version"));
        Assert.Equal("活检", Member<string>(rule, "Alias"));
        Assert.Equal("活组织检查", Member<string>(rule, "Canonical"));
        Assert.Equal("Biopsy", Member<string>(rule, "English"));
    }

    [Fact]
    public void SemanticallyValidReformatStillCannotReplaceTheHashLockedEmbeddedRelease()
    {
        using var resource = Infrastructure.GetManifestResourceStream(ResourceName);
        Assert.NotNull(resource);
        using var changed = new MemoryStream();
        resource.CopyTo(changed);
        changed.WriteByte((byte)'\n');
        changed.Position = 0;
        Assert.Equal("Active", Member<string>(InvokeRead("Read", changed), "Status"));
        changed.Position = 0;
        AssertDisabled(InvokeRead("ReadVerifiedResource", changed));
    }

    [Theory]
    [InlineData("root-duplicate")]
    [InlineData("entry-duplicate")]
    [InlineData("provenance-duplicate")]
    [InlineData("license-duplicate")]
    [InlineData("unknown-root")]
    [InlineData("unknown-node-field")]
    [InlineData("unknown-provenance")]
    [InlineData("unknown-license")]
    [InlineData("alias-conflict")]
    [InlineData("extra-unapproved")]
    [InlineData("proposed")]
    [InlineData("unapproved-kind")]
    [InlineData("wrong-id")]
    [InlineData("wrong-schema")]
    [InlineData("wrong-registry-version")]
    [InlineData("wrong-entry-version")]
    [InlineData("float-entry-version")]
    [InlineData("wrong-alias")]
    [InlineData("wrong-canonical")]
    [InlineData("wrong-english")]
    [InlineData("wrong-source-id")]
    [InlineData("wrong-source-version")]
    [InlineData("wrong-source-date")]
    [InlineData("wrong-source-url")]
    [InlineData("wrong-license")]
    [InlineData("wrong-license-url")]
    [InlineData("missing-provenance")]
    [InlineData("empty-entries")]
    [InlineData("trailing-comma")]
    [InlineData("json-comment")]
    [InlineData("truncated")]
    public void InvalidOrUnapprovedRegistryCannotActivateAlias(string change)
    {
        using var stream = TextStream(Mutate(change));
        AssertDisabled(InvokeRead("Read", stream));
    }

    [Fact]
    public void MissingInvalidUtf8OversizeAndIoFailureAllDisableOnlyTheRegistry()
    {
        AssertDisabled(InvokeRead("Read", null));
        AssertDisabled(InvokeRead("ReadVerifiedResource", null));
        using var badUtf8 = new MemoryStream([0x7B, 0x22, 0xFF, 0x22, 0x3A, 0x31, 0x7D]);
        AssertDisabled(InvokeRead("Read", badUtf8));
        using var oversize = TextStream(Valid + new string(' ', 20_000));
        AssertDisabled(InvokeRead("Read", oversize));
        using var broken = new BrokenReadableStream();
        AssertDisabled(InvokeRead("Read", broken));
    }

    [Fact]
    public void DisabledRegistryCannotLeakAliasAndDoesNotChangeOrdinaryOrBilingualReview()
    {
        var snapshot = Official();
        var disabled = InvokeRead("Read", null);
        var core = typeof(Cm3OperationPathReviewer).GetMethod("ReviewCore", Statics);
        Assert.NotNull(core);
        Cm3OperationPathReview WithoutRegistry(params string[] text) =>
            Assert.IsType<Cm3OperationPathReview>(core.Invoke(null, [snapshot, text, false, disabled]));

        Assert.Single(Cm3OperationPathReviewer.Review(snapshot, ["左侧甲状腺活检术"]).Candidates);
        Assert.Empty(WithoutRegistry("左侧甲状腺活检术").Candidates);

        foreach (var text in new[] { "肠粘连松解术", "左侧甲状腺次全切除术", "施行韧带修补术" })
        {
            var ordinary = Cm3OperationPathReviewer.Review(snapshot, [text]);
            Assert.NotEmpty(ordinary.Candidates);
            Assert.Equal(JsonSerializer.Serialize(ordinary), JsonSerializer.Serialize(WithoutRegistry(text)));
        }

        var exact = Cm3OperationPathReviewer.ReviewExactTitle(snapshot, ["肠粘连松解术"]);
        Assert.NotEmpty(exact.Candidates);
        var exactWithout = Assert.IsType<Cm3OperationPathReview>(core.Invoke(null, [snapshot, new[] { "肠粘连松解术" }, true, disabled]));
        Assert.Equal(JsonSerializer.Serialize(exact), JsonSerializer.Serialize(exactWithout));
        Assert.Empty(Cm3OperationPathReviewer.ReviewExactTitle(snapshot, ["左侧甲状腺活检术"]).Candidates);
    }

    private static Cm3IndexSnapshot Official([CallerFilePath] string file = "") =>
        Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(file)!, "..", "..", "knowledge", "CM3手术索引表.xlsx"))).Snapshot);

    private static Type RegistryType()
    {
        var type = Infrastructure.GetType("ICD.Engine.Infrastructure.Cm3.Cm3TerminologyAliasRegistry");
        Assert.NotNull(type);
        return type;
    }

    private static object InvokeRead(string name, Stream? stream)
    {
        var method = RegistryType().GetMethod(name, Statics, binder: null, types: [typeof(Stream)], modifiers: null);
        Assert.NotNull(method);
        return method.Invoke(null, [stream])!;
    }

    private static void AssertDisabled(object registry)
    {
        Assert.Equal("Disabled", Member<string>(registry, "Status"));
        Assert.Null(registry.GetType().GetProperty("ActiveRule", Members)!.GetValue(registry));
    }

    private static T Member<T>(object target, string key) =>
        Assert.IsType<T>(target.GetType().GetProperty(key, Members)!.GetValue(target));

    private static MemoryStream TextStream(string text) => new(Encoding.UTF8.GetBytes(text));

    private static string Mutate(string change)
    {
        string Replace(string from, string to)
        {
            Assert.Contains(from, Valid, StringComparison.Ordinal);
            return Valid.Replace(from, to, StringComparison.Ordinal);
        }
        var entryStart = Valid.IndexOf("{", Valid.IndexOf("\"entries\"", StringComparison.Ordinal), StringComparison.Ordinal);
        var entryEnd = Valid.LastIndexOf('}');
        var entry = Valid[entryStart..(Valid.LastIndexOf('}', entryEnd - 1) + 1)];
        return change switch
        {
            "root-duplicate" => Replace("\"registryVersion\": \"1.0.0\"", "\"registryVersion\": \"1.0.0\", \"registryVersion\": \"1.0.0\""),
            "entry-duplicate" => Replace("\"alias\": \"活检\"", "\"alias\": \"活检\", \"alias\": \"活检\""),
            "provenance-duplicate" => Replace("\"recordId\": \"LP20669-5\"", "\"recordId\": \"LP20669-5\", \"recordId\": \"LP20669-5\""),
            "license-duplicate" => Replace("\"name\": \"LOINC License\"", "\"name\": \"LOINC License\", \"name\": \"LOINC License\""),
            "unknown-root" => Replace("\"entries\": [", "\"sourceNodeIds\": [], \"entries\": ["),
            "unknown-node-field" => Replace("\"canonical\":", "\"localCode\": \"invented\", \"canonical\":"),
            "unknown-provenance" => Replace("\"language\":", "\"nodeId\": 42, \"language\":"),
            "unknown-license" => Replace("\"attribution\":", "\"action\": \"run\", \"attribution\":"),
            "alias-conflict" => Replace(entry, entry + ", " + entry.Replace("活组织检查", "组织检查", StringComparison.Ordinal)),
            "extra-unapproved" => Replace(entry, entry + ", " + entry.Replace("approved", "proposed", StringComparison.Ordinal)),
            "proposed" => Replace("\"approved\"", "\"proposed\""),
            "unapproved-kind" => Replace("DirectRouteNeutralOrganBiopsy", "UnreviewedExecutableRule"),
            "wrong-id" => Replace("CM3-TERM-BIOPSY", "CM3-TERM-NEW"),
            "wrong-schema" => Replace("cm3-terminology-alias-registry-v1", "cm3-terminology-alias-registry-v2"),
            "wrong-registry-version" => Replace("1.0.0", "1.0.1"),
            "wrong-entry-version" => Replace("\"version\": 1", "\"version\": 2"),
            "float-entry-version" => Replace("\"version\": 1", "\"version\": 1.0"),
            "wrong-alias" => Replace("\"活检\"", "\"组织活检\""),
            "wrong-canonical" => Replace("活组织检查", "活体检查"),
            "wrong-english" => Replace("\"english\": \"Biopsy\"", "\"english\": \"Blopsy\""),
            "wrong-source-id" => Replace("\"recordId\": \"LP20669-5\"", "\"recordId\": \"LP00000-0\""),
            "wrong-source-version" => Replace("2.80", "2.83"),
            "wrong-source-date" => Replace("2025-02-26", "2000-06-07"),
            "wrong-source-url" => Replace("https://loinc.org/LP20669-5", "https://example.invalid/LP20669-5"),
            "wrong-license" => Replace("LOINC License", "Unspecified license"),
            "wrong-license-url" => Replace("https://loinc.org/license", "https://example.invalid/license"),
            "missing-provenance" => Replace(",\n        \"language\": \"zh-CN\"", ""),
            "empty-entries" => Replace(entry, ""),
            "trailing-comma" => Replace("\"language\": \"zh-CN\"", "\"language\": \"zh-CN\","),
            "json-comment" => "/* comment */" + Valid,
            "truncated" => Valid[..^5],
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
    }

    private sealed class BrokenReadableStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("Read failed");
        public override int Read(Span<byte> buffer) => throw new IOException("Read failed");
    }
}
