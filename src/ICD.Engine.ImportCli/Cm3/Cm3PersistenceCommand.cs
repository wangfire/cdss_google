using System.Text.Encodings.Web;
using System.Text.Json;
using ICD.Engine.Infrastructure.Cm3.Persistence;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>
/// M3 CM3 独立知识库持久化 CLI 命令（严格与默认 ICD-10 诊断导入物理隔离）：
/// - --cm3-import-index --index <xlsx> --version <ver> [--by <user>] [--activate]
/// - --cm3-activate-index --version-id <id>
/// - --cm3-rollback-index --version-id <id>
/// - --cm3-list-versions
/// </summary>
public static class Cm3PersistenceCommand
{
    private static readonly JsonSerializerOptions JsonWriteOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static bool CanHandle(string[] args) =>
        args.Length > 0 && args[0] is
            "--cm3-import-index" or
            "--cm3-activate-index" or
            "--cm3-rollback-index" or
            "--cm3-list-versions";

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            var config = BuildConfig();
            var store = new Cm3IndexImportService(config);

            return args[0] switch
            {
                "--cm3-import-index" => RunImport(args, store, output),
                "--cm3-activate-index" => RunSwitch(args, store, isRollback: false, output),
                "--cm3-rollback-index" => RunSwitch(args, store, isRollback: true, output),
                "--cm3-list-versions" => RunList(store, output),
                _ => 2
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or FileNotFoundException)
        {
            error.WriteLine($"参数或源数据校验失败：{ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            error.WriteLine($"CM3 持久化操作失败：{ex.GetType().Name} - {ex.Message}");
            return 1;
        }
    }

    private static int RunImport(string[] args, Cm3IndexImportService store, TextWriter output)
    {
        string? indexPath = null;
        string? version = null;
        string importedBy = "Cm3ImportCli";
        var activate = false;

        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--activate":
                    activate = true;
                    break;
                case "--index":
                    indexPath = NextValue(args, ref i);
                    break;
                case "--version":
                    version = NextValue(args, ref i);
                    break;
                case "--by":
                    importedBy = NextValue(args, ref i);
                    break;
                default:
                    throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        if (string.IsNullOrWhiteSpace(indexPath) || string.IsNullOrWhiteSpace(version))
            throw new ArgumentException("用法：--cm3-import-index --index <xlsx> --version <ver> [--by <user>] [--activate]");

        var summary = store.ImportWorkbookAsync(indexPath, version, importedBy).GetAwaiter().GetResult();
        if (activate)
        {
            var activated = store.ActivateVersionAsync(summary.DatasetVersionId).GetAwaiter().GetResult();
            summary = summary with { ImportStatus = activated.ImportStatus, IsActive = activated.IsActive };
        }

        output.WriteLine(JsonSerializer.Serialize(summary, JsonWriteOpts));
        return 0;
    }

    private static int RunSwitch(string[] args, Cm3IndexImportService store, bool isRollback, TextWriter output)
    {
        long? versionId = null;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--version-id")
            {
                var raw = NextValue(args, ref i);
                if (!long.TryParse(raw, out var parsed) || parsed <= 0)
                    throw new ArgumentException($"无效的版本 ID：{raw}");
                versionId = parsed;
            }
            else
            {
                throw new ArgumentException($"未知参数：{args[i]}");
            }
        }

        if (!versionId.HasValue)
            throw new ArgumentException($"用法：{(isRollback ? "--cm3-rollback-index" : "--cm3-activate-index")} --version-id <id>");

        var info = isRollback
            ? store.RollbackToVersionAsync(versionId.Value).GetAwaiter().GetResult()
            : store.ActivateVersionAsync(versionId.Value).GetAwaiter().GetResult();

        output.WriteLine(JsonSerializer.Serialize(info, JsonWriteOpts));
        return 0;
    }

    private static int RunList(Cm3IndexImportService store, TextWriter output)
    {
        var list = store.ListVersionsAsync().GetAwaiter().GetResult();
        output.WriteLine(JsonSerializer.Serialize(list, JsonWriteOpts));
        return 0;
    }

    private static string NextValue(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"参数 {args[index]} 缺少取值。");
        return args[++index];
    }

    private static IConfiguration BuildConfig()
    {
        var repoRoot = Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "knowledge"))
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

        var builder = new ConfigurationBuilder().AddEnvironmentVariables();
        var devPath = Path.Combine(repoRoot, "src", "ICD.Engine.Api", "appsettings.Development.json");
        if (File.Exists(devPath))
            builder.AddJsonFile(devPath, optional: true);
        return builder.Build();
    }
}
