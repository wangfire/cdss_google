-- 术语与完整路径配对，不写入参考编码。已存在的停用记录不会被重新启用。
SET XACT_ABORT ON;
BEGIN TRANSACTION;
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl)
SELECT * FROM (VALUES
(N'高眼压症',N'Hypertension, Raised (see also Elevated)>ocular',N'https://cs.medjournals.cn/cn/zhyxzz/toc/63936'),
(N'牙酸蚀病',N'Erosion>dental, teeth (due to diet, drugs or vomiting) (idiopathic) (occupational)',N'https://wjw.sz.gov.cn/szcdc/jkjy/jbsy/content/post_12390798.html'),
(N'咬合不正',N'Malocclusion (teeth)',N'https://www.msdmanuals.cn/professional/dental-disorders/symptoms-of-dental-and-oral-disorders/malocclusion'),
(N'沟纹舌',N'Furrowed>tongue',N'https://www.hxkq.org/Html/News/Articles/18093.html'),
(N'颈部副耳',N'Auricle, auricular - see also condition>cervical',N'https://cs.medjournals.cn/article/doi/full/10.3760/cma.j.cn114453-20241030-00276'),
(N'表皮增厚',N'Thickening>epidermal',N'https://jcpu.cpu.edu.cn/article/doi/10.11665/j.issn.1000-5048.2024070302?viewType=HTML'),
(N'空晕病',N'Disease, diseased - see also Syndrome>air (travel)',N'https://yxsj.smmu.edu.cn/cn/article/doi/10.12206/j.issn.1006-0111.202106091?viewType=HTML'),
(N'晕机病',N'Disease, diseased - see also Syndrome>air (travel)',N'https://yxsj.smmu.edu.cn/cn/article/doi/10.12206/j.issn.1006-0111.202106091?viewType=HTML')
) s(t,p,u) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;
