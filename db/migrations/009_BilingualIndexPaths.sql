-- 同名或近义概念只有在完整父链相符时才可使用。来源与对应外文正文见专项核查表。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'低眼压症',N'Hypotonia, hypotonicity, hypotony>eye',N'https://html.rhhz.net/WHDXXBYXB/html/b0a6725f-82fe-40b0-92fa-1f0c9b083cec.htm',0),
(N'残根',N'Retention, retained>dental root',N'https://www.nhc.gov.cn/wjw/c100378/202210/db6de17358944c8b9b270d1412d9bf62/files/1732871384573_61025.pdf#page=2',0),
(N'中央轴空病',N'Disease, diseased - see also Syndrome>central core',N'https://www.msdmanuals.cn/home/children-s-health-issues/muscular-dystrophies-and-related-disorders/congenital-myopathies',0),
(N'多微小轴空病',N'Disease, diseased - see also Syndrome>multicore',N'https://medlineplus.gov/genetics/condition/multiminicore-disease/',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
