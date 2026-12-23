# 12 个大肠杆菌诊断的当前排序行为（改动前基线）
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:5088'
$utf8 = [System.Text.Encoding]::UTF8

function Post-Json($path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 6 -Compress
    Invoke-RestMethod -Uri "$base$path" -Method Post -Body ($utf8.GetBytes($json)) `
        -ContentType 'application/json; charset=utf-8' -TimeoutSec 90
}

$cases = @(
    '肠道病原性大肠杆菌感染',
    '新生儿肠致病性大肠杆菌肠炎',
    '肠致病性大肠杆菌肠炎',
    '肠毒性大肠杆菌感染',
    '肠毒性大肠杆菌肠炎',
    '新生儿肠毒性大肠杆菌肠炎',
    '肠侵袭性大肠杆菌感染',
    '肠侵袭性大肠杆菌肠炎',
    '新生儿肠侵袭性大肠杆菌肠炎',
    '肠出血性大肠杆菌感染',
    '肠出血性大肠杆菌肠炎',
    '新生儿肠出血性大肠杆菌肠炎'
)

foreach ($t in $cases) {
    $m = Post-Json '/api/v1/icd/match' @{ diagnosisText = $t }
    Write-Host ("=== 「{0}」" -f $t) -ForegroundColor White
    Write-Host ("    状态={0} 策略={1} 耗时={2}ms" -f $m.requestStatus, $m.strategyCode, $m.durationMs)
    $i = 0
    foreach ($g in $m.candidateGroups) {
        $i++
        $cv = $g.confidenceVector
        Write-Host ("    #{0} 亚目={1}  决策={2}  桶位={3}  路径置信={4} 临床下钻={5}  支撑路径={6}" -f `
            $i, $g.subcategoryCode, $g.decisionStatus, $g.bucketRank, $cv.pathMatchConfidence, $cv.clinicalDrillDownConfidence, $g.supportingPathCount)
        foreach ($pe in $g.pathEvidence) {
            Write-Host ("        路径[{0}] 通道={1} 节点={2}" -f $pe.pathId, $pe.pathChannel, ($pe.pathNames -join ' → '))
            Write-Host ("           主导词='{0}' 语义={1} 消耗={2}" -f $pe.leadTerm, $pe.semanticStatus, ($pe.consumedTokens -join ','))
        }
        $top = if ($g.clinicalV2Candidates.Count -gt 0) { $g.clinicalV2Candidates[0] } else { $null }
        if ($top) { Write-Host ("        临床2.0首选=[{0}] {1} ({2})" -f $top.clinicalCode, $top.diseaseName, $top.matchType) }
    }
    foreach ($a in $m.clinicalCrossCheckAlerts) {
        Write-Host ("    交叉核查[{0}] 3位={1} 建议={2} [{3}] {4}" -f $a.alertType, $a.category3Prefix, $a.suggestedSubcategory, $a.suggestedClinicalCode, $a.suggestedDiseaseName)
    }
    Write-Host ""
}
