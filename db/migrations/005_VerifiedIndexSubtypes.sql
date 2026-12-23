-- 旧称等价与上位关系分开，保留家族性、年龄和部位限定。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl,BroaderOnly)
SELECT * FROM (VALUES
(N'良性家族性新生儿癫痫',N'Convulsions, Fit (idiopathic) (see also Seizure)>newborn>benign (familial)',N'https://www.caae.org.cn/Public/Uploads/20220614/video/62a84e2082709.pdf#page=24',0),
(N'先天性卷曲耳',N'Distortion (congenital)>ear (auricle) (external)',N'https://www.nhc.gov.cn/wjw/c100378/202210/db6de17358944c8b9b270d1412d9bf62/files/1732871385002_39239.pdf#page=20',1),
(N'先天性杯状耳',N'Distortion (congenital)>ear (auricle) (external)',N'https://xb.xzhmu.edu.cn/cn/article/pdf/preview/20002003014jinpeisheng.pdf#page=1',1),
(N'杯状耳',N'Distortion (congenital)>ear (auricle) (external)',N'https://xb.xzhmu.edu.cn/cn/article/pdf/preview/20002003014jinpeisheng.pdf#page=1',1)
) s(t,p,u,b) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
