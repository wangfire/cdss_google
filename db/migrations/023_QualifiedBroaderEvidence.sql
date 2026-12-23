-- 仅保留整词到上位索引的单向关系，不将病程和年龄作为可选词。
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly,ReviewNote)
SELECT * FROM (VALUES
(N'儿童期慢性进行性部分连续性癫痫',N'Epilepsy, epileptic, epilepsia>partialis continua',N'https://www.ncbi.nlm.nih.gov/mesh/68017036',1,
 N'须保留儿童期及慢性进行性病程。本索引未细分年龄及病程，不据此认定为非进展型或推断脑炎。')
) s(t,p,u,b,n) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
