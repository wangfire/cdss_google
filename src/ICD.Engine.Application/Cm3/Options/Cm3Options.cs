namespace ICD.Engine.Application.Cm3.Options;

/// <summary>CM3 双引擎配置节（对应 V1.0 §8.4）。</summary>
public sealed class Cm3Options
{
    public const string SectionName = "Cm3";

    public bool Enabled { get; set; } = true;

    /// <summary>CM3 索引工作簿路径（支持相对路径自动向上探测）。</summary>
    public string WorkbookPath { get; set; } = "knowledge/CM3手术索引表.xlsx";

    /// <summary>单次事实检索允许访问的最大节点数；触顶时必须置 SearchCompleted=false。</summary>
    public int MaxSearchNodes { get; set; } = 2000;

    /// <summary>允许的最大连续转引深度；触顶且仍有未展开转引时必须置 SearchCompleted=false。</summary>
    public int MaxReferralDepth { get; set; } = 4;

    /// <summary>单次事实返回的最大完整候选编码数；超出时必须置 SearchCompleted=false。</summary>
    public int MaxCandidates { get; set; } = 64;

    /// <summary>单次事实最多展开的入口分支数；超出时必须置 SearchCompleted=false。</summary>
    public int MaxBranchesPerFact { get; set; } = 256;

    /// <summary>同编码内最多保留的支持路径数（不影响互斥编码完整性）。</summary>
    public int MaxPathsPerCode { get; set; } = 16;

    public Cm3EvidenceOptions Evidence { get; set; } = new();
    public Cm3AiOptions Ai { get; set; } = new();
}

public sealed class Cm3EvidenceOptions
{
    public string CoordinateUnit { get; set; } = "Utf16CodeUnit";
    public bool RequireExactQuote { get; set; } = true;
    public double MinGroundingRate { get; set; } = 0.5;
}

public sealed class Cm3AiOptions
{
    public bool Enabled { get; set; } = false;
    public string Endpoint { get; set; } = "http://127.0.0.1:11434/v1";
    public string Model { get; set; } = "qwen2.5:7b";
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxConcurrency { get; set; } = 2;
    public int MaxRetries { get; set; } = 1;
    public bool AllowExternalEndpoint { get; set; } = false;
}
