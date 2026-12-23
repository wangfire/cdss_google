-- 仅登记完整名称，不登记可独立指向其他情境的括注。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'面受压[扁脸]',N'Compression, Pressure, Stress>facies',N'https://klassifikationen.bfarm.de/icd-10-who/kode-suche/htmlamtl2019/block-q65-q79.htm',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
