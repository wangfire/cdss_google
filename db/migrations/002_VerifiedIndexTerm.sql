SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.VerifiedIndexTerm','U') IS NULL
 CREATE TABLE dbo.VerifiedIndexTerm(
 Term nvarchar(150) NOT NULL, EnglishPath nvarchar(600) NOT NULL,
 SourceUrl nvarchar(2048) NOT NULL, Enabled bit NOT NULL DEFAULT 1,
 PRIMARY KEY NONCLUSTERED(Term,EnglishPath));
-- 保留管理员修改及停用状态
INSERT dbo.VerifiedIndexTerm(Term,EnglishPath,SourceUrl)
SELECT * FROM (VALUES
(N'龋病',N'Caries>dental, tooth, teeth',N'https://kyxuebao.kmmu.edu.cn/cn/article/doi/10.12259/j.issn.2095-610X.S20260117'),
(N'冻结肩',N'Frozen, Congelation (see also Effect, adverse, cold)>shoulder',N'https://aike.smu.edu.cn/pluginfile.php/289301/mod_resource/content/0/%E8%80%81%E5%B9%B4%E8%BF%90%E5%8A%A8%E7%B3%BB%E7%BB%9F%E5%B8%B8%E8%A7%81%E7%96%BE%E7%97%85%E5%8F%8A%E6%85%A2%E6%80%A7%E7%96%BC%E7%97%9B%E7%9A%84%E7%89%A9%E7%90%86%E6%B2%BB%E7%96%97%20.pdf#page=34'),
(N'干槽症',N'Dry, dryness - see also condition>socket (teeth)',N'https://jzmu2h.jzmu.edu.cn/__local/8/D6/A7/7B8EB3EE5E709C4B5CE29F180EE_7FC39001_1CF403.pdf#page=130'),
(N'鸡胸',N'Pectus, Thorax, thoracic - see also condition>carinatum (congenital)',N'https://ccj.pku.edu.cn/article/info?aid=250828840'),
(N'纹身',N'Tattoo (mark)',N'https://www.msdmanuals.cn/professional/multimedia/image/contact-dermatitis-tattoo'),
(N'酮症',N'Ketosis NEC',N'https://www.femh.org.tw/magazine/mpdf/201908.pdf#page=7'),
(N'多趾',N'Polydactylism, polydactyly',N'https://www.qk.sjtu.edu.cn/jter/CN/10.3969/j.issn.1673-0364.2019.04.004'),
(N'恋童症',N'Pederosis, Pedophilia',N'https://www.msdmanuals.cn/home/mental-health-disorders/paraphilias-and-paraphilic-disorders/pedophilic-disorder'),
(N'脑桥中央髓鞘溶解症',N'Myelinolysis, pontine, central',N'https://www.btch.edu.cn/ksdh/nkb/sjnk/jkjy_sjnk/bc1c19fe936c46b6bbf046687813a9f8.htm'),
(N'儿童良性癫痫伴中央颞区棘波',N'Epilepsy, epileptic, epilepsia>childhood (benign) (with)>centrotemporal EEG spikes',N'https://caae.org.cn/Public/Uploads/20210714/video/60ee79a8a8c61.pdf#page=59'),
(N'肠鸣音消失',N'Absence, Deletion, Depletion, Loss (of), Missing (organ or part) (complete or partial)>bowel sounds',N'https://www.dayi.org.cn/symptom/1143113')
,(N'诞生牙',N'Natal tooth, teeth',N'https://wjw.beijing.gov.cn/bmfw_20143/jkzs/jksh/202505/t20250509_4085963.html'),
(N'双阑尾',N'Duplex, duplication - see also Accessory>appendix (and cecum)',N'https://lcjz.whuhzzs.com/article/doi/10.13201/j.issn.1009-5918.2015.01.027'),
(N'手汗症',N'Hyperhidrosis, hyperidrosis>localized',N'https://news.smu.edu.cn/info/1013/118356.htm')
) s(t,p,u) WHERE NOT EXISTS(SELECT 1 FROM dbo.VerifiedIndexTerm WHERE Term=s.t AND EnglishPath=s.p);
COMMIT;

