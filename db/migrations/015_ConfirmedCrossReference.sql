-- 英文主词有直接编码，另见路径可交叉复核，不以同码替代术语。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'巨乳症',N'Macromastia (see also Hypertrophy, breast)',N'https://www.qk.sjtu.edu.cn/jscp/CN/10.16139/j.1007-9610.a1578',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
