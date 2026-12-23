namespace ICD.Engine.Application.Options;

public sealed class MatchingLimitsOptions
{
    public const string SectionName = "MatchingLimits";
    public int MaxLeadTermCandidates { get; set; } = 5;
    public int MaxTreeDepth { get; set; } = 10;
    public int MaxRedirectDepth { get; set; } = 3;
    public int MaxPathsPerLeadTerm { get; set; } = 50;
    public int MaxTotalVisitedNodes { get; set; } = 2000;
    public int MaxBatchSize { get; set; } = 100;
}

public sealed class FeatureFlagsOptions
{
    public const string SectionName = "FeatureFlags";
    public bool EnableClinicalV2DrillDown { get; set; } = true;
    public bool EnableClinicalCrossCheckAlert { get; set; } = true;
    public bool StrictRulePendingOnMultiCode { get; set; } = true;
    public bool EnableExternalAiParser { get; set; } = false;
    public bool EnableVectorRetriever { get; set; } = false;
}

public sealed class SnapshotOptions
{
    public const string SectionName = "Snapshot";
    public bool WarmupOnStartup { get; set; } = true;
    public bool FailStartupIfNoActiveDataset { get; set; } = false;
}
