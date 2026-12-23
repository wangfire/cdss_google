-- 独立英文全路径，禁止借同码近邻将牛牙症映射至融合牙。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'牛牙症',N'Taurodontism',N'https://journal.scu.edu.cn/info/1190/20943.htm',0),
(N'腹胀',N'Distension>abdomen',N'https://zxyxh.whuhzzs.com/data/article/zxyxh/preview/pdf/zgzxyjhxhzz-32-11-939.pdf',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
