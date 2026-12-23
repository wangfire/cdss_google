-- 第一卷 SSS 表中文组织词对照第三卷同一组织分支的中英文原词。
-- 只提供节点释义，不产生编码、整诊断替换或反向同义词。来源页仅作交叉核对。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.VerifiedTissueTerm', N'U') IS NULL
    CREATE TABLE dbo.VerifiedTissueTerm (
        Tissue nvarchar(32) NOT NULL, ChineseHead nvarchar(64) NOT NULL,
        EnglishHead nvarchar(100) NOT NULL, Surface nvarchar(64) NOT NULL,
        SourceUrl nvarchar(400) NOT NULL, Enabled bit NOT NULL DEFAULT 1,
        PRIMARY KEY (Tissue, ChineseHead, EnglishHead)
    );
INSERT dbo.VerifiedTissueTerm (Tissue,ChineseHead,EnglishHead,Surface,SourceUrl)
SELECT * FROM (VALUES
(N'血管',N'桡骨动脉',N'radial artery',N'桡动脉',N'https://gesund.bund.de/en/icd-code-suche/s55-1'),
(N'血管',N'浅静脉',N'superficial vein',N'浅表静脉',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S46'),
(N'肌',N'内',N'intrinsic',N'内在肌',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S93'),
(N'神经',N'坐骨大孔',N'sciatic',N'坐骨',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S76'),
(N'神经',N'腓侧',N'peroneal',N'腓',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S83'),
(N'神经',N'颅',N'cranial',N'脑',N'https://gesund.bund.de/en/icd-code-suche/s04-9'),
(N'血管',N'臂',N'arm, brachial',N'肱',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S46'),
(N'血管',N'胫骨动脉',N'tibial artery',N'胫动脉',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S83'),
(N'血管',N'腓侧动脉',N'peroneal artery',N'腓动脉',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=S83')
) v(Tissue,ChineseHead,EnglishHead,Surface,SourceUrl)
WHERE NOT EXISTS (SELECT 1 FROM dbo.VerifiedTissueTerm t WHERE t.Tissue=v.Tissue AND
    t.ChineseHead=v.ChineseHead AND t.EnglishHead=v.EnglishHead);
COMMIT;
