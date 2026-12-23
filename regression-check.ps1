# 边界与回归场景验证：确认「不定型」映射未误伤其他链路
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:5088'
$utf8 = [System.Text.Encoding]::UTF8

function Post-Json($path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 6 -Compress
    Invoke-RestMethod -Uri "$base$path" -Method Post -Body ($utf8.GetBytes($json)) `
        -ContentType 'application/json; charset=utf-8' -TimeoutSec 90
}

$cases = @(
    @{ n='目标案例: 不定型志贺菌痢疾'; t='不定型志贺菌痢疾'; expect='A03.8' },
    @{ n='对照-明确血清群: 宋内志贺菌痢疾'; t='宋内志贺菌痢疾'; expect='A03.3' },
    @{ n='对照-其他特指: 沙门菌感染，其他特指的'; t='沙门菌感染，其他特指的'; expect='A02' },
    @{ n='对照-其他特指: 细菌性肠道感染，其他特指的'; t='细菌性肠道感染，其他特指的'; expect='A04.8' },
    @{ n='对照-普通: 社区获得性肺炎'; t='社区获得性肺炎'; expect='J18.9' },
    @{ n='对照-普通: 2型糖尿病'; t='2型糖尿病'; expect='E14' },
    @{ n='对照-肿瘤: 右下肺恶性肿瘤'; t='右下肺恶性肿瘤'; expect='C34.3' },
    @{ n='对照-药物: 急性有机磷农药中毒'; t='急性有机磷农药中毒'; expect='T44.0' },
    @{ n='对照-普通: 急性阑尾炎'; t='急性阑尾炎'; expect='K35.9' },
    @{ n='对照-其他特指: 高血压3级'; t='高血压3级'; expect='I10' },
    @{ n='边界-含不定型但非感染: 与不定型的养育状况有关'; t='与不定型的养育状况有关'; expect='Z60.1' },
    @{ n='边界-不定型在其他疾病: 不定型糖尿病'; t='不定型糖尿病'; expect='?' },
    @{ n='边界-未定型(异写)'; t='未定型志贺菌痢疾'; expect='?' }
)

foreach ($c in $cases) {
    try {
        $m = Post-Json '/api/v1/icd/match' @{ diagnosisText = $c.t }
        $subs = @()
        foreach ($g in $m.candidateGroups) {
            $subs += ("{0}[{1}]" -f $g.subcategoryCode, $g.decisionStatus)
        }
        $top = if ($subs.Count -gt 0) { $subs[0] } else { '(无候选)' }
        $hit = if ($subs.Count -gt 0 -and $subs[0].StartsWith($c.expect)) { 'OK ' } else { '?? ' }
        Write-Host ("  {0}{1}" -f $hit, $c.n) -ForegroundColor $(if ($hit -eq 'OK ') { 'Green' } else { 'Yellow' })
        Write-Host ("      Top1={0}   状态={1}  耗时={2}ms" -f $top, $m.requestStatus, $m.durationMs)
        if ($m.unmappedModifiersFinal) { Write-Host ("      未映射修饰词: {0}" -f ($m.unmappedModifiersFinal -join ',')) }
    } catch {
        Write-Host ("  ERR {0}: {1}" -f $c.n, $_.Exception.Message) -ForegroundColor Red
    }
}

Write-Host "`n===== 解析层「不定型」实体检查 =====" -ForegroundColor Cyan
foreach ($t in @('不定型志贺菌痢疾', '与不定型的养育状况有关', '不定型糖尿病', '未定型志贺菌痢疾')) {
    $p = Post-Json '/api/v1/icd/parse' @{ diagnosisText = $t }
    $ents = foreach ($e in $p.entities) { "{0}:{1}" -f $e.dimension, $e.surfaceText }
    Write-Host ("  「{0}」" -f $t)
    Write-Host ("      实体: {0}" -f ($ents -join ' | '))
}
