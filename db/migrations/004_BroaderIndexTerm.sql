-- 上位关系只能对完整诊断生效，不能当同义词扩展。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.VerifiedIndexTerm','BroaderOnly') IS NULL
 ALTER TABLE dbo.VerifiedIndexTerm ADD BroaderOnly bit NOT NULL DEFAULT 0;
GO
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'对半甲',N'Discoloration, nails',N'https://www.msdmanuals.cn/home/skin-disorders/nail-disorders/deformities-dystrophies-and-discoloration-of-the-nails',1),
(N'黑甲和褐甲',N'Discoloration, nails',N'https://dermnetnz.org/topics/melanonychia',1),
(N'绿色条纹甲',N'Discoloration, nails',N'https://pubmed.ncbi.nlm.nih.gov/38879229/',1),
(N'特里甲',N'Discoloration, nails',N'https://www.msdmanuals.com/home/multimedia/image/terry-nails',1),
(N'天蓝甲半月',N'Discoloration, nails',N'https://pmc.ncbi.nlm.nih.gov/articles/PMC4857817/',1),
(N'红色甲半月',N'Discoloration, nails',N'https://pubmed.ncbi.nlm.nih.gov/42526600/',1),
(N'米斯线',N'Leukonychia, Leukopathia unguium (punctata) (striata)',N'https://www.msdmanuals.com/home/multimedia/image/mees-lines-leukonychia-striata',1)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
