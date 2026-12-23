-- 术语定义本身包含发育异常，完整保留先天层和子宫部位。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'始基子宫',N'Immaturity, Premature, Prematurity, Rudimentary>congenital (see also Agenesis)>uterus',N'https://www.cnterm.cn/news/tzgg/202407/P020250909517868581605.pdf#page=68',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
