-- 完整译名只指向疾病根；不能由疾病名称推断器官表现或双码。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'巴藤病',N'Batten(-Mayou) disease',N'https://shb.cas.cn/kydt2024/kjjz2024/201607/t20160712_4639422.html',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
