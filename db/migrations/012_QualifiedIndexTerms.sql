-- 分类正文仅作术语依据，运行时仍以本地完整路径定位。保留输入中的特指、排除及先天限定。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'出血性情况，其他特指的',N'Hemorrhage, hemorrhagic (see also Bleeding)>disease>specified type NEC',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=D69',0),
(N'一般精神科检查，不可归类在他处者',N'Checking (of), Examination (general) (routine) (of) (for)>psychiatric NEC',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=Z00',0),
(N'先天性皮肤赘片',N'Accessory (congenital)>skin tags',N'https://icd.who.int/browse10/2019/en/GetConcept?ConceptId=Q82',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
