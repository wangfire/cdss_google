-- 同一专业手册的双语图题和正文共同支持表型名称，不推断其病因。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly,ReviewNote)
SELECT * FROM (VALUES
(N'胶样婴儿',N'Collodion baby',N'https://www.msdmanuals.cn/professional/dermatologic-disorders/cornification-disorders/ichthyosis',0,
 N'仅表示出生时的火棉胶样表型，不能据此确认具体遗传病或鱼鳞病分型。')
) s(t,p,u,b,n) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
