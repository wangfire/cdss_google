-- 颊部是副耳的部位亚型，仅提示上位概念，禁止反推耳前部位。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT N'先天性颊部副耳',N'Accessory (congenital)>ear (auricle) (lobe)',N'https://pmc.ncbi.nlm.nih.gov/articles/PMC6177632/',1
WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=N'先天性颊部副耳' AND EnglishPath=N'Accessory (congenital)>ear (auricle) (lobe)');
