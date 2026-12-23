-- 双语教材给出完整术语，严格绑定角膜子节点，不能单独使用多义主词。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'角膜斑翳',N'Macula>cornea, corneal',N'https://zenodo.org/records/14287127/files/%E4%BA%94%E5%B9%B4%E5%88%B6%E7%AC%AC%E5%8D%81%E8%BD%AE28%20%E7%9C%BC%E7%A7%91%E5%AD%A6%EF%BC%88%E7%AC%AC10%E7%89%88%EF%BC%89.%E8%8C%83%E5%85%88%E7%BE%A4%EF%BC%8C%E9%A2%9C%E5%8D%8E.%E4%BA%BA%E6%B0%91%E5%8D%AB%E7%94%9F%E5%87%BA%E7%89%88%E7%A4%BE-2024%5BISBN%C2%A09787117366540%5D.pdf?download=1#page=108',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
