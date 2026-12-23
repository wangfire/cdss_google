-- 仅核准完整诊断，方向和器官不得跨路径迁移。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'子宫纵隔',N'Septum, septate (congenital) - see also Anomaly, by site>uterus (see also Double uterus)',N'https://integration.asrm.org/globalassets/_asrm/practice-guidance/practice-guidelines/pdf/mac2021_manuscript.pdf#page=4',1),
(N'阴道纵隔',N'Septum, septate (congenital) - see also Anomaly, by site>vagina',N'https://integration.asrm.org/globalassets/_asrm/practice-guidance/practice-guidelines/pdf/mac2021_manuscript.pdf#page=4',1),
(N'阴道横膈',N'Septum, septate (congenital) - see also Anomaly, by site>vagina',N'https://integration.asrm.org/globalassets/_asrm/practice-guidance/practice-guidelines/pdf/mac2021_manuscript.pdf#page=4',1),
(N'先天性仰趾足',N'Clubfoot, Talipes (congenital)>calcaneus',N'https://www.gxtcmu.edu.cn/tyb/jysjs/ydkfjys/jxyhygl2/kcertydx/content_40971',0)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
