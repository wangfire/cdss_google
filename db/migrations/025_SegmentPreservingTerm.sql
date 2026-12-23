-- 节段特异表述只能单向提示先天性脊椎腰化，不外推至其他节段。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly,ReviewNote)
SELECT * FROM (VALUES
(N'先天性胸椎腰化',N'Lumbarization, vertebra, congenital',N'https://pdf.hanspub.org/acm20231200000_29169442.pdf#page=3',1,
 N'原文限定胸椎。此节点未细分节段，须核对影像与椎体编号，不能改为骶椎腰化或推断具体椎序。')
) s(t,p,u,b,n) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
