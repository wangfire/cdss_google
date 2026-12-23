-- 国家卫健委病名表第118、119项。病原体词典先将“布氏杆菌”规范为“布氏菌”。
-- 种名对照见 https://www.mofcom.gov.cn/cms_files/filemanager/600926013/attach/202511/5c943b89dfbc47ac84bc47aeabb77da9.pdf#page=35
-- 仅登记完整诊断及英文父链，不将动物名注册为全局同义词。
INSERT dbo.VerifiedIndexTerm(Term, EnglishPath, SourceUrl, BroaderOnly)
SELECT s.Term, s.EnglishPath,
       N'https://www.nhc.gov.cn/yzygj/c100068/202307/ae25b114937a45518981ee3de044d66b/files/1732873518368_75598.pdf#page=14', 0
FROM (VALUES
    (N'羊布氏菌病', N'Brucella, brucellosis (infection)>melitensis'),
    (N'牛布氏菌病', N'Brucella, brucellosis (infection)>abortus')
) s(Term, EnglishPath)
WHERE NOT EXISTS (SELECT 1 FROM dbo.VerifiedIndexTerm v WHERE v.Term=s.Term AND v.EnglishPath=s.EnglishPath);
