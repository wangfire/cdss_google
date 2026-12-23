-- 并列英文入口只核准完整原词，中文单一译名不能反推限定。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'包茎',N'Paraphimosis, Phimosis (congenital)(due to infection)',N'https://www.msdmanuals.cn/professional/genitourinary-disorders/penile-and-scrotal-disorders/phimosis-and-paraphimosis',0),
(N'忧虑',N'Worries',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=R45',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
