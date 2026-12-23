-- 整词异译，不按字形或器官替换。保留原索引英文路径和来源。
-- 钩甲对应 MSD 同一专业章节的 Onychogryphosis，不取下一节剔甲癖。
-- 佩伦涅为中国男科学杂志共识简介中的异名，另核 MSD 全文及索引 27034 的方括注。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'钩甲',N'Onychogryphosis, onychogryposis',N'https://www.msdmanuals.cn/professional/dermatologic-disorders/nail-disorders/nail-trauma',0),
(N'佩伦涅病',N'Peyronie''s disease',N'https://www.medsci.cn/guideline/show_article.do?id=6795c1c00399688b',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
