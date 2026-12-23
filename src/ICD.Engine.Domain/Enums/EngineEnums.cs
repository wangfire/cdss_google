namespace ICD.Engine.Domain.Enums;

/// <summary>缺失信息与临床确认状态（6态模型）</summary>
public enum ClinicalAssertionStatus
{
    PresentPositive = 1,
    PresentNegative = 2,
    NotPerformed = 3,
    NotMentioned = 4,
    Unknown = 5,
    NotApplicable = 6
}

/// <summary>索引节点类型（导入清洗时确定）</summary>
public enum IndexNodeType
{
    LeadTerm = 1,
    Modifier = 2,
    RelationConnector = 3,
    RedirectOnly = 4,
    CodeTerminal = 5
}

/// <summary>转引指令类型</summary>
public enum RedirectType
{
    None = 0,
    See = 1,
    SeeAlso = 2,
    SeeCondition = 3,
    CurrentTranslation = 4
}

/// <summary>编码形式（从索引编码字段解析）</summary>
public enum IcdCodeForm
{
    None = 0,
    Single = 1,
    DaggerStarPair = 2,
    Incomplete = 3
}

/// <summary>路径语义一致性校验状态</summary>
public enum PathSemanticStatus
{
    Valid = 1,
    Conditional = 2,
    Suspect = 3,
    Invalid = 4
}

/// <summary>规则验证状态</summary>
public enum RuleValidationStatus
{
    Passed = 1,
    Failed = 2,
    RulePending = 3,
    ManualReviewRequired = 4
}

/// <summary>候选编码组决策状态</summary>
public enum CandidateDecisionStatus
{
    ExactPathMatch = 1,
    MultiPathSameCode = 2,
    ConditionalCandidate = 3,
    MultipleCodeCandidates = 4,
    PartialPathMatch = 5,
    UnmappedModifierPending = 6,
    SemanticConflict = 7,
    RulePending = 8,
    RejectedByRule = 9
}

/// <summary>API 请求级汇总状态</summary>
public enum RequestMatchStatus
{
    Success = 1,
    Ambiguous = 2,
    NeedReview = 3,
    RulePending = 4,
    Partial = 5,
    NoMatch = 6,
    InvalidInput = 7
}
