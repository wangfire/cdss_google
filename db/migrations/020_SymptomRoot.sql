-- 仅核准完整的独立症状，不将同形子节点的产科或人格障碍父项带入。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'乏力',N'Weak, weakness',N'https://www.cnterm.cn/news/tzgg/202510/P020251024336273605879.pdf#page=71',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
