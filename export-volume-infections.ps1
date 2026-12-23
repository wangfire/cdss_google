# 从第一卷传染病和寄生虫病章（A、B）抽取带病原和部位的感染名称，保留原文，运行时再核对索引。
$ErrorActionPreference = 'Stop'
$file = Get-Item "$PSScriptRoot/knowledge/ICD第一卷*.xlsx"
$zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
function Read-VolumeXml($name) {
    $reader = [IO.StreamReader]::new($zip.GetEntry("xl/$name.xml").Open())
    try { return [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
}
try {
    $strings = (Read-VolumeXml sharedStrings).sst.si
    $rows = (Read-VolumeXml worksheets/sheet1).worksheet.sheetData.row + (Read-VolumeXml worksheets/sheet2).worksheet.sheetData.row
    $lines = foreach ($row in $rows) {
        if (@($row.c).Count -lt 2) { continue }
        $a, $b = $row.c[0,1]
        if ($a.r -notmatch '^A\d+$' -or $b.r -notmatch '^B\d+$' -or $a.t -ne 's' -or $b.t -ne 's') { continue }
        $code = $strings[[int]$a.v].InnerText
        $name = $strings[[int]$b.v].InnerText
        if ($code -cmatch '^[A-Z]\d\d\.\d$' -and $name -match '^\p{IsCJKUnifiedIdeographs}+的\p{IsCJKUnifiedIdeographs}+感染$') {
            "$code`t$name"
        }
    }
    if (!$lines) { throw '第一卷未抽取到感染词条' }
    $lines | Sort-Object -Unique | Set-Content "$PSScriptRoot/src/ICD.Engine.Application/VolumeOneInfections.tsv" -Encoding utf8
} finally { $zip.Dispose() }
