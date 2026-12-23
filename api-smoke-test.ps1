# ICD 匹配引擎 API 冒烟测试（UTF-8 安全，属性名对齐 DTO）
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

function Show-Match($m, $label) {
    Write-Host "  [$label] 状态=$($m.requestStatus)  策略=$($m.strategyCode)  耗时=$($m.durationMs)ms  需复核=$($m.requiresManualReview)" -ForegroundColor White
    foreach ($g in $m.candidateGroups) {
        $cv = $g.confidenceVector
        Write-Host ("    候选组 rank={0} 亚目码={1} 决策={2} 支撑路径={3} dagger*={4}" -f $g.rank, $g.subcategoryCode, $g.decisionStatus, $g.supportingPathCount, $g.isDaggerStar)
        Write-Host ("      置信度: 解析={0} 主导词={1} 路径={2} 临床下钻={3}" -f $cv.parseConfidence, $cv.leadTermConfidence, $cv.pathMatchConfidence, $cv.clinicalDrillDownConfidence)
        foreach ($pe in $g.pathEvidence) {
            Write-Host ("      路径[{0}] 主导词='{1}' 语义={2} 路径={3}" -f $pe.pathId, $pe.leadTerm, $pe.semanticStatus, ($pe.pathNames -join ' > '))
            if ($pe.validationMessages) { Write-Host ("         校验提示: {0}" -f ($pe.validationMessages -join '; ')) }
        }
        foreach ($c in $g.clinicalV2Candidates) {
            Write-Host ("      临床2.0[{0}] {1} ({2}) 继承决策={3}" -f $c.clinicalCode, $c.diseaseName, $c.matchType, $c.inheritedDecisionStatus)
        }
        if ($g.ruleValidation) {
            Write-Host ("      规则校验: 通过={0} 说明={1}" -f $g.ruleValidation.isPassed, ($g.ruleValidation.messages -join '; '))
        }
    }
    foreach ($a in $m.clinicalCrossCheckAlerts) {
        Write-Host ("    交叉核查[{0}] 建议亚目={1} 编码={2} {3} :: {4}" -f $a.alertType, $a.suggestedSubcategory, $a.suggestedClinicalCode, $a.suggestedDiseaseName, $a.reason)
    }
    if ($m.unmappedModifiersFinal) { Write-Host ("    未映射修饰词: {0}" -f ($m.unmappedModifiersFinal -join ', ')) }
    foreach ($r in $m.manualReviewItems) { Write-Host ("    人工复核: {0}" -f $r) }
}

Write-Host "=== 1. 健康检查 ===" -ForegroundColor Cyan
$h = Invoke-WebRequest "$base/health" -UseBasicParsing -TimeoutSec 15
Write-Host "  /health -> $($h.StatusCode) $($h.Content)"

Write-Host "`n=== 2. 活跃数据集 ===" -ForegroundColor Cyan
$ds = Get-Json '/api/v1/icd/datasets/active'
Write-Host ("  普通索引: {0} (id={1}) 节点数={2}" -f $ds.commonIndexVersion, $ds.commonIndexVersionId, $ds.commonIndexNodeCount)
Write-Host ("  临床2.0 : {0} (id={1}) 编码数={2}  引擎版本={3}" -f $ds.clinicalV2Version, $ds.clinicalV2VersionId, $ds.clinicalV2CodeCount, $ds.engineVersion)

Write-Host "`n=== 3. 索引检索: 肺炎 ===" -ForegroundColor Cyan
$search = Get-Json '/api/v1/icd/index/search?keyword=肺炎&limit=5'
foreach ($n in $search) {
    Write-Host ("  [sourceId={0}] {1}  清洗名='{2}' 层级={3} 原始码={4} 叶节点={5}" -f $n.sourceId, $n.originalNameZh, $n.cleanNameZh, $n.level, $n.rawCode, $n.isLeaf)
}

