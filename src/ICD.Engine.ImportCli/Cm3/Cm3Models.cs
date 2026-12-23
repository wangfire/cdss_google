namespace ICD.Engine.ImportCli.Cm3;

// 一份记录只属于一次住院，记录标识是评测的连接键。原文不会传给报告生成器。
public sealed record Cm3Record(string AdmissionId, string RecordId, string Text,
    string? SessionId = null, string? PatientId = null);

// 人工结果与输入分开。缺少编码版本时只评提取，不尝试截取或猜测编码。
public sealed record Cm3Label(string RecordId, Cm3Expected[] Operations,
    string Split = "dev", string Scope = "operations", string? Version = null);
public sealed record Cm3Expected(string Name, string[] Codes, int? Start = null, int? Length = null,
    int[][]? Paths = null, bool Performed = true);

// 预测区间采用原文的 UTF-16 下标。相同编码的不同路径可以同时返回。
public sealed record Cm3Prediction(string RecordId, Cm3Operation[] Operations, string? Reason = null);
public sealed record Cm3Operation(string Name, Cm3Candidate[] Candidates, int? Start = null,
    int? Length = null, string? Reason = null, bool Complete = true);
public sealed record Cm3Candidate(string Code, int[]? Path = null, int? SourceRow = null);
