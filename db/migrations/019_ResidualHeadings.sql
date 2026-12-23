-- 分类表完整标题与本地路径逐层核准。不得将“其他的”作为通配符或生成裸词。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'脑神经的产伤，其他的',N'Birth>injury>nerve>cranial NEC (except facial)',N'https://klassifikationen.bfarm.de/icd-10-who/kode-suche/htmlamtl2019/block-p10-p15.htm',0),
(N'一般性检查，其他的',N'Checking (of), Examination (general) (routine) (of) (for)>medical (for) (of)>specified NEC',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=Z00',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