Write-Host "`n=== 4. 诊断解析 (parse only): 急性心肌梗死 ===" -ForegroundColor Cyan
$p = Post-Json '/api/v1/icd/parse' @{ diagnosisText = '急性心肌梗死' }
Write-Host ("  归一化='{0}' 置信度={1} 类别={2}" -f $p.normalizedText, $p.parseConfidence, $p.diseaseCategoryHint)
foreach ($e in $p.entities) { Write-Host ("  实体: '{0}' 类型={1} 置信度={2}" -f $e.text, $e.entityType, $e.confidence) }
if ($p.unmappedModifiers) { Write-Host ("  未映射修饰词: {0}" -f ($p.unmappedModifiers -join ', ')) }
Write-Host ("  肿瘤画像: {0}" -f $(if ($p.structuredProfile) { "isNeoplasm=$($p.structuredProfile.diseaseAttributes.isNeoplasm)" } else { 'n/a' }))

Write-Host "`n=== 5. 端到端匹配: 右下肺恶性肿瘤 (肿瘤策略) ===" -ForegroundColor Cyan
Show-Match (Post-Json '/api/v1/icd/match' @{ diagnosisText = '右下肺恶性肿瘤' }) '右下肺恶性肿瘤'

Write-Host "`n=== 6. 端到端匹配: 2型糖尿病 ===" -ForegroundColor Cyan
Show-Match (Post-Json '/api/v1/icd/match' @{ diagnosisText = '2型糖尿病' }) '2型糖尿病'

Write-Host "`n=== 7. 端到端匹配: 急性有机磷农药中毒 (药物中毒策略) ===" -ForegroundColor Cyan
Show-Match (Post-Json '/api/v1/icd/match' @{ diagnosisText = '急性有机磷农药中毒' }) '急性有机磷农药中毒'

Write-Host "`n=== 8. 端到端匹配: 社区获得性肺炎 (普通策略) ===" -ForegroundColor Cyan
Show-Match (Post-Json '/api/v1/icd/match' @{ diagnosisText = '社区获得性肺炎' }) '社区获得性肺炎'

Write-Host "`n=== 9. 批量匹配 ===" -ForegroundColor Cyan
$b = Post-Json '/api/v1/icd/match/batch' @{ items = @(
    @{ diagnosisText = '社区获得性肺炎' },
    @{ diagnosisText = '急性阑尾炎' },
    @{ diagnosisText = '高血压3级' },
    @{ diagnosisText = '慢性阻塞性肺疾病' }
) }
Write-Host ("  批量返回 {0} 条，总耗时 {1}ms" -f $b.results.Count, $b.totalDurationMs)
foreach ($r in $b.results) {
    $top = $null
    if ($r.candidateGroups -and $r.candidateGroups.Count -gt 0) {
        $g = $r.candidateGroups[0]
        if ($g.clinicalV2Candidates -and $g.clinicalV2Candidates.Count -gt 0) { $top = $g.clinicalV2Candidates[0] }
    }
    $topTxt = if ($top) { "$($top.clinicalCode) $($top.diseaseName)" } else { '(无)' }
    Write-Host ("    '{0}' -> {1} | 亚目={2} | 临床2.0首选={3}" -f $r.input, $r.requestStatus, $(if ($r.candidateGroups) { $r.candidateGroups[0].subcategoryCode } else { '-' }), $topTxt)
}

Write-Host "`n=== 10. Swagger UI ===" -ForegroundColor Cyan
try { $sw = Invoke-WebRequest "$base/swagger/index.html" -UseBasicParsing -TimeoutSec 15; Write-Host "  /swagger -> $($sw.StatusCode)" }
catch { Write-Host "  /swagger FAIL: $($_.Exception.Message)" }

Write-Host "`n=== 11. 静态前端页面 ===" -ForegroundColor Cyan
$idx = Invoke-WebRequest "$base/" -UseBasicParsing -TimeoutSec 15
Write-Host ("  / -> {0}, 大小={1} 字节, 标题匹配={2}" -f $idx.StatusCode, $idx.Content.Length, ($idx.Content -match 'ICD'))

Write-Host "`n全部测试完成。" -ForegroundColor Green
