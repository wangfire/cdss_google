-- 仅启用完整诊断与英文父链。双语词名与临床依据分别记录于核查表。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'口蹄疫',N'Disease, diseased - see also Syndrome>foot and mouth',N'https://pmc.ncbi.nlm.nih.gov/articles/PMC81046/',0),
(N'先天性叉状肋',N'Bifurcation (congenital)>rib',N'https://www.xzetyy.cn/html/2025/202506161216.html',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
