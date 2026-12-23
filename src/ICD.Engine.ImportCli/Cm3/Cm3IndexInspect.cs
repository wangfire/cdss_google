using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using ExcelDataReader.Exceptions;
using ICD.Engine.Infrastructure.Cm3;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>Resolve explicit locally supplied workbook arguments before any database setup.</summary>
public static class Cm3IndexInspect
{
    private const string Usage = "只读预检：--cm3-inspect --index <CM3索引表.xlsx>。不执行导入。";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length != 3 || args[0] != "--cm3-inspect" || args[1] != "--index" ||
            string.IsNullOrWhiteSpace(args[2]) || args[2].StartsWith('-') ||
            args[2].StartsWith(@"\\", StringComparison.Ordinal) || args[2].StartsWith("//", StringComparison.Ordinal) ||
            !args[2].EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            error.WriteLine(Usage);
            return 2;
        }

        try
        {
            var result = Cm3IndexWorkbookLoader.Load(args[2]);
            output.WriteLine(JsonSerializer.Serialize(result.Report, Json));
            return result.Report.StructurallyValid ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                   or ExcelReaderException or XmlException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"无法读取 CM3 索引工作簿（{ex.GetType().Name}）；未执行导入。");
            return 1;
        }
    }
}
