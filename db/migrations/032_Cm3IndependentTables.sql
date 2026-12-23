-- ============================================================================
-- CM3 手术索引独立持久化 5 张物理表 DDL（V1.0 §9.2 / M3）
-- 物理隔离于全部 ICD-10 诊断索引表；版本头复用 dbo.IcdDatasetVersion（DatasetType = 'CM3_INDEX'）
-- 支持重复幂等执行
-- ============================================================================

USE [IcdMatchingEngine];
GO

-- 1. CM3 索引树节点表
IF OBJECT_ID(N'dbo.Cm3IndexNode', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Cm3IndexNode (
        DatasetVersionId  BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId          INT            NOT NULL,
        ParentSourceId    INT            NOT NULL,
        [Level]           INT            NOT NULL,
        ExcelRow          INT            NOT NULL,
        RawChinese        NVARCHAR(1000) NOT NULL,
        RawEnglish        NVARCHAR(1000) NOT NULL DEFAULT N'',
        IndexName         NVARCHAR(500)  NOT NULL,
        PathSegment       NVARCHAR(500)  NOT NULL,
        OriginalPath      NVARCHAR(1500) NOT NULL,
        CodeText          NVARCHAR(200)  NOT NULL DEFAULT N'',
        LeadTermStatus    NVARCHAR(50)   NOT NULL DEFAULT N'',
        QualityFlagsJson  NVARCHAR(1000) NOT NULL DEFAULT N'[]',
        DataQualityStatus VARCHAR(30)    NOT NULL DEFAULT 'Normal',
        CONSTRAINT PK_Cm3IndexNode PRIMARY KEY (DatasetVersionId, SourceId)
    );
    CREATE INDEX IX_Cm3IndexNode_Parent ON dbo.Cm3IndexNode(DatasetVersionId, ParentSourceId)
        INCLUDE (SourceId, [Level], PathSegment, CodeText);
    CREATE INDEX IX_Cm3IndexNode_Level ON dbo.Cm3IndexNode(DatasetVersionId, [Level]) WHERE [Level] = 0;
    CREATE INDEX IX_Cm3IndexNode_PathSegment ON dbo.Cm3IndexNode(DatasetVersionId, PathSegment);
END
GO

-- 2. CM3 索引树祖先闭包表（Depth 自身为 0）
IF OBJECT_ID(N'dbo.Cm3IndexClosure', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Cm3IndexClosure (
        DatasetVersionId   BIGINT NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        DescendantSourceId INT    NOT NULL,
        AncestorSourceId   INT    NOT NULL,
        Depth              INT    NOT NULL,
        CONSTRAINT PK_Cm3IndexClosure PRIMARY KEY (DatasetVersionId, DescendantSourceId, AncestorSourceId)
    );
    CREATE INDEX IX_Cm3IndexClosure_Ancestor ON dbo.Cm3IndexClosure(DatasetVersionId, AncestorSourceId);
END
GO

-- 3. CM3 原始编码表达式表
IF OBJECT_ID(N'dbo.Cm3IndexCodeExpression', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Cm3IndexCodeExpression (
        DatasetVersionId   BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId           INT            NOT NULL,
        ExpressionSeq      INT            NOT NULL,
        ExpressionType     VARCHAR(30)    NOT NULL, -- SingleCode | Range | Combination | Conflict | Empty | InvalidSyntax | PendingReview
        RawCodeColumn      NVARCHAR(200)  NOT NULL DEFAULT N'',
        ChineseExpression  NVARCHAR(200)  NOT NULL DEFAULT N'',
        EnglishExpression  NVARCHAR(200)  NOT NULL DEFAULT N'',
        CodeTokensJson     NVARCHAR(500)  NOT NULL DEFAULT N'[]',
        IsApproved         BIT            NOT NULL DEFAULT 0,
        HasColumnConflict  BIT            NOT NULL DEFAULT 0,
        IsColumnIncomplete BIT            NOT NULL DEFAULT 0,
        ReviewStatus       VARCHAR(30)    NOT NULL DEFAULT 'Auto',
        CONSTRAINT PK_Cm3IndexCodeExpression PRIMARY KEY (DatasetVersionId, SourceId, ExpressionSeq)
    );
    CREATE INDEX IX_Cm3IndexCodeExpression_Type ON dbo.Cm3IndexCodeExpression(DatasetVersionId, ExpressionType, IsApproved);
END
GO

-- 4. CM3 索引指引与转引边表
IF OBJECT_ID(N'dbo.Cm3IndexDirective', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Cm3IndexDirective (
        DatasetVersionId       BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId               INT            NOT NULL,
        EdgeSeq                INT            NOT NULL,
        DirectiveType          VARCHAR(30)    NOT NULL, -- See | SeeAlso | OmitCode | CodeAlso | Subcategory
        SourceColumn           VARCHAR(30)    NOT NULL DEFAULT '',
        RawDirectiveText       NVARCHAR(1000) NOT NULL,
        TargetText             NVARCHAR(500)  NOT NULL DEFAULT N'',
        ParseStatus            VARCHAR(30)    NOT NULL DEFAULT 'Unresolved', -- Resolved | Ambiguous | Unresolved
        TargetSourceId         INT            NULL,
        CandidateTargetIdsJson NVARCHAR(1000) NOT NULL DEFAULT N'[]',
        CONSTRAINT PK_Cm3IndexDirective PRIMARY KEY (DatasetVersionId, SourceId, EdgeSeq)
    );
    CREATE INDEX IX_Cm3IndexDirective_Type ON dbo.Cm3IndexDirective(DatasetVersionId, DirectiveType, ParseStatus);
END
GO

-- 5. CM3 知识库质检问题表
IF OBJECT_ID(N'dbo.Cm3IndexQualityIssue', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Cm3IndexQualityIssue (
        DatasetVersionId BIGINT         NOT NULL REFERENCES dbo.IcdDatasetVersion(Id),
        SourceId         INT            NOT NULL,
        IssueSeq         INT            NOT NULL,
        IssueKind        VARCHAR(50)    NOT NULL,
        Severity         VARCHAR(30)    NOT NULL, -- StructureError | ReviewRequired
        ExcelRow         INT            NOT NULL,
        SourceColumn     VARCHAR(30)    NOT NULL DEFAULT '',
        [Message]        NVARCHAR(1000) NOT NULL,
        EvidenceText     NVARCHAR(1000) NOT NULL DEFAULT N'',
        ReviewStatus     VARCHAR(30)    NOT NULL DEFAULT 'Open',
        CONSTRAINT PK_Cm3IndexQualityIssue PRIMARY KEY (DatasetVersionId, SourceId, IssueSeq)
    );
    CREATE INDEX IX_Cm3IndexQualityIssue_Severity ON dbo.Cm3IndexQualityIssue(DatasetVersionId, Severity, IssueKind);
END
GO
