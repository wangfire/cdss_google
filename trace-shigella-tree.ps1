# 索引树节点逐一验证 + 临床版编码反查
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:5088'
$utf8 = [System.Text.Encoding]::UTF8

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

function Show-Node($n) {
    Write-Host ("    [{0}] '{1}'  清洗='{2}'  码={3}  层级={4}  父={5}  叶={6}  类型={7}  转引={8}" -f `
        $n.sourceId, $n.originalNameZh, $n.cleanNameZh, $n.rawCode, $n.level, $n.parentSourceId, $n.isLeaf, $n.nodeType, $n.redirectType)
    if ($n.originalNameEn) { Write-Host ("         EN: {0}" -f $n.originalNameEn) }
    if ($n.bracketSynonymsJson) { Write-Host ("         别名: {0}" -f $n.bracketSynonymsJson) }
    if ($n.nonEssentialModifiersJson) { Write-Host ("         非必要修饰词: {0}" -f $n.nonEssentialModifiersJson) }
    if ($n.redirectTargetText) { Write-Host ("         转引目标: {0}" -f $n.redirectTargetText) }
}

$ids = @(21647, 21697, 49348, 49347, 11051, 11837, 11843)

Write-Host "########## A. 链路节点逐一展开 ##########" -ForegroundColor Cyan
foreach ($id in $ids) {
    Write-Host "`n  ==== 节点 $id 的完整祖先链 ====" -ForegroundColor White
    try {
        $np = Get-Json "/api/v1/icd/index/nodes/$id/path"
        $chain = $np.chainFromRoot
        Write-Host ("    链长={0}  根={1}" -f $chain.Count, $chain[0].originalNameZh)
        foreach ($n in $chain) { Show-Node $n }
        if ($np.redirectEdges -and $np.redirectEdges.Count -gt 0) {
            Write-Host "    --- 转引边 ---"
            foreach ($re in $np.redirectEdges) {
                Write-Host ("      {0} -> {1} | {2} | {3} | {4}" -f $re.sourceId, $re.targetSourceId, $re.sourceText, $re.redirectType, $re.targetText)
            }
        }
    } catch {
        Write-Host ("    查询失败: {0}" -f $_.Exception.Message)
    }
}

Write-Host "`n########## B. 关键节点的子节点展开 ##########" -ForegroundColor Cyan
foreach ($id in @(21647, 21697, 11837)) {
    Write-Host "`n  ==== 节点 $id 的子节点 ====" -ForegroundColor White
    try {
        $kids = Get-Json "/api/v1/icd/index/nodes/$id/children"
        foreach ($k in $kids) { Show-Node $k }
    } catch { Write-Host ("    查询失败: {0}" -f $_.Exception.Message) }
}

Write-Host "`n########## C. 临床版 A03 子类目反查 ##########" -ForegroundColor Cyan
foreach ($sub in @('A03.9', 'A03.8', 'A03.0')) {
    Write-Host "`n  ==== 临床版亚目 $sub ====" -ForegroundColor White
    try {
        $c = Get-Json "/api/v1/icd/clinical/by-subcategory/$sub"
        Write-Host ("    {0}" -f ($c | ConvertTo-Json -Depth 5 -Compress))
    } catch { Write-Host ("    查询失败: {0}" -f $_.Exception.Message) }
}

Write-Host "`n########## D. 索引树关键词检索 ##########" -ForegroundColor Cyan
foreach ($kw in @('志贺菌', '不定型', '特指的')) {
    Write-Host "`n  ==== 关键词 '$kw' ====" -ForegroundColor White
    try {
        $r = Get-Json ("/api/v1/icd/index/search?keyword={0}&limit=20" -f [uri]::EscapeDataString($kw))
        foreach ($n in $r) {
            Write-Host ("    [{0}] '{1}' 清洗='{2}' 码={3} 叶={4} 质量={5}" -f $n.sourceId, $n.originalNameZh, $n.cleanNameZh, $n.rawCode, $n.isLeaf, $n.dataQualityStatus)
        }
        if (-not $r -or $r.Count -eq 0) { Write-Host "    (无结果)" }
    } catch { Write-Host ("    查询失败: {0}" -f $_.Exception.Message) }
}
