using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;

namespace ICD.Engine.Application.Models;

/// <summary>
/// 默认医学词典、同义词、主导词扩展、复合语义展开及条件节点种子定义。
/// 用于首次自动落库到 dbo.MedicalTerm / dbo.MedicalTermMapping（TERM-DICT-V1.0），
/// 同时作为无数据库纯单元测试场景的内存回退基线。
/// </summary>
public static class DefaultMedicalDictionarySeed
{
    public const string DefaultDictVersionCode = "TERM-DICT-V1.0";

    public sealed record CompoundSeedRule(
        string SourceKey,
        string TargetDimension,
        string SurfaceText,
        string NormalizedValue,
        string TargetConceptId,
        string RelationType,
        string SourceTag,
        decimal ConfidenceWeight = 0.99m,
        string? TaxonClass = null,
        string? ContextConstraint = null);

    public sealed record LeadTermAliasSeed(
        string SourceKey,
        string TargetIndexText,
        decimal ConfidenceWeight,
        string? ContextConstraint = null);

    public sealed record ConditionalNodeSeed(
        string SourceKey,
        string TargetNodeName);

    public static IReadOnlyList<MedicalTermRuntime> Terms { get; } =
    [
        // 核心疾病（最长匹配优先）
        new("继发性肺结核", "CoreDisease", "肺结核", "TB_PULMONARY_SECONDARY", 120),
        new("肾小管间质疾患", "CoreDisease", "肾小管间质病", "DIS_TUBULOINTERSTITIAL", 120),
        new("肾小管间质病", "CoreDisease", "肾小管间质病", "DIS_TUBULOINTERSTITIAL", 120),
        new("肺干酪性结核", "CoreDisease", "肺结核", "TB_PULMONARY_CASEOUS", 115),
        new("肺结核瘤", "CoreDisease", "结核瘤", "TB_PULMONARY_TUBERCULOMA", 118),
        new("玻璃体综合征", "CoreDisease", "玻璃体综合征", "DIS_VITREOUS_SYNDROME", 120),
        new("食物中毒", "CoreDisease", "食物中毒", "DIS_FOOD_POISONING", 120),
        new("细菌性痢疾", "CoreDisease", "细菌性痢疾", "DIS_BACILLARY_DYSENTERY", 115),
        new("肺结核", "CoreDisease", "肺结核", "TB_PULMONARY", 110),
        new("支气管炎", "CoreDisease", "支气管炎", "DIS_BRONCHITIS", 110),
        new("局部过敏", "CoreDisease", "局部过敏", "DIS_LOCAL_ALLERGY", 115),
        new("过敏性休克", "CoreDisease", "过敏性休克", "DIS_ANAPHYLAXIS", 120),
        new("疱疹感染", "CoreDisease", "疱疹感染", "DIS_HERPES_INFECTION", 115),
        new("伤口感染", "CoreDisease", "伤口感染", "DIS_WOUND_INFECTION", 115),
        new("切口感染", "CoreDisease", "切口感染", "DIS_INCISION_INFECTION", 115),
        new("小肠结肠炎", "CoreDisease", "小肠结肠炎", "DIS_ENTEROCOLITIS", 105),
        new("小肠炎", "CoreDisease", "小肠炎", "DIS_ENTERITIS", 110),
        new("胃肠炎", "CoreDisease", "胃肠炎", "DIS_GASTROENTERITIS", 110),
        new("结肠炎", "CoreDisease", "结肠炎", "DIS_COLITIS", 105),
        new("脓毒败血症", "CoreDisease", "败血症", "DIS_SEPSIS", 120),
        new("脓毒血症", "CoreDisease", "败血症", "DIS_SEPSIS", 118),
        new("败血症", "CoreDisease", "败血症", "DIS_SEPSIS", 115),
        new("脓毒症", "CoreDisease", "脓毒症", "DIS_SEPSIS", 115),
        new("副伤寒", "CoreDisease", "副伤寒", "DIS_PARATYPHOID", 110),
        new("伤寒", "CoreDisease", "伤寒", "DIS_TYPHOID", 105),
        new("肠炎", "CoreDisease", "肠炎", "DIS_ENTERITIS", 100),
        new("菌痢", "CoreDisease", "细菌性痢疾", "DIS_BACILLARY_DYSENTERY", 100),
        new("痢疾", "CoreDisease", "痢疾", "DIS_DYSENTERY", 95),
        new("结核", "CoreDisease", "结核", "DIS_TUBERCULOSIS", 95),
        new("肺炎", "CoreDisease", "肺炎", "DIS_PNEUMONIA", 100),
        new("感染", "CoreDisease", "感染", "DIS_INFECTION", 90),
        new("瘢痕", "CoreDisease", "瘢痕", "DIS_SCAR", 100),
        new("过敏", "CoreDisease", "过敏", "DIS_ALLERGY", 95),
        new("变态反应", "CoreDisease", "变态反应", "DIS_ALLERGY", 95),
        new("疱疹", "CoreDisease", "疱疹", "DIS_HERPES", 95),
        new("综合征", "CoreDisease", "综合征", "DIS_SYNDROME", 90),
        new("皮炎", "CoreDisease", "皮炎", "DIS_DERMATITIS", 95),
        new("腹泻", "CoreDisease", "腹泻", "DIS_DIARRHEA", 95),
        // 高频通用临床别名补充
        new("兔热病", "CoreDisease", "土拉菌病", "DIS_TULAREMIA", 115),
        new("小袋纤毛虫病", "CoreDisease", "小袋虫病", "DIS_BALANTIDIASIS", 115),
        new("脑脊髓膜炎", "CoreDisease", "脑膜炎", "DIS_MENINGITIS", 105),
        new("压疮", "CoreDisease", "褥疮", "DIS_DECUBITUS", 105),
        new("褥疮", "CoreDisease", "褥疮", "DIS_DECUBITUS", 105),
        // 临床高发疾病与边际短语补齐（优先于低优先级单字/短根）
        new("瘢痕疙瘩性芽生菌病", "CoreDisease", "瘢痕疙瘩性芽生菌病", "DIS_KELOID_BLASTOMYCOSIS", 130),
        new("脑膜炎球菌血症", "CoreDisease", "脑膜炎球菌血症", "DIS_MENINGOCOCCEMIA", 130),
        new("曲霉菌病", "CoreDisease", "曲霉病", "DIS_ASPERGILLOSIS", 122),
        new("曲霉病", "CoreDisease", "曲霉病", "DIS_ASPERGILLOSIS", 120),
        new("念珠菌病", "CoreDisease", "念珠菌病", "DIS_CANDIDIASIS", 120),
        new("放线菌病", "CoreDisease", "放线菌病", "DIS_ACTINOMYCOSIS", 120),

        // 临床分型与高覆盖前缀
        new("阿米巴性感染", "CoreDisease", "阿米巴病", "DIS_AMEBIASIS", 118),
        new("阿米巴感染", "CoreDisease", "阿米巴病", "DIS_AMEBIASIS", 118),

        // 解剖部位
        new("脉络膜视网膜", "AnatomicalSite", "脉络膜视网膜", "SITE_CHORIORETINAL", 110),
        new("视网膜", "AnatomicalSite", "视网膜", "SITE_RETINA", 105),
        new("玻璃体", "AnatomicalSite", "玻璃体", "SITE_VITREOUS", 105),
        new("上呼吸道", "AnatomicalSite", "上呼吸道", "SITE_UPPER_RESP", 105),
        new("假声带", "AnatomicalSite", "假声带", "SITE_FALSE_VOCAL_CORD", 118),
        new("声带", "AnatomicalSite", "声带", "SITE_VOCAL_CORD", 110),
        new("肠道", "AnatomicalSite", "肠道", "SITE_INTESTINE", 100),
        new("肠", "AnatomicalSite", "肠道", "SITE_INTESTINE", 80),
        new("肺", "AnatomicalSite", "肺", "SITE_LUNG", 95),
        new("胸腔内", "AnatomicalSite", "胸腔内", "SITE_INTRATHORACIC", 110),
        new("眼", "AnatomicalSite", "眼", "SITE_EYE", 90),

        // 病原体与亚型（含生物大类 TaxonClass）
        new("猪霍乱沙门菌", "Pathogen", "沙门菌", "PATH_SALMONELLA_CHOLERAESUIS", 120, "Bacteria"),
        new("鼠伤寒沙门菌", "Pathogen", "沙门菌", "PATH_SALMONELLA_TYPHIMURIUM", 120, "Bacteria"),
        new("亚利桑那芽胞杆菌", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 122, "Bacteria"),
        new("亚利桑那芽孢杆菌", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 122, "Bacteria"),
        new("亚利桑那沙门菌", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 120, "Bacteria"),
        new("亚利桑那菌", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 118, "Bacteria"),
        new("沙门菌", "Pathogen", "沙门菌", "PATH_SALMONELLA", 105, "Bacteria"),
        new("猪霍乱", "PathogenSubtype", "猪霍乱", "SUB_CHOLERAESUIS", 105),
        new("鼠伤寒", "PathogenSubtype", "鼠伤寒", "SUB_TYPHIMURIUM", 115),
        new("亚利桑那", "PathogenSubtype", "亚利桑那", "SUB_ARIZONAE", 115),
        new("大肠埃希氏菌", "Pathogen", "大肠杆菌", "PATH_ECOLI", 112, "Bacteria"),
        new("大肠埃希菌", "Pathogen", "大肠杆菌", "PATH_ECOLI", 112, "Bacteria"),
        new("大肠杆菌", "Pathogen", "大肠杆菌", "PATH_ECOLI", 110, "Bacteria"),
        new("肺炎链球菌", "Pathogen", "肺炎链球菌", "PATH_STREP_PNEUMO", 110, "Bacteria"),
        new("肺炎球菌性", "Pathogen", "肺炎链球菌", "PATH_STREP_PNEUMO", 112, "Bacteria"),
        new("肺炎球菌", "Pathogen", "肺炎链球菌", "PATH_STREP_PNEUMO", 110, "Bacteria"),
        new("无乳链球菌", "PathogenSubtype", "无乳链球菌", "SUB_STREPTOCOCCUS_AGALACTIAE", 122, "Bacteria"),
        new("链球菌性", "Pathogen", "链球菌", "PATH_STREPTOCOCCUS", 108, "Bacteria"),
        new("链球菌", "Pathogen", "链球菌", "PATH_STREPTOCOCCUS", 105, "Bacteria"),
        new("凝固酶阴性葡萄球菌", "PathogenSubtype", "凝固酶阴性葡萄球菌", "SUB_STAPHYLOCOCCUS_CNS", 122, "Bacteria"),
        new("葡萄球菌", "Pathogen", "葡萄球菌", "PATH_STAPHYLOCOCCUS", 105, "Bacteria"),
        new("志贺菌", "Pathogen", "志贺菌", "PATH_SHIGELLA", 105, "Bacteria"),
        new("志贺痢疾杆菌", "PathogenSubtype", "痢疾杆菌", "SUB_DYSENTERIAE", 124, "Bacteria"),
        new("痢疾志贺菌", "PathogenSubtype", "痢疾杆菌", "SUB_DYSENTERIAE", 122, "Bacteria"),
        new("痢疾杆菌", "PathogenSubtype", "痢疾杆菌", "SUB_DYSENTERIAE", 120, "Bacteria"),
        new("弗氏志贺菌", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 124, "Bacteria"),
        new("福氏志贺菌", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 122, "Bacteria"),
        new("福氏", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 118, "Bacteria"),
        new("弗氏", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 120, "Bacteria"),
        new("波氏志贺菌", "PathogenSubtype", "波氏", "SUB_BOYDII", 124, "Bacteria"),
        new("鲍氏志贺菌", "PathogenSubtype", "波氏", "SUB_BOYDII", 122, "Bacteria"),
        new("鲍氏", "PathogenSubtype", "波氏", "SUB_BOYDII", 118, "Bacteria"),
        new("波氏", "PathogenSubtype", "波氏", "SUB_BOYDII", 120, "Bacteria"),
        new("宋内志贺菌", "PathogenSubtype", "宋内", "SUB_SONNEI", 124, "Bacteria"),
        new("宋内", "PathogenSubtype", "宋内", "SUB_SONNEI", 120, "Bacteria"),
        new("厌氧菌", "Pathogen", "厌氧菌", "PATH_ANAEROBE", 105, "Bacteria"),
        new("肠病毒", "Pathogen", "肠病毒", "PATH_ENTEROVIRUS", 110, "Virus"),
        new("疱疹病毒", "Pathogen", "疱疹病毒", "PATH_HERPESVIRUS", 110, "Virus"),
        new("肠致病性", "PathogenSubtype", "肠致病性", "SUB_ENTEROPATHOGENIC", 110),
        new("肠毒性", "PathogenSubtype", "肠毒性", "SUB_ENTEROTOXIGENIC", 110),
        new("肠出血性", "PathogenSubtype", "肠出血性", "SUB_ENTEROHEMORRHAGIC", 110),
        new("肠侵袭性", "PathogenSubtype", "肠侵袭性", "SUB_ENTEROINVASIVE", 110),
        new("肠集合性", "PathogenSubtype", "肠集合性", "SUB_ENTEROAGGREGATIVE", 110),
        new("肠粘附性", "PathogenSubtype", "肠粘附性", "SUB_ENTEROADHESIVE", 110),
        new("产气肠杆菌", "Pathogen", "产气肠杆菌", "PATH_ENTEROBACTER_AEROGENES", 122, "Bacteria"),
        new("产气气杆菌", "Pathogen", "产气肠杆菌", "PATH_ENTEROBACTER_AEROGENES", 122, "Bacteria"),
        new("产气杆菌", "Pathogen", "产气肠杆菌", "PATH_ENTEROBACTER_AEROGENES", 120, "Bacteria"),
        new("金黄色葡萄球菌", "PathogenSubtype", "金黄色葡萄球菌", "SUB_STAPHYLOCOCCUS_AUREUS", 124, "Bacteria"),
        new("葡萄球菌性", "Pathogen", "葡萄球菌", "PATH_STAPHYLOCOCCUS", 118, "Bacteria"),
        new("变形杆菌", "Pathogen", "变形杆菌", "PATH_PROTEUS", 120, "Bacteria"),
        new("绿脓杆菌", "Pathogen", "铜绿假单胞菌", "PATH_PSEUDOMONAS_AERUGINOSA", 122, "Bacteria"),
        new("铜绿假单胞菌", "Pathogen", "铜绿假单胞菌", "PATH_PSEUDOMONAS_AERUGINOSA", 120, "Bacteria"),
        new("副溶血弧菌", "Pathogen", "副溶血弧菌", "PATH_VIBRIO_PARAHEMOLYTICUS", 120, "Bacteria"),
        new("副溶血性弧菌", "Pathogen", "副溶血弧菌", "PATH_VIBRIO_PARAHEMOLYTICUS", 120, "Bacteria"),
        new("吡邻单胞菌", "Pathogen", "吡邻单胞菌", "PATH_PLESIOMONAS", 120, "Bacteria"),
        new("嗜水气单胞菌", "Pathogen", "嗜水气单胞菌", "PATH_AEROMONAS", 120, "Bacteria"),
        new("小肠结肠炎耶尔森菌", "PathogenSubtype", "小肠结肠炎耶尔森菌", "SUB_YERSINIA_ENTEROCOLITICA", 124, "Bacteria"),
        new("小肠结肠耶尔森菌", "PathogenSubtype", "小肠结肠炎耶尔森菌", "SUB_YERSINIA_ENTEROCOLITICA", 124, "Bacteria"),
        new("耶尔森菌", "Pathogen", "耶尔森菌", "PATH_YERSINIA", 115, "Bacteria"),
        new("假结核耶尔森菌", "PathogenSubtype", "假结核耶尔森菌", "SUB_YERSINIA_PSEUDOTUBERCULOSIS", 118, "Bacteria"),
        new("鼠疫耶尔森菌", "PathogenSubtype", "鼠疫耶尔森菌", "SUB_YERSINIA_PESTIS", 118, "Bacteria"),
        new("艰难梭状芽孢杆菌", "PathogenSubtype", "艰难梭状芽孢杆菌", "SUB_CLOSTRIDIUM_DIFFICILE", 124, "Bacteria"),
        new("难辨梭状芽孢杆菌", "PathogenSubtype", "艰难梭状芽孢杆菌", "SUB_CLOSTRIDIUM_DIFFICILE", 124, "Bacteria"),
        new("难辨梭状芽胞杆菌", "PathogenSubtype", "艰难梭状芽孢杆菌", "SUB_CLOSTRIDIUM_DIFFICILE", 124, "Bacteria"),
        new("艰难梭菌", "PathogenSubtype", "艰难梭状芽孢杆菌", "SUB_CLOSTRIDIUM_DIFFICILE", 124, "Bacteria"),
        new("梭状芽胞杆菌", "Pathogen", "梭状芽胞杆菌", "PATH_CLOSTRIDIUM", 112, "Bacteria"),
        new("假膜性", "ClinicalSubtype", "假膜性", "CLIN_PSEUDOMEMBRANOUS", 118),
        new("肠道病原性大肠杆菌", "PathogenSubtype", "肠致病性", "SUB_ENTEROPATHOGENIC", 124, "Bacteria"),
        new("肠病原性大肠杆菌", "PathogenSubtype", "肠致病性", "SUB_ENTEROPATHOGENIC", 124, "Bacteria"),
        new("肠致病性大肠杆菌", "PathogenSubtype", "肠致病性", "SUB_ENTEROPATHOGENIC", 122, "Bacteria"),
        new("肠毒性大肠杆菌", "PathogenSubtype", "肠毒性", "SUB_ENTEROTOXIGENIC", 122, "Bacteria"),
        new("肠出血性大肠杆菌", "PathogenSubtype", "肠出血性", "SUB_ENTEROHEMORRHAGIC", 122, "Bacteria"),
        new("肠侵袭性大肠杆菌", "PathogenSubtype", "肠侵袭性", "SUB_ENTEROINVASIVE", 122, "Bacteria"),
        new("肠集合性大肠杆菌", "PathogenSubtype", "肠集合性", "SUB_ENTEROAGGREGATIVE", 122, "Bacteria"),
        new("肠粘附性大肠杆菌", "PathogenSubtype", "肠粘附性", "SUB_ENTEROADHESIVE", 122, "Bacteria"),
        new("肠道病原性", "PathogenSubtype", "肠致病性", "SUB_ENTEROPATHOGENIC", 114),
        new("肠病原性", "PathogenSubtype", "肠致病性", "SUB_ENTEROPATHOGENIC", 112),
        new("古典生物型", "PathogenSubtype", "古典生物型", "BIOVAR_CLASSICAL", 115),
        new("霍乱生物型", "PathogenSubtype", "霍乱生物型", "BIOVAR_CLASSICAL", 115),
        new("古典型", "PathogenSubtype", "古典型", "BIOVAR_CLASSICAL", 110),
        new("埃尔托生物型", "PathogenSubtype", "埃尔托生物型", "BIOVAR_ELTOR", 115),
        new("埃尔托型", "PathogenSubtype", "埃尔托生物型", "BIOVAR_ELTOR", 110),
        new("布氏杆菌性", "Pathogen", "布氏菌", "PATH_BRUCELLA", 115, "Bacteria"),
        new("布鲁氏菌性", "Pathogen", "布氏菌", "PATH_BRUCELLA", 115, "Bacteria"),
        new("布鲁杆菌性", "Pathogen", "布氏菌", "PATH_BRUCELLA", 115, "Bacteria"),
        new("布氏杆菌", "Pathogen", "布氏菌", "PATH_BRUCELLA", 110, "Bacteria"),
        new("布鲁氏菌", "Pathogen", "布氏菌", "PATH_BRUCELLA", 110, "Bacteria"),
        new("布鲁杆菌", "Pathogen", "布氏菌", "PATH_BRUCELLA", 110, "Bacteria"),
        new("布氏菌", "Pathogen", "布氏菌", "PATH_BRUCELLA", 105, "Bacteria"),
        new("肺炎克雷伯杆菌", "PathogenSubtype", "肺炎克雷伯杆菌", "SUB_KLEBSIELLA_PNEUMONIAE", 125, "Bacteria"),
        new("肺炎克雷伯菌", "PathogenSubtype", "肺炎克雷伯杆菌", "SUB_KLEBSIELLA_PNEUMONIAE", 125, "Bacteria"),
        new("肺炎支原体", "PathogenSubtype", "肺炎支原体", "SUB_MYCOPLASMA_PNEUMONIAE", 125, "Bacteria"),
        new("曲霉菌", "Pathogen", "曲霉", "PATH_ASPERGILLUS", 115, "Fungus"),
        new("曲霉", "Pathogen", "曲霉", "PATH_ASPERGILLUS", 112, "Fungus"),
        new("念珠菌", "Pathogen", "念珠菌", "PATH_CANDIDA", 115, "Fungus"),
        new("细菌", "Pathogen", "细菌", "PATH_BACTERIA", 90, "Bacteria"),

        // 拉丁名 / 英文名菌种词条（迁出原 Parser 顶部硬编码正则）
        new("Salmonella enterica subsp. arizonae", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 126, "Bacteria", "LatinName"),
        new("Salmonella enterica subsp arizonae", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 126, "Bacteria", "LatinName"),
        new("Salmonella typhimurium", "Pathogen", "沙门菌", "PATH_SALMONELLA_TYPHIMURIUM", 125, "Bacteria", "LatinName"),
        new("Salmonella arizonae", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 125, "Bacteria", "LatinName"),
        new("Shigella flexneri", "Pathogen", "志贺菌", "PATH_SHIGELLA", 125, "Bacteria", "LatinName"),
        new("Arizona bacillus", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 122, "Bacteria", "LatinName"),
        new("Typhimurium", "PathogenSubtype", "鼠伤寒", "SUB_TYPHIMURIUM", 120, "Bacteria", "LatinName"),
        new("Arizonae", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 120, "Bacteria", "LatinName"),
        new("Arizona", "Pathogen", "沙门菌", "PATH_SALMONELLA_ARIZONAE", 118, "Bacteria", "LatinName"),
        new("Flexner's", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 120, "Bacteria", "LatinName"),
        new("Flexner’s", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 120, "Bacteria", "LatinName"),
        new("Flexneri", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 120, "Bacteria", "LatinName"),
        new("Flexner", "PathogenSubtype", "弗氏", "SUB_FLEXNERI", 118, "Bacteria", "LatinName"),

        // 形态/临床分型/时间病程/治疗史/耐药
        new("干酪性", "Morphology", "干酪性", "MOD_CASEOUS", 105),
        new("干酪样", "Morphology", "干酪样", "MOD_CASEOUS", 105),
        new("纤维空洞型", "Morphology", "纤维空洞型", "MOD_FIBROCAVITARY", 108),
        new("增殖型", "Morphology", "增殖型", "MOD_PROLIFERATIVE", 105),
        new("浸润型", "Morphology", "浸润型", "MOD_INFILTRATIVE", 105),
        new("空洞型", "Morphology", "空洞型", "MOD_CAVITARY", 105),
        new("结节型", "Morphology", "结节型", "MOD_NODULAR", 105),
        new("亚急性", "TemporalCourse", "亚急性", "TEMP_SUBACUTE", 95),
        new("急性", "TemporalCourse", "急性", "TEMP_ACUTE", 90),
        new("慢性", "TemporalCourse", "慢性", "TEMP_CHRONIC", 100),
        new("黑热病后", "ClinicalSubtype", "黑热病后", "SUB_POST_KALA_AZAR", 125),
        new("其他特指的", "ClinicalSubtype", "其他特指", "MOD_OTHER_SPECIFIED", 120),
        new("其他特指", "ClinicalSubtype", "其他特指", "MOD_OTHER_SPECIFIED", 115),
        new("其他形式的", "ClinicalSubtype", "其他特指", "MOD_OTHER_SPECIFIED", 120),
        new("其他形式", "ClinicalSubtype", "其他特指", "MOD_OTHER_SPECIFIED", 118),
        // 「不定型」= 病原体未分型（如 不定型志贺菌痢疾），语义上不同于「其他特指」
        // （后者指"其他特指的某疾病"）。独立概念隔离影响面，仅用于放行「特指的 NEC」占位分支。
        new("不定型", "ClinicalSubtype", "不定型", "MOD_UNSPECIFIED_TYPE", 118),
        // 部位语义限定词（独立维度 SiteQualifier，严格区分“其他部位 / 特指部位 NEC / 未特指部位”，严禁统一归一化为“其他”）
        new("其他和未特指部位的", "SiteQualifier", "其他和未特指部位", "MOD_OTHER_AND_UNSPECIFIED_SITE", 125),
        new("其他和未特指部位", "SiteQualifier", "其他和未特指部位", "MOD_OTHER_AND_UNSPECIFIED_SITE", 124),
        new("其他特指部位的", "SiteQualifier", "其他部位", "MOD_OTHER_SITE", 123),
        new("其他特指部位", "SiteQualifier", "其他部位", "MOD_OTHER_SITE", 122),
        new("其他部位的", "SiteQualifier", "其他部位", "MOD_OTHER_SITE", 121),
        new("其他部位", "SiteQualifier", "其他部位", "MOD_OTHER_SITE", 120),
        new("单个特指部位", "SiteQualifier", "特指部位", "MOD_SPECIFIED_SITE_NEC", 122),
        new("特指部位 NEC", "SiteQualifier", "特指部位", "MOD_SPECIFIED_SITE_NEC", 122),
        new("特指部位NEC", "SiteQualifier", "特指部位", "MOD_SPECIFIED_SITE_NEC", 122),
        new("特指部位的", "SiteQualifier", "特指部位", "MOD_SPECIFIED_SITE_NEC", 121),
        new("特指部位", "SiteQualifier", "特指部位", "MOD_SPECIFIED_SITE_NEC", 120),
        new("未特指部位的", "SiteQualifier", "未特指部位", "MOD_UNSPECIFIED_SITE", 122),
        new("未特指部位", "SiteQualifier", "未特指部位", "MOD_UNSPECIFIED_SITE", 121),
        new("未特指的部位", "SiteQualifier", "未特指部位", "MOD_UNSPECIFIED_SITE", 121),
        new("部位未特指的", "SiteQualifier", "未特指部位", "MOD_UNSPECIFIED_SITE", 121),
        new("部位未特指", "SiteQualifier", "未特指部位", "MOD_UNSPECIFIED_SITE", 120),
        new("隐匿型", "ClinicalSubtype", "隐匿型", "SUB_OCCULT", 105),
        new("抗生素相关性", "Etiology", "抗生素相关", "ETI_ANTIBIOTIC_ASSOCIATED", 118),
        new("抗生素相关", "Etiology", "抗生素相关", "ETI_ANTIBIOTIC_ASSOCIATED", 115),
        new("抗菌药物相关", "Etiology", "抗生素相关", "ETI_ANTIBIOTIC_ASSOCIATED", 115),
        new("初治", "TreatmentHistory", "初治", "TX_INITIAL", 105),
        new("复治", "TreatmentHistory", "复治", "TX_RETREATMENT", 105),
        new("单耐药", "DrugResistance", "单耐药", "RES_MONO", 105),
        new("多耐药", "DrugResistance", "多耐药", "RES_MULTI", 105),
        new("耐多药", "DrugResistance", "耐多药", "RES_MDR", 105),
        new("广泛耐药", "DrugResistance", "广泛耐药", "RES_XDR", 105),
        new("药物敏感", "DrugSusceptibility", "药物敏感", "SUSC_DRUG_SENSITIVE", 110),

        // 手术/操作/伤口/暴露方式
        new("白内障手术", "Procedure", "白内障手术", "PROC_CATARACT", 115),
        new("白内障", "Procedure", "白内障手术", "PROC_CATARACT", 100),
        new("手术伤口感染", "Procedure", "手术伤口", "SITE_SURGICAL_WOUND", 120),
        new("手术切口感染", "Procedure", "手术切口", "SITE_SURGICAL_WOUND", 120),
        new("手术切口", "Procedure", "手术切口", "SITE_SURGICAL_WOUND", 115),
        new("手术伤口", "Procedure", "手术伤口", "SITE_SURGICAL_WOUND", 115),
        new("术后", "TemporalRelation", "手术后", "TEMP_POSTOP", 100),
        new("手术后", "TemporalRelation", "手术后", "TEMP_POSTOP", 105),
        new("操作后", "TemporalRelation", "操作后", "TEMP_POSTPROC", 105),
        new("药物过量", "Etiology", "过量", "ETI_DRUG_OVERDOSE", 115),
        new("过量", "Etiology", "过量", "ETI_OVERDOSE", 105),
        new("药物", "Etiology", "药物", "SUB_DRUG_UNSPEC", 95),

        // 严重程度通用修饰词（索引中若无分级节点则保留在解析与未映射修饰词中）
        new("大量", "Severity", "大量", "SEV_MASSIVE", 92),
        new("极重度", "Severity", "极重度", "SEV_EXTREME", 92),
        new("重度", "Severity", "重度", "SEV_SEVERE", 92),
        new("中度", "Severity", "中度", "SEV_MODERATE", 92),
        new("轻度", "Severity", "轻度", "SEV_MILD", 92),
        new("剧烈", "Severity", "剧烈", "SEV_SEVERE", 92),
        new("顽固性", "Severity", "顽固性", "SEV_REFRACTORY", 92),
        new("难治性", "Severity", "难治性", "SEV_REFRACTORY", 92),

        // 年龄上下文
        new("新生儿", "NeonatalContext", "新生儿", "CTX_NEONATAL", 110),
        new("婴儿", "NeonatalContext", "婴儿", "CTX_INFANT", 100)
    ];

