# 解析阶段字段对齐版（surfaceText/dimension/canonicalConceptId）
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:5088'
$utf8 = [System.Text.Encoding]::UTF8

function Post-Json($path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 6 -Compress
    Invoke-RestMethod -Uri "$base$path" -Method Post -Body ($utf8.GetBytes($json)) `
        -ContentType 'application/json; charset=utf-8' -TimeoutSec 90
}

$input = '不定型志贺菌痢疾'
Write-Host "########## 解析阶段（字段对齐）##########" -ForegroundColor Cyan
$p = Post-Json '/api/v1/icd/parse' @{ diagnosisText = $input }

Write-Host ("  原文='{0}'  归一化='{1}'  置信度={2}  类别={3}" -f $p.originalText, $p.normalizedText, $p.parseConfidence, $p.diseaseCategoryHint)

Write-Host "`n  --- 实体（dimension / surfaceText / normalizedValue / conceptId）---"
foreach ($e in $p.entities) {
    Write-Host ("    ▸ dimension={0}" -f $e.dimension)
    Write-Host ("        surfaceText='{0}'  normalizedValue='{1}'" -f $e.surfaceText, $e.normalizedValue)
    Write-Host ("        conceptId={0}  status={1}  conf={2}  source={3}  pos={4}+{5}  taxon={6}" -f `
        $e.canonicalConceptId, $e.status, $e.confidence, $e.source, $e.textStart, $e.textLength, $e.taxonClass)
}

Write-Host "`n  --- 关系 ---"
foreach ($r in $p.relations) {
    Write-Host ("    ▸ {0}: {1} --{2}--> {3}  证据='{4}'" -f $r.relationType, $r.sourceEntityId, $r.relationType, $r.targetEntityId, $r.evidencePhrase)
}

Write-Host "`n  --- 结构化画像细节 ---"
$sp = $p.structuredProfile
if ($sp) {
    Write-Host ("    疾病属性: category={0} infectious={1} neoplasm={2} congenital={3} postprocedural={4} externalCause={5}" -f `
        $sp.diseaseAttributes.diseaseCategory, $sp.diseaseAttributes.isInfectious, $sp.diseaseAttributes.isNeoplasm, `
        $sp.diseaseAttributes.isCongenital, $sp.diseaseAttributes.isPostprocedural, $sp.diseaseAttributes.isExternalCause)
    $ee = $sp.etiologyAndExternal
    Write-Host ("    病原体类别: {0}" -f $ee.pathogenCategory)
    foreach ($pa in $ee.pathogens) {
        Write-Host ("    病原体: surface='{0}' norm='{1}' concept={2} taxon={3}" -f $pa.surfaceText, $pa.normalizedValue, $pa.canonicalConceptId, $pa.taxonClass)
    }
    foreach ($ps in $ee.pathogenSubtypes) {
        Write-Host ("    病原体亚型: surface='{0}' norm='{1}' concept={2} taxon={3}" -f $ps.surfaceText, $ps.normalizedValue, $ps.canonicalConceptId, $ps.taxonClass)
    }
    Write-Host ("    成分: {0}" -f (($sp.components | ForEach-Object { "$($_.surfaceText)/$($_.role)" }) -join ', '))
    Write-Host ("    缺失维度: {0}" -f (($sp.uncertainty.missingDimensions) -join ', '))
    Write-Host ("    歧义: {0}" -f (($sp.uncertainty.ambiguities) -join ', '))
}

Write-Host "`n  --- 组件/成分表 ---"
foreach ($c in $p.components) {
    Write-Host ("    ▸ surface='{0}' role={1} norm='{2}'" -f $c.surfaceText, $c.role, $c.normalizedValue)
}

Write-Host "`n########## 对照：'宋内志贺菌痢疾'（有明确血清群）##########" -ForegroundColor Cyan
$p2 = Post-Json '/api/v1/icd/parse' @{ diagnosisText = '宋内志贺菌痢疾' }
foreach ($e in $p2.entities) {
    Write-Host ("    ▸ {0}: surface='{1}' norm='{2}' concept={3} taxon={4}" -f $e.dimension, $e.surfaceText, $e.normalizedValue, $e.canonicalConceptId, $e.taxonClass)
}

Write-Host "`n########## 对照：'志贺菌痢疾'（无亚型限定）##########" -ForegroundColor Cyan
$p3 = Post-Json '/api/v1/icd/parse' @{ diagnosisText = '志贺菌痢疾' }
foreach ($e in $p3.entities) {
    Write-Host ("    ▸ {0}: surface='{1}' norm='{2}' concept={3} taxon={4}" -f $e.dimension, $e.surfaceText, $e.normalizedValue, $e.canonicalConceptId, $e.taxonClass)
}
Write-Host ("    未映射修饰词: {0}" -f (($p3.unmappedModifiers) -join ', '))
