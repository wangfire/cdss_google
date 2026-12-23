# "不定型志贺菌痢疾" 完整索引链路追溯
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:5088'
$utf8 = [System.Text.Encoding]::UTF8

function Post-Json($path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 6 -Compress
    Invoke-RestMethod -Uri "$base$path" -Method Post -Body ($utf8.GetBytes($json)) `
        -ContentType 'application/json; charset=utf-8' -TimeoutSec 90
}
function Get-Json($path) {
    $q = $path -split '\?', 2
    if ($q.Count -eq 2) {
        $built = foreach ($p in ($q[1] -split '&')) {
            $kv = $p -split '=', 2
            $k = [uri]::EscapeDataString([uri]::UnescapeDataString($kv[0]))
            $v = [uri]::EscapeDataString([uri]::UnescapeDataString($kv[1]))
            "$k=$v"
        }
        $path = $q[0] + '?' + ($built -join '&')
    }
    Invoke-RestMethod -Uri "$base$path" -Method Get -TimeoutSec 90
}

$input = '不定型志贺菌痢疾'

Write-Host "########## 1. 诊断解析阶段 ##########" -ForegroundColor Cyan
$p = Post-Json '/api/v1/icd/parse' @{ diagnosisText = $input }
Write-Host ("  原文       : {0}" -f $p.originalText)
Write-Host ("  归一化     : {0}" -f $p.normalizedText)
Write-Host ("  解析置信度 : {0}   类别提示: {1}" -f $p.parseConfidence, $p.diseaseCategoryHint)
Write-Host "  --- 实体 ---"
foreach ($e in $p.entities) {
    Write-Host ("    [text='{0}' type={1} conf={2} taxon={3}]" -f $e.text, $e.entityType, $e.confidence, $e.taxonClass)
}
Write-Host "  --- 关系 ---"
foreach ($r in $p.relations) {
    Write-Host ("    [type={0} from='{1}' to='{2}']" -f $r.relationType, $r.sourceText, $r.targetText)
}
Write-Host "  --- 结构化画像 ---"
if ($p.structuredProfile) {
    $da = $p.structuredProfile.diseaseAttributes
    Write-Host ("    diseaseCategory={0} isInfectious={1} pathogenCategory={2}" -f $da.diseaseCategory, $da.isInfectious, $p.structuredProfile.etiologyAndExternal.pathogenCategory)
    $pe = $p.structuredProfile.etiologyAndExternal
    Write-Host ("    病原体: {0}" -f (($pe.pathogens | ForEach-Object { "$($_.text)/$($_.taxonClass)" }) -join ', '))
    Write-Host ("    病原体亚型: {0}" -f (($pe.pathogenSubtypes | ForEach-Object { "$($_.text)/$($_.taxonClass)" }) -join ', '))
    Write-Host ("    解剖部位: 显性={0} 隐性={1} 侧别={2}" -f (($p.structuredProfile.anatomy.explicitSites) -join ','), (($p.structuredProfile.anatomy.implicitSites) -join ','), $p.structuredProfile.anatomy.laterality)
    Write-Host ("    缺失维度: {0}" -f (($p.structuredProfile.uncertainty.missingDimensions) -join ','))
    Write-Host ("    歧义: {0}" -f (($p.structuredProfile.uncertainty.ambiguities) -join ','))
}
Write-Host ("  未映射修饰词: {0}" -f (($p.unmappedModifiers) -join ', '))
Write-Host ("  解析告警: {0}" -f (($p.parseWarnings) -join ', '))

Write-Host "`n########## 2. 端到端匹配 ##########" -ForegroundColor Cyan
$m = Post-Json '/api/v1/icd/match' @{ diagnosisText = $input }
Write-Host ("  MatchId    : {0}" -f $m.matchId)
Write-Host ("  状态       : {0}   策略: {1}   耗时: {2}ms" -f $m.requestStatus, $m.strategyCode, $m.durationMs)
Write-Host ("  需人工复核 : {0}" -f $m.requiresManualReview)
Write-Host ("  未映射修饰词(索引层): {0}" -f (($m.unmappedModifiersInIndex) -join ', '))
Write-Host ("  未映射修饰词(最终)  : {0}" -f (($m.unmappedModifiersFinal) -join ', '))

foreach ($g in $m.candidateGroups) {
    Write-Host "`n  ===== 候选组 rank={0} =====" -f $g.rank
    Write-Host ("    亚目码={0}  次码={1}  决策={2}  桶位={3}" -f $g.subcategoryCode, $g.secondaryCode, $g.decisionStatus, $g.bucketRank)
    Write-Host ("    支撑路径数={0}  dagger*={1}  不完整={2}  编码匹配方式={3}" -f $g.supportingPathCount, $g.isDaggerStar, $g.isIncomplete, $g.codeMatchKind)
    Write-Host ("    条件告警: {0}" -f (($g.conditionWarnings) -join '; '))
    Write-Host ("    外部表提示: {0}" -f (($g.externalTableHints) -join '; '))
    $cv = $g.confidenceVector
    Write-Host ("    置信度: 解析={0} 主导词={1} 路径={2} 临床下钻={3}" -f $cv.parseConfidence, $cv.leadTermConfidence, $cv.pathMatchConfidence, $cv.clinicalDrillDownConfidence)
    Write-Host "    --- 索引路径证据 ---"
    foreach ($pe in $g.pathEvidence) {
        Write-Host ("      ▸ 路径ID={0}  通道={1}" -f $pe.pathId, $pe.pathChannel)
        Write-Host ("        主导词   : '{0}'" -f $pe.leadTerm)
        Write-Host ("        路径节点 : {0}" -f ($pe.pathNames -join '  →  '))
        Write-Host ("        sourceIds: {0}" -f ($pe.sourceIds -join ' → '))
        Write-Host ("        语义状态 : {0}" -f $pe.semanticStatus)
        Write-Host ("        消耗词元 : {0}" -f ($pe.consumedTokens -join ', '))
        if ($pe.redirectChain -and $pe.redirectChain.Count -gt 0) {
            Write-Host "        --- 转引链 ---"
            foreach ($rs in $pe.redirectChain) {
                Write-Host ("          {0} 原='{1}' → {2} 目标='{3}' 目标码={4}" -f $rs.step, $rs.sourceText, $rs.redirectType, $rs.targetText, $rs.targetCode)
            }
        }
        if ($pe.validationMessages) {
            Write-Host "        --- 校验消息 ---"
            foreach ($vm in $pe.validationMessages) { Write-Host ("          * {0}" -f $vm) }
        }
    }
    Write-Host "    --- 临床2.0 下钻候选 ---"
    foreach ($c in $g.clinicalV2Candidates) {
        Write-Host ("      ▸ [{0}] {1}" -f $c.clinicalCode, $c.diseaseName)
        Write-Host ("         匹配方式={0}  消耗修饰词={1}  继承决策={2}" -f $c.matchType, (($c.consumedModifiers) -join ','), $c.inheritedDecisionStatus)
    }
    if ($g.ruleValidation) {
        Write-Host ("    --- 规则校验 ---")
        Write-Host ("      通过={0}  说明={1}" -f $g.ruleValidation.isPassed, (($g.ruleValidation.messages) -join '; '))
    }
    if ($g.specificityReview) {
        Write-Host ("    --- 特异性复核 ---")
        Write-Host ("      {0}" -f ($g.specificityReview | ConvertTo-Json -Compress -Depth 4))
    }
    if ($g.daggerStarPair) {
        Write-Host ("    --- dagger* 配对 ---")
        Write-Host ("      病因={0} 表现={1} 合并={2} 说明={3}" -f $g.daggerStarPair.etiologyCode, $g.daggerStarPair.manifestationCode, $g.daggerStarPair.formattedCombinedCode, $g.daggerStarPair.pairRoleDescription)
    }
}

Write-Host "`n  --- 临床交叉核查告警 ---" -ForegroundColor Yellow
foreach ($a in $m.clinicalCrossCheckAlerts) {
    Write-Host ("    [{0}] 3位类目={1} 建议亚目={2} 建议编码={3} {4}" -f $a.alertType, $a.category3Prefix, $a.suggestedSubcategory, $a.suggestedClinicalCode, $a.suggestedDiseaseName)
    Write-Host ("      原因: {0}" -f $a.reason)
}

Write-Host "`n  --- 转引语义冲突 ---" -ForegroundColor Yellow
if ($m.redirectSemanticConflicts) {
    foreach ($rc in $m.redirectSemanticConflicts) {
        Write-Host ("    源={0} 目标={1}({2}) 目标路径={3}" -f $rc.redirectSource, $rc.redirectTarget, $rc.redirectCode, $rc.redirectTargetPath)
        Write-Host ("      冲突: {0}  决策={1}" -f $rc.semanticConflict, $rc.decisionStatus)
        Write-Host ("      备选: {0}" -f (($rc.alternativePaths) -join ' | '))
    }
} else { Write-Host "    (无)" }

Write-Host "`n  --- 人工复核清单 ---" -ForegroundColor Yellow
foreach ($r in $m.manualReviewItems) { Write-Host ("    * {0}" -f $r) }

Write-Host "`n  --- 版本信息 ---"
Write-Host ("    索引数据集={0} 临床2.0={1} 术语词典={2} 规则集={3} 引擎={4}" -f $m.versions.indexDataset, $m.versions.clinicalV2Dataset, $m.versions.termDict, $m.versions.ruleSet, $m.versions.engine)