    public static IReadOnlyDictionary<string, string[]> DefaultIndexSynonyms { get; } =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["肺结核"] = ["结核，结核性", "结核"],
            ["结核"] = ["结核，结核性", "结核"],
            ["肠炎"] = ["肠炎", "小肠炎", "胃肠炎"],
            ["脓毒血症"] = ["败血症"],
            ["脓毒败血症"] = ["败血症"],
            ["脓毒症"] = ["脓毒症", "败血症"],
            ["细菌性痢疾"] = ["细菌性痢疾", "痢疾"],
            ["干酪性"] = ["干酪性", "干酪样"],
            ["浸润型"] = ["浸润型", "浸润性", "浸润"],
            ["浸润性"] = ["浸润性", "浸润型", "浸润"],
            ["空洞型"] = ["空洞型", "空洞性", "空洞"],
            ["空洞性"] = ["空洞性", "空洞型", "空洞"],
            ["结节型"] = ["结节型", "结节性", "结节"],
            ["结节性"] = ["结节性", "结节型", "结节"],
            ["胸腔内"] = ["胸腔内", "胸内"],
            ["胸内"] = ["胸内", "胸腔内"],
            ["肾小管间质病"] = ["肾小管间质病", "肾小管间质"],
            ["局限性"] = ["局限性", "局部性", "局部"],
            ["局部性"] = ["局限性", "局部性", "局部"],
            ["局部感染"] = ["局部感染", "局部性", "局限性"],
            ["感染性"] = ["感染性", "传染性", "感染"],
            ["传染性"] = ["传染性", "感染性"],
            ["非感染性"] = ["非感染性", "非传染性"],
            ["非传染性"] = ["非传染性", "非感染性"],
            ["甲型"] = ["甲型", "甲"],
            ["乙型"] = ["乙型", "乙"],
            ["丙型"] = ["丙型", "丙"],
            ["视网膜"] = ["视网膜", "脉络膜视网膜"],
            ["局部过敏"] = ["局部过敏", "阿蒂斯现象或反应"],
            ["过敏"] = ["过敏", "过敏，敏感", "变态反应", "变态反应，变应性"],
            ["变态反应"] = ["过敏", "过敏，敏感", "变态反应", "变态反应，变应性"],
            ["过敏性休克"] = ["过敏性休克"],
            ["过量"] = ["过量", "过量(药物)", "过量或给错或服错药物", "过量或中毒", "给错或服错药物"],
            ["食物中毒"] = ["食物中毒", "中毒", "食物", "肠原性中毒，葡萄球菌性"],
            ["葡萄球菌"] = ["葡萄球菌", "葡萄球菌性", "葡萄球菌，食物"],
            ["布氏菌"] = ["布氏菌", "布氏菌病", "布鲁氏菌病"],
            ["布氏杆菌"] = ["布氏菌", "布氏菌病", "布鲁氏菌病"],
            ["布鲁氏菌"] = ["布氏菌", "布氏菌病", "布鲁氏菌病"],
            ["布鲁杆菌"] = ["布氏菌", "布氏菌病", "布鲁氏菌病"],
            ["布氏杆菌性"] = ["布氏菌", "布氏菌病", "布鲁氏菌病"],
            ["鼠伤寒沙门菌"] = ["鼠伤寒沙门菌", "沙门菌", "鼠伤寒"],
            ["鼠伤寒"] = ["鼠伤寒", "typhimurium"],
            ["typhimurium"] = ["鼠伤寒", "typhimurium"],
            ["salmonella typhimurium"] = ["沙门菌", "鼠伤寒", "typhimurium"],
            ["亚利桑那菌"] = ["亚利桑那", "沙门菌", "亚利桑那菌", "arizonae"],
            ["亚利桑那沙门菌"] = ["亚利桑那", "沙门菌", "亚利桑那菌", "arizonae"],
            ["亚利桑那芽胞杆菌"] = ["亚利桑那", "沙门菌", "亚利桑那菌", "arizonae"],
            ["亚利桑那芽孢杆菌"] = ["亚利桑那", "沙门菌", "亚利桑那菌", "arizonae"],
            ["亚利桑那"] = ["亚利桑那", "arizonae", "arizona"],
            ["salmonella arizonae"] = ["沙门菌", "亚利桑那", "arizonae"],
            ["arizonae"] = ["沙门菌", "亚利桑那", "arizonae"],
            ["arizona"] = ["沙门菌", "亚利桑那", "arizonae"],
            ["arizona bacillus"] = ["沙门菌", "亚利桑那", "arizonae"],
            ["古典生物型"] = ["古典生物型", "古典型", "霍乱生物型"],
            ["霍乱生物型"] = ["霍乱生物型", "古典型"],
            ["古典型"] = ["古典型", "霍乱生物型"],
            ["埃尔托生物型"] = ["埃尔托生物型", "埃尔托"],
            ["O1群"] = ["由于01群霍乱弧菌", "01群霍乱弧菌", "O1群霍乱弧菌", "霍乱弧菌"],
            ["01群"] = ["由于01群霍乱弧菌", "01群霍乱弧菌", "O1群霍乱弧菌", "霍乱弧菌"],
            ["霍乱弧菌"] = ["由于01群霍乱弧菌", "01群霍乱弧菌", "O1群霍乱弧菌", "霍乱弧菌"],
            ["手术后"] = ["手术后", "操作后", "外科操作", "白内障手术后"],
            ["操作后"] = ["手术后", "操作后", "外科操作", "白内障手术后"],
            ["白内障手术"] = ["白内障手术", "白内障手术后", "白内障"],
            ["玻璃体综合征"] = ["玻璃体综合征", "玻璃体", "综合征"],
            ["疱疹感染"] = ["疱疹感染", "疱疹", "疱疹病毒"],
            ["伤口感染"] = ["伤口感染", "手术后伤口", "手术伤口", "切口感染"],
            ["切口感染"] = ["伤口感染", "手术后伤口", "手术伤口", "切口感染"],
            ["手术切口"] = ["伤口感染", "手术后伤口", "手术伤口", "切口感染"],
            ["手术伤口"] = ["伤口感染", "手术后伤口", "手术伤口", "切口感染"],
            ["手术伤口感染"] = ["伤口感染", "手术后伤口", "手术伤口", "切口感染"],
            ["手术切口感染"] = ["伤口感染", "手术后伤口", "手术伤口", "切口感染"],
            ["绿脓杆菌"] = ["假单胞菌", "绿脓杆菌", "铜绿假单胞菌", "铜绿"],
            ["铜绿假单胞菌"] = ["假单胞菌", "绿脓杆菌", "铜绿假单胞菌", "铜绿"],
            ["产气肠杆菌"] = ["产气肠杆菌", "产气气杆菌", "产气杆菌"],
            ["产气气杆菌"] = ["产气肠杆菌", "产气气杆菌", "产气杆菌"],
            ["产气杆菌"] = ["产气肠杆菌", "产气气杆菌", "产气杆菌"],
            ["金黄色葡萄球菌"] = ["金黄色葡萄球菌", "金黄色"],
            ["链球菌"] = ["链球菌", "链球菌性"],
            ["肺炎链球菌"] = ["肺炎链球菌", "肺炎球菌", "肺炎球菌性"],
            ["B族"] = ["B族", "B", "无乳"],
            ["肠道"] = ["肠道", "肠的"],
            ["大肠埃希菌"] = ["大肠杆菌", "大肠埃希菌"],
            ["大肠埃希氏菌"] = ["大肠杆菌", "大肠埃希氏菌"],
            ["肠致病性"] = ["肠致病性", "肠病原性", "肠病原的"],
            ["肠病原性"] = ["肠病原性", "肠病原的", "肠致病性"],
            ["肠病原的"] = ["肠病原的", "肠病原性", "肠致病性"],
            ["肠毒性"] = ["肠毒性", "肠毒性的"],
            ["肠出血性"] = ["肠出血性", "肠出血的"],
            ["肠侵袭性"] = ["肠侵袭性", "肠侵袭的"],
            ["肠集合性"] = ["肠集合性", "肠集合的"],
            ["肠粘附性"] = ["肠粘附性", "肠粘附的"],
            ["兔热病"] = ["兔热病", "土拉菌病"],
            ["小袋纤毛虫病"] = ["小袋纤毛虫病", "小袋虫病"],
            ["脑脊髓膜炎"] = ["脑脊髓膜炎", "脑膜炎"],
            ["压疮"] = ["压疮", "褥疮", "压迫性溃疡"],
            ["难辨"] = ["难辨", "艰难"],
            ["难辩"] = ["难辩", "艰难"],
            ["厌氧菌"] = ["厌氧菌", "厌氧性"],
            ["厌氧菌性"] = ["厌氧菌", "厌氧性"],
            ["肺炎克雷伯杆菌"] = ["肺炎克雷伯杆菌", "肺炎克雷伯菌", "克雷伯杆菌", "弗里德兰德杆菌"],
            ["肺炎克雷伯菌"] = ["肺炎克雷伯杆菌", "肺炎克雷伯菌", "克雷伯杆菌", "弗里德兰德杆菌"],
            ["肺炎支原体"] = ["肺炎支原体", "支原体", "类胸膜肺炎菌"],
            ["曲霉菌病"] = ["曲霉病", "曲霉菌病"],
            ["曲霉菌"] = ["曲霉", "曲霉病"],
            ["曲霉"] = ["曲霉", "曲霉病"],
            ["放线菌"] = ["放线菌", "放线菌病"],
            ["念珠菌"] = ["念珠菌", "念珠菌病"]
        };

    public static IReadOnlyList<LeadTermAliasSeed> DefaultLeadTermAliases { get; } =
    [
        new("DIS_LOCAL_ALLERGY", "过敏", 0.90m),
        new("DIS_LOCAL_ALLERGY", "反应", 0.85m),
        new("DIS_TYPHOID", "肠伤寒", 0.93m),
        new("DIS_TYPHOID", "感染", 0.88m),
        new("DIS_TYPHOID", "热", 0.86m),
        new("DIS_PARATYPHOID", "感染", 0.94m),
        new("DIS_PARATYPHOID", "热", 0.93m),
        new("DIS_BACILLARY_DYSENTERY", "感染", 0.88m),
        new("DIS_DIARRHEA", "小肠炎", 0.92m),
        new("DIS_TUBULOINTERSTITIAL", "肾盂肾炎", 0.84m),
        new("CLIN_PSEUDOMEMBRANOUS", "结肠炎", 0.92m),
        new("SUB_CLOSTRIDIUM_DIFFICILE", "小肠结肠炎", 0.90m, "RequireConcept:CLIN_PSEUDOMEMBRANOUS"),
        new("ETI_ANTIBIOTIC_ASSOCIATED", "结肠炎", 0.90m),
        new("DIS_TULAREMIA", "土拉菌病", 0.94m),
        new("DIS_BALANTIDIASIS", "小袋虫病", 0.94m),
        new("DIS_DECUBITUS", "溃疡", 0.90m)
    ];

    public static IReadOnlyList<CompoundSeedRule> DefaultCompoundExpansions { get; } =
    [
        // 肺结核复合
        new("TB_PULMONARY", "AnatomicalSite", "肺", "肺", "SITE_LUNG", "HAS_SITE", "compound", 0.99m),
        new("TB_PULMONARY_SECONDARY", "AnatomicalSite", "肺", "肺", "SITE_LUNG", "HAS_SITE", "compound", 0.99m),
        new("TB_PULMONARY_SECONDARY", "CourseSubtype", "继发性", "继发性", "COURSE_SECONDARY", "HAS_COURSE_SUBTYPE", "compound", 0.98m),
        new("TB_PULMONARY_CASEOUS", "AnatomicalSite", "肺", "肺", "SITE_LUNG", "HAS_SITE", "compound", 0.99m),
        new("TB_PULMONARY_CASEOUS", "Morphology", "干酪性", "干酪性", "MOD_CASEOUS", "HAS_MORPHOLOGY", "compound", 0.99m),
        new("TB_PULMONARY_TUBERCULOMA", "AnatomicalSite", "肺", "肺", "SITE_LUNG", "HAS_SITE", "compound", 0.99m),

        // 沙门菌亚型复合（含拉丁名）
        new("PATH_SALMONELLA_CHOLERAESUIS", "PathogenSubtype", "猪霍乱", "猪霍乱", "SUB_CHOLERAESUIS", "HAS_SUBTYPE", "compound", 0.99m),
        new("PATH_SALMONELLA_TYPHIMURIUM", "PathogenSubtype", "鼠伤寒", "鼠伤寒", "SUB_TYPHIMURIUM", "HAS_SUBTYPE", "compound", 0.99m),
        new("PATH_SALMONELLA_ARIZONAE", "PathogenSubtype", "亚利桑那", "亚利桑那", "SUB_ARIZONAE", "HAS_SUBTYPE", "compound", 0.99m),

        // 志贺菌各分型复合（补属名 + 细菌性）
        new("SUB_DYSENTERIAE", "Pathogen", "志贺菌", "志贺菌", "PATH_SHIGELLA", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SUB_DYSENTERIAE", "PathogenModifier", "细菌性", "细菌性", "PATH_MOD_BACTERIAL", "", "compound", 0.96m, "Bacteria"),
        new("SUB_FLEXNERI", "Pathogen", "志贺菌", "志贺菌", "PATH_SHIGELLA", "CAUSED_BY", "compound", 0.99m, "Bacteria", "RequireShigellaPrefix"),
        new("SUB_FLEXNERI", "PathogenModifier", "细菌性", "细菌性", "PATH_MOD_BACTERIAL", "", "compound", 0.96m, "Bacteria", "RequireShigellaPrefix"),
        new("SURF:Shigella flexneri", "PathogenSubtype", "弗氏", "弗氏", "SUB_FLEXNERI", "HAS_SUBTYPE", "rule+latin-pathogen", 0.97m),
        new("SUB_BOYDII", "Pathogen", "志贺菌", "志贺菌", "PATH_SHIGELLA", "CAUSED_BY", "compound", 0.99m, "Bacteria", "RequireShigellaPrefix"),
        new("SUB_BOYDII", "PathogenModifier", "细菌性", "细菌性", "PATH_MOD_BACTERIAL", "", "compound", 0.96m, "Bacteria", "RequireShigellaPrefix"),
        new("SUB_SONNEI", "Pathogen", "志贺菌", "志贺菌", "PATH_SHIGELLA", "CAUSED_BY", "compound", 0.99m, "Bacteria", "RequireShigellaPrefix"),
        new("SUB_SONNEI", "PathogenModifier", "细菌性", "细菌性", "PATH_MOD_BACTERIAL", "", "compound", 0.96m, "Bacteria", "RequireShigellaPrefix"),

        // 药物 / 食物 / 玻璃体 / 肾小管间质
        new("ETI_DRUG_OVERDOSE", "Etiology", "药物", "药物", "SUB_DRUG_UNSPEC", "", "compound", 0.99m),
        new("DIS_FOOD_POISONING", "Etiology", "食物", "食物", "SUB_FOOD", "", "compound", 0.99m),
        new("DIS_VITREOUS_SYNDROME", "AnatomicalSite", "玻璃体", "玻璃体", "SITE_VITREOUS", "HAS_SITE", "compound", 0.99m),
        new("DIS_TUBULOINTERSTITIAL", "AnatomicalSite", "肾小管间质", "肾小管间质", "SITE_TUBULOINTERSTITIAL", "HAS_SITE", "compound", 0.99m),
        new("DIS_TUBULOINTERSTITIAL", "AnatomicalSite", "肾", "肾", "SITE_KIDNEY", "HAS_SITE", "semantic-inference", 0.88m),

        // 属种拆分病原体（耶尔森菌 / 金黄色葡萄球菌 / 凝固酶阴性葡萄球菌 / 无乳链球菌 / 肺炎链球菌 / 艰难梭菌）
        new("SUB_YERSINIA_ENTEROCOLITICA", "Pathogen", "耶尔森菌", "耶尔森菌", "PATH_YERSINIA", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SUB_YERSINIA_PSEUDOTUBERCULOSIS", "Pathogen", "耶尔森菌", "耶尔森菌", "PATH_YERSINIA", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SUB_YERSINIA_PESTIS", "Pathogen", "耶尔森菌", "耶尔森菌", "PATH_YERSINIA", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SUB_STAPHYLOCOCCUS_AUREUS", "Pathogen", "葡萄球菌", "葡萄球菌", "PATH_STAPHYLOCOCCUS", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SUB_STAPHYLOCOCCUS_AUREUS", "PathogenSubtype", "金黄色", "金黄色", "SUB_AUREUS_EPITHET", "CAUSED_BY", "compound", 0.98m, "Bacteria"),
        new("SUB_STAPHYLOCOCCUS_CNS", "Pathogen", "葡萄球菌", "葡萄球菌", "PATH_STAPHYLOCOCCUS", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("PATH_STREP_PNEUMO", "Pathogen", "链球菌", "链球菌", "PATH_STREPTOCOCCUS", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("PATH_STREP_PNEUMO", "PathogenSubtype", "肺炎", "肺炎", "SUB_PNEUMONIAE", "CAUSED_BY", "compound", 0.98m, "Bacteria"),
        new("SUB_STREPTOCOCCUS_AGALACTIAE", "Pathogen", "链球菌", "链球菌", "PATH_STREPTOCOCCUS", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SUB_STREPTOCOCCUS_AGALACTIAE", "PathogenSubtype", "无乳", "无乳", "SUB_AGALACTIAE", "CAUSED_BY", "compound", 0.98m, "Bacteria"),
        new("SUB_CLOSTRIDIUM_DIFFICILE", "Pathogen", "梭状芽胞杆菌", "梭状芽胞杆菌", "PATH_CLOSTRIDIUM", "CAUSED_BY", "compound", 0.99m, "Bacteria"),

        // 大肠杆菌血清型复合
        new("SURF:肠道病原性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠道病原性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠病原性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠病原性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠致病性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠致病性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠毒性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠毒性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠出血性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠出血性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠侵袭性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠侵袭性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠集合性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠集合性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),
        new("SURF:肠粘附性大肠杆菌", "Pathogen", "大肠杆菌", "大肠杆菌", "PATH_ECOLI", "CAUSED_BY", "compound", 0.99m, "Bacteria"),
        new("SURF:肠粘附性大肠杆菌", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "", "semantic-inference", 0.88m),

        // 疾病隐含临床线索
        new("DIS_BACILLARY_DYSENTERY", "PathogenModifier", "细菌性", "细菌性", "PATH_MOD_BACTERIAL", "CAUSED_BY", "compound", 0.96m, "Bacteria"),
        new("DIS_BACILLARY_DYSENTERY", "Pathogen", "志贺菌", "志贺菌", "PATH_SHIGELLA", "CAUSED_BY", "semantic-inference", 0.90m, "Bacteria"),
        new("DIS_BACILLARY_DYSENTERY", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "HAS_SITE", "semantic-inference", 0.88m),
        new("DIS_ENTERITIS", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "HAS_SITE", "semantic-inference", 0.88m, null, "NotInText:肠道"),
        new("DIS_GASTROENTERITIS", "AnatomicalSite", "肠道", "肠道", "SITE_INTESTINE", "HAS_SITE", "semantic-inference", 0.88m, null, "NotInText:肠道"),
        new("DIS_BRONCHITIS", "AnatomicalSite", "支气管", "支气管", "SITE_BRONCHUS", "HAS_SITE", "semantic-inference", 0.88m),
        new("DIS_TYPHOID", "Pathogen", "伤寒沙门菌", "伤寒沙门菌", "PATH_SALMONELLA_TYPHI", "CAUSED_BY", "semantic-inference", 0.88m, "Bacteria", "NoExistingPathogen"),
        new("DIS_PARATYPHOID", "Pathogen", "沙门菌", "沙门菌", "PATH_SALMONELLA", "CAUSED_BY", "semantic-inference", 0.88m, "Bacteria", "NoExistingPathogen")
    ];

    public static IReadOnlyList<ConditionalNodeSeed> DefaultConditionalNodes { get; } =
    [
        new("ETI_ANTIBIOTIC_ASSOCIATED", "非传染性"),
        new("ETI_ANTIBIOTIC_ASSOCIATED", "中毒性")
    ];

    public static IReadOnlyDictionary<string, string> DefaultPathogenStemAliases { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["布氏杆菌"] = "布氏菌",
            ["布鲁杆菌"] = "布氏菌",
            ["布鲁氏菌"] = "布氏菌",
            ["布氏菌"] = "布氏菌",
            ["绿脓杆菌"] = "假单胞菌",
            ["结核分枝杆菌"] = "结核杆菌",
            ["曲霉菌"] = "曲霉",
            ["肺炎克雷伯菌"] = "肺炎克雷伯杆菌"
        };

    public static ImmutableArray<MedicalTermRuntime> GetSortedDefaultTerms() =>
        Terms.OrderByDescending(t => t.SurfaceText.Length)
             .ThenByDescending(t => t.Priority)
             .ToImmutableArray();

    public static FrozenDictionary<string, ImmutableArray<string>> GetDefaultIndexSynonyms() =>
        DefaultIndexSynonyms.ToFrozenDictionary(
            kv => kv.Key,
            kv => kv.Value.ToImmutableArray(),
            StringComparer.OrdinalIgnoreCase);

    public static FrozenDictionary<string, ImmutableArray<LeadTermAliasRuntime>> GetDefaultLeadTermAliases() =>
        DefaultLeadTermAliases
            .GroupBy(x => x.SourceKey, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(
                g => g.Key,
                g => g.Select(x => new LeadTermAliasRuntime(x.TargetIndexText, x.ConfidenceWeight, x.ContextConstraint)).ToImmutableArray(),
                StringComparer.OrdinalIgnoreCase);

    public static FrozenDictionary<string, ImmutableArray<CompoundExpansionRuntime>> GetDefaultCompoundExpansions() =>
        DefaultCompoundExpansions
            .GroupBy(x => x.SourceKey, StringComparer.Ordinal)
            .ToFrozenDictionary(
                g => g.Key,
                g => g.Select(x => new CompoundExpansionRuntime(
                    x.TargetDimension, x.SurfaceText, x.NormalizedValue, x.TargetConceptId,
                    x.RelationType, x.SourceTag, x.ConfidenceWeight, x.TaxonClass, x.ContextConstraint)).ToImmutableArray(),
                StringComparer.Ordinal);

    public static FrozenDictionary<string, ImmutableArray<string>> GetDefaultConditionalNodes() =>
        DefaultConditionalNodes
            .GroupBy(x => x.SourceKey, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(
                g => g.Key,
                g => g.Select(x => x.TargetNodeName).ToImmutableArray(),
                StringComparer.OrdinalIgnoreCase);

    public static string SerializeCompoundRule(CompoundSeedRule rule) =>
        JsonSerializer.Serialize(new
        {
            k = rule.SourceKey,
            d = rule.TargetDimension,
            s = rule.SurfaceText,
            n = rule.NormalizedValue,
            c = rule.TargetConceptId,
            r = rule.RelationType,
            src = rule.SourceTag,
            t = rule.TaxonClass,
            ctx = rule.ContextConstraint
        });

    public static (string SourceKey, CompoundExpansionRuntime Rule)? DeserializeCompoundRule(string json, decimal confidenceWeight)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var key = root.TryGetProperty("k", out var kProp) && kProp.ValueKind == JsonValueKind.String
                ? kProp.GetString() ?? string.Empty
                : string.Empty;
            var rule = new CompoundExpansionRuntime(
                root.GetProperty("d").GetString() ?? string.Empty,
                root.GetProperty("s").GetString() ?? string.Empty,
                root.GetProperty("n").GetString() ?? string.Empty,
                root.GetProperty("c").GetString() ?? string.Empty,
                root.GetProperty("r").GetString() ?? string.Empty,
                root.GetProperty("src").GetString() ?? "compound",
                confidenceWeight,
                root.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                root.TryGetProperty("ctx", out var ctx) && ctx.ValueKind == JsonValueKind.String ? ctx.GetString() : null);
            return (key, rule);
        }
        catch
        {
            return null;
        }
    }

    public static string SerializePair(string source, string target) =>
        JsonSerializer.Serialize(new { s = source, t = target });

    public static (string Source, string Target)? DeserializePair(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var s = root.GetProperty("s").GetString();
            var t = root.GetProperty("t").GetString();
            if (string.IsNullOrWhiteSpace(s) || string.IsNullOrWhiteSpace(t)) return null;
            return (s, t);
        }
        catch
        {
            return null;
        }
    }
}
