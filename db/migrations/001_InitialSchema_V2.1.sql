-- ============================================================================
-- ICD 多策略多路径智能匹配引擎 V2.1 - SQL Server 2019/2022 核心表结构 DDL
-- 共 13 张表，支持重复幂等执行
-- ============================================================================

IF DB_ID(N'IcdMatchingEngine') IS NULL
BEGIN
    CREATE DATABASE [IcdMatchingEngine] COLLATE Chinese_PRC_CI_AS;
END
GO

USE [IcdMatchingEngine];
GO

-- 1. 数据集版本主表
IF OBJECT_ID(N'dbo.IcdDatasetVersion', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdDatasetVersion (
        Id              BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetType     VARCHAR(40)    NOT NULL, -- 'COMMON_INDEX' | 'CLINICAL_V2' | 'TERM_DICT' | 'RULE_SET'
        VersionCode     NVARCHAR(100)  NOT NULL,
        SourceFileName  NVARCHAR(260)  NOT NULL,
        SheetName       NVARCHAR(100)  NULL,
        FileHashSha256  VARCHAR(64)    NOT NULL,
        RecordCount     INT            NOT NULL DEFAULT 0,
        ImportStatus    VARCHAR(30)    NOT NULL, -- 'Importing' | 'Validated' | 'Active' | 'Archived' | 'Failed'
        IsActive        BIT            NOT NULL DEFAULT 0,
        ImportedBy      NVARCHAR(100)  NOT NULL,
        ImportedAt      DATETIME2(3)   NOT NULL DEFAULT SYSUTCDATETIME(),
        ActivatedAt     DATETIME2(3)   NULL,
        Notes           NVARCHAR(1000) NULL,
        CONSTRAINT UQ_IcdDatasetVersion_Type_Code UNIQUE (DatasetType, VersionCode)
    );
    CREATE INDEX IX_IcdDatasetVersion_Active ON dbo.IcdDatasetVersion(DatasetType, IsActive) WHERE IsActive = 1;
END
GO

-- 2. 普通 ICD 索引树节点表
IF OBJECT_ID(N'dbo.IcdIndexNode', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdIndexNode (
        Id                        BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId          BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId                  INT            NOT NULL,
        ParentSourceId            INT            NOT NULL,
        [Level]                   INT            NOT NULL,
        OriginalNameZh            NVARCHAR(1000) NOT NULL,
        OriginalNameEn            NVARCHAR(1000) NULL,
        RawIndexNameZh            NVARCHAR(1000) NOT NULL,
        CleanNameZh               NVARCHAR(500)  NOT NULL,
        CleanNameEn               NVARCHAR(500)  NULL,
        NonEssentialModifiersJson NVARCHAR(1000) NULL,
        BracketSynonymsJson       NVARCHAR(1000) NULL,
        RawCode                   NVARCHAR(150)  NULL,
        FullPathText              NVARCHAR(1000) NOT NULL,
        LeadTermStatus            TINYINT        NOT NULL DEFAULT 0,
        NodeType                  TINYINT        NOT NULL,
        RedirectType              TINYINT        NOT NULL DEFAULT 0,
        RedirectTargetText        NVARCHAR(500)  NULL,
        HasNec                    BIT            NOT NULL DEFAULT 0,
        HasNos                    BIT            NOT NULL DEFAULT 0,
        IsLeaf                    BIT            NOT NULL DEFAULT 0,
        DataQualityStatus         VARCHAR(20)    NOT NULL DEFAULT 'Normal',
        CONSTRAINT UQ_IcdIndexNode_Ver_SourceId UNIQUE (DatasetVersionId, SourceId)
    );
    CREATE INDEX IX_IcdIndexNode_Parent ON dbo.IcdIndexNode(DatasetVersionId, ParentSourceId) INCLUDE (SourceId, CleanNameZh, RawCode, NodeType);
    CREATE INDEX IX_IcdIndexNode_CleanName ON dbo.IcdIndexNode(DatasetVersionId, CleanNameZh);
    CREATE INDEX IX_IcdIndexNode_Level ON dbo.IcdIndexNode(DatasetVersionId, [Level]) WHERE [Level] = 0;
END
GO

-- 3. 索引节点结构化编码拆分表
IF OBJECT_ID(N'dbo.IcdIndexNodeCode', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdIndexNodeCode (
        Id                BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId  BIGINT       NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId          INT          NOT NULL,
        GroupNo           INT          NOT NULL,
        RawGroupCode      NVARCHAR(50) NOT NULL,
        CodeForm          TINYINT      NOT NULL, -- 1=Single, 2=DaggerStarPair, 3=Incomplete
        PrimaryCode       VARCHAR(20)  NOT NULL,
        SecondaryCode     VARCHAR(20)  NULL,
        Category3Prefix   VARCHAR(3)   NOT NULL,
        SubcategoryPrefix VARCHAR(10)  NOT NULL,
        IsIncomplete      BIT          NOT NULL DEFAULT 0,
        CONSTRAINT UQ_IcdIndexNodeCode UNIQUE (DatasetVersionId, SourceId, GroupNo)
    );
    CREATE INDEX IX_IcdIndexNodeCode_Subcat ON dbo.IcdIndexNodeCode(DatasetVersionId, SubcategoryPrefix);
    CREATE INDEX IX_IcdIndexNodeCode_Primary ON dbo.IcdIndexNodeCode(DatasetVersionId, PrimaryCode);
END
GO

-- 4. 索引树祖先-后代闭包表
IF OBJECT_ID(N'dbo.IcdIndexNodeClosure', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdIndexNodeClosure (
        DatasetVersionId   BIGINT NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        AncestorSourceId   INT    NOT NULL,
        DescendantSourceId INT    NOT NULL,
        Depth              INT    NOT NULL,
        CONSTRAINT PK_IcdIndexNodeClosure PRIMARY KEY (DatasetVersionId, AncestorSourceId, DescendantSourceId)
    );
    CREATE INDEX IX_IcdIndexNodeClosure_Desc ON dbo.IcdIndexNodeClosure(DatasetVersionId, DescendantSourceId);
END
GO

-- 5. 国家临床版 ICD-10 疾病编码 2.0 表
IF OBJECT_ID(N'dbo.IcdClinicalCode', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdClinicalCode (
        Id                  BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId    BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        ChapterNo           INT           NOT NULL,
        ChapterName         NVARCHAR(200) NOT NULL,
        ClassificationCode  VARCHAR(30)   NOT NULL,
        FullDiagnosisCode   VARCHAR(30)   NOT NULL,
        PrimaryCode         VARCHAR(20)   NOT NULL,
        SecondaryCode       VARCHAR(20)   NULL,
        IsDaggerStar        BIT           NOT NULL DEFAULT 0,
        Category3Prefix     VARCHAR(3)    NOT NULL,
        SubcategoryPrefix   VARCHAR(10)   NOT NULL,
        DiseaseName         NVARCHAR(500) NOT NULL,
        CleanDiseaseName    NVARCHAR(500) NOT NULL,
        CodeLength          INT           NOT NULL,
        NodeLevel           NVARCHAR(20)  NOT NULL,
        IsCategoryHeader    BIT           NOT NULL DEFAULT 0,
        ExtractedTokensJson NVARCHAR(1000) NULL
    );
    CREATE INDEX IX_IcdClinicalCode_Subcat ON dbo.IcdClinicalCode(DatasetVersionId, SubcategoryPrefix, IsCategoryHeader);
    CREATE INDEX IX_IcdClinicalCode_Cat3 ON dbo.IcdClinicalCode(DatasetVersionId, Category3Prefix, IsCategoryHeader);
    CREATE INDEX IX_IcdClinicalCode_FullCode ON dbo.IcdClinicalCode(DatasetVersionId, FullDiagnosisCode);
END
GO

-- 6. 医学标准术语与同义词/缩写词典表
IF OBJECT_ID(N'dbo.MedicalTerm', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MedicalTerm (
        Id                 BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DictVersionId      BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        CanonicalConceptId VARCHAR(80)   NOT NULL,
        CanonicalName      NVARCHAR(200) NOT NULL,
        SurfaceText        NVARCHAR(200) NOT NULL,
        TermCategory       VARCHAR(40)   NOT NULL,
        SurfaceType        VARCHAR(30)   NOT NULL,
        ContextConstraint  NVARCHAR(300) NULL,
        Priority           INT           NOT NULL DEFAULT 100,
        ReviewStatus       VARCHAR(20)   NOT NULL DEFAULT 'Approved',
        EffectiveFrom      DATETIME2(3)  NOT NULL DEFAULT SYSUTCDATETIME(),
        EffectiveTo        DATETIME2(3)  NULL
    );
    CREATE INDEX IX_MedicalTerm_Surface ON dbo.MedicalTerm(DictVersionId, SurfaceText, ReviewStatus);
END
GO

-- 7. 术语与索引节点/临床概念映射表
IF OBJECT_ID(N'dbo.MedicalTermMapping', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MedicalTermMapping (
        Id                 BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DictVersionId      BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        CanonicalConceptId VARCHAR(80)   NOT NULL,
        MappingType        VARCHAR(30)   NOT NULL,
        TargetIndexText    NVARCHAR(300) NOT NULL,
        TargetSourceId     INT           NULL,
        ConfidenceWeight   DECIMAL(4,3)  NOT NULL DEFAULT 1.000,
        ReviewStatus       VARCHAR(20)   NOT NULL DEFAULT 'Approved'
    );
    CREATE INDEX IX_MedicalTermMapping_Concept ON dbo.MedicalTermMapping(DictVersionId, CanonicalConceptId);
END
GO

-- 8. ICD 分类表规则库
IF OBJECT_ID(N'dbo.IcdClassificationRule', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdClassificationRule (
        Id             BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        RuleVersionId  BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        RuleCode       VARCHAR(80)   NOT NULL,
        RuleName       NVARCHAR(200) NOT NULL,
        RuleType       VARCHAR(40)   NOT NULL,
        TargetCodeExpr VARCHAR(200)  NOT NULL,
        ConditionJson  NVARCHAR(MAX) NOT NULL,
        ActionJson     NVARCHAR(MAX) NOT NULL,
        Priority       INT           NOT NULL DEFAULT 100,
        SourceCitation NVARCHAR(300) NOT NULL,
        ReviewStatus   VARCHAR(20)   NOT NULL DEFAULT 'Approved',
        IsActive       BIT           NOT NULL DEFAULT 1,
        CONSTRAINT UQ_IcdRule_Ver_Code UNIQUE (RuleVersionId, RuleCode)
    );
    CREATE INDEX IX_IcdRule_Active ON dbo.IcdClassificationRule(RuleVersionId, IsActive, RuleType);
END
GO

-- 9. 索引数据质量问题记录表
IF OBJECT_ID(N'dbo.IndexDataQualityIssue', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IndexDataQualityIssue (
        Id               BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId         INT            NOT NULL,
        ParentSourceId   INT            NULL,
        IssueType        VARCHAR(50)    NOT NULL,
        Severity         VARCHAR(20)    NOT NULL,
        Description      NVARCHAR(1000) NOT NULL,
        EvidenceJson     NVARCHAR(MAX)  NULL,
        ResolutionStatus VARCHAR(20)    NOT NULL DEFAULT 'Open',
        ReviewedBy       NVARCHAR(100)  NULL,
        ReviewedAt       DATETIME2(3)   NULL,
        CreatedAt        DATETIME2(3)   NOT NULL DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_IndexDQI_Ver_Source ON dbo.IndexDataQualityIssue(DatasetVersionId, SourceId, ResolutionStatus);
END
GO

-- 10. 匹配运行全量审计表
IF OBJECT_ID(N'dbo.MatchAuditRecord', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.MatchAuditRecord (
        Id                      UNIQUEIDENTIFIER NOT NULL PRIMARY KEY DEFAULT NEWSEQUENTIALID(),
        RequestTraceId          VARCHAR(64)      NOT NULL,
        OriginalDiagnosis       NVARCHAR(1000)   NOT NULL,
        NormalizedDiagnosis     NVARCHAR(1000)   NOT NULL,
        StrategyCode            VARCHAR(40)      NOT NULL,
        RequestStatus           VARCHAR(30)      NOT NULL,
        IndexDatasetVersion     NVARCHAR(100)    NOT NULL,
        ClinicalDatasetVersion  NVARCHAR(100)    NOT NULL,
        TermDictVersion         NVARCHAR(100)    NOT NULL,
        RuleSetVersion          NVARCHAR(100)    NOT NULL,
        EngineVersion           VARCHAR(50)      NOT NULL,
        ParsedDiagnosisJson     NVARCHAR(MAX)    NOT NULL,
        CandidatePathsJson      NVARCHAR(MAX)    NOT NULL,
        RuleEvaluationJson      NVARCHAR(MAX)    NOT NULL,
        FinalResponseJson       NVARCHAR(MAX)    NOT NULL,
        PrimarySelectedSubcat   VARCHAR(20)      NULL,
        PrimarySelectedClinical VARCHAR(30)      NULL,
        RequiresManualReview    BIT              NOT NULL DEFAULT 0,
        DurationMs              INT              NOT NULL,
        CreatedAt               DATETIME2(3)     NOT NULL DEFAULT SYSUTCDATETIME()
    );
    CREATE INDEX IX_MatchAudit_Created ON dbo.MatchAuditRecord(CreatedAt DESC) INCLUDE (RequestStatus, PrimarySelectedSubcat, RequiresManualReview);
END
GO

-- 11. 人工复核记录表
IF OBJECT_ID(N'dbo.ManualReviewRecord', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ManualReviewRecord (
        Id                  BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        MatchAuditId        UNIQUEIDENTIFIER NOT NULL REFERENCES dbo.MatchAuditRecord(Id),
        ReviewAction        VARCHAR(40)      NOT NULL,
        BeforeSubcatCode    VARCHAR(30)      NULL,
        AfterSubcatCode     VARCHAR(30)      NULL,
        BeforeClinicalCode  VARCHAR(30)      NULL,
        AfterClinicalCode   VARCHAR(30)      NULL,
        AffectedSourceIds   NVARCHAR(500)    NULL,
        ReviewerName        NVARCHAR(100)    NOT NULL,
        Rationale           NVARCHAR(1000)   NOT NULL,
        ReviewedAt          DATETIME2(3)     NOT NULL DEFAULT SYSUTCDATETIME(),
        UsedForCorpusExport BIT              NOT NULL DEFAULT 0
    );
    CREATE INDEX IX_ManualReview_Audit ON dbo.ManualReviewRecord(MatchAuditId);
END
GO

-- 12. 索引预解析转引关系有向边表
IF OBJECT_ID(N'dbo.IcdIndexRedirectEdge', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdIndexRedirectEdge (
        Id                     BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId       BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId               INT            NOT NULL,
        EdgeSeq                INT            NOT NULL DEFAULT 1,
        RedirectType           TINYINT        NOT NULL,
        RawTargetText          NVARCHAR(500)  NOT NULL,
        TargetPathTokensJson   NVARCHAR(500)  NOT NULL,
        TargetKind             VARCHAR(20)    NOT NULL,
        TargetSourceId         INT            NULL,
        TargetExternalTable    VARCHAR(30)    NULL,
        ResolutionStatus       VARCHAR(20)    NOT NULL,
        CandidateTargetIdsJson NVARCHAR(500)  NULL,
        ReviewStatus           VARCHAR(20)    NOT NULL DEFAULT 'Auto',
        ReviewedBy             NVARCHAR(100)  NULL,
        ReviewedAt             DATETIME2(3)   NULL,
        Notes                  NVARCHAR(500)  NULL,
        CONSTRAINT UQ_IcdRedirectEdge UNIQUE (DatasetVersionId, SourceId, EdgeSeq)
    );
    CREATE INDEX IX_IcdRedirectEdge_Ver_Src ON dbo.IcdIndexRedirectEdge(DatasetVersionId, SourceId, ReviewStatus);
    CREATE INDEX IX_IcdRedirectEdge_Status ON dbo.IcdIndexRedirectEdge(DatasetVersionId, ResolutionStatus, ReviewStatus);
END
GO

-- 13. 索引节点结构化语义标签表
IF OBJECT_ID(N'dbo.IcdIndexNodeSemanticTag', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.IcdIndexNodeSemanticTag (
        Id               BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        DatasetVersionId BIGINT        NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId         INT           NOT NULL,
        TagCategory      VARCHAR(40)   NOT NULL,
        TagValue         VARCHAR(60)   NOT NULL,
        TriggerSource    VARCHAR(30)   NOT NULL,
        EvidenceText     NVARCHAR(500) NOT NULL,
        Confidence       DECIMAL(4,3)  NOT NULL DEFAULT 1.000,
        ReviewStatus     VARCHAR(20)   NOT NULL DEFAULT 'Auto',
        ReviewedBy       NVARCHAR(100) NULL,
        ReviewedAt       DATETIME2(3)  NULL,
        CONSTRAINT UQ_IcdNodeSemanticTag UNIQUE (DatasetVersionId, SourceId, TagCategory, TagValue)
    );
    CREATE INDEX IX_IcdNodeSemanticTag_Ver_Src ON dbo.IcdIndexNodeSemanticTag(DatasetVersionId, SourceId, ReviewStatus);
END
GO
