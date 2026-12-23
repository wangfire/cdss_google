-- 只收录分类表的完整其他项。术语定义限定于产程期间，不派生为裸词。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly,ReviewNote)
SELECT * FROM (VALUES
(N'宫缩乏力，其他的',N'Disability, Inertia>uterus, uterine during labor',N'https://www.cnterm.cn/news/tzgg/202407/P020250909517868581605.pdf#page=117',0,
 N'仅按产程期间的其他项复核。须排除原发性、继发性宫缩乏力及宫缩乏力性产后出血，不能凭此推定分娩方式。')
) s(t,p,u,b,n) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
