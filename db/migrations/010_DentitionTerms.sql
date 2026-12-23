-- 牙列限定保留在完整输入，不将通用出牙节点作为任意牙列、任意时相的同义词。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'恒牙早萌',N'Dentition (syndrome)>premature',N'https://www.sath.cn/m/jbyzz/35.html',1),
(N'乳牙晚出',N'Dentition (syndrome)>delayed, retarded',N'https://www.medtrib.cn/post/detail/5d3c4dbc-2371-4f17-bd95-2d45539987ff',1)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
