-- 第一卷 ICD第一卷标准诊断 (stuz刘审).xlsx，SSS 表 B 列。由 scopes.py 提取。
-- 仅核实“其他”修饰的区域、肌群与组织范围，不提供编码，也不生成候选。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.VerifiedOtherScope',N'U') IS NULL
    CREATE TABLE dbo.VerifiedOtherScope(
        Region nvarchar(64) NOT NULL, MuscleGroup nvarchar(64) NOT NULL,
        Tissue nvarchar(64) NOT NULL, SourceRow int NOT NULL, Enabled bit NOT NULL DEFAULT 1,
        PRIMARY KEY (Region,MuscleGroup,Tissue));
INSERT dbo.VerifiedOtherScope(Region,MuscleGroup,Tissue,SourceRow)
SELECT * FROM (VALUES
(N'颈',N'',N'血管',235),
(N'腹、下背和骨盆',N'',N'血管',460),
(N'肩和上臂',N'',N'神经',602),
(N'肩和上臂',N'',N'血管',614),
(N'肩和上臂',N'',N'肌肉和肌腱',629),
(N'前臂',N'',N'神经',699),
(N'前臂',N'',N'血管',705),
(N'腕和手',N'',N'神经',841),
(N'腕和手',N'',N'血管',855),
(N'腕和手',N'',N'肌肉和肌腱',891),
(N'髋和大腿',N'',N'神经',952),
(N'髋和大腿',N'',N'血管',963),
(N'小腿',N'',N'神经',1057),
(N'小腿',N'',N'血管',1068),
(N'小腿',N'后部肌群',N'肌肉和肌腱',1071),
(N'小腿',N'',N'肌肉和肌腱',1079),
(N'踝和足',N'',N'神经',1171),
(N'踝和足',N'',N'血管',1180),
(N'踝和足',N'',N'肌肉和肌腱',1200)
) v(Region,MuscleGroup,Tissue,SourceRow)
WHERE NOT EXISTS (SELECT 1 FROM dbo.VerifiedOtherScope s WHERE s.Region=v.Region
    AND s.MuscleGroup=v.MuscleGroup AND s.Tissue=v.Tissue);
COMMIT;
