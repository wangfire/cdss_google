$ErrorActionPreference = 'Stop'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5099'

$repoRoot = $PSScriptRoot
$apiProj = Join-Path $repoRoot 'src\ICD.Engine.Api\ICD.Engine.Api.csproj'
$outDir = Join-Path $repoRoot 'src\ICD.Engine.Api\bin\Cm3Demo\net10.0\'
$objDir = Join-Path $repoRoot 'src\ICD.Engine.Api\obj\Cm3Demo\net10.0\'
$dllPath = Join-Path $outDir 'ICD.Engine.Api.dll'

Write-Host 'Building CM3 Demo Web UI (isolated output to avoid locking port 5088 service)...' -ForegroundColor Cyan
dotnet build $apiProj -c Release -m:1 -p:NuGetAudit=false "-p:OutputPath=$outDir" "-p:IntermediateOutputPath=$objDir"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host 'Starting CM3 Operation Record Parsing Workbench at http://127.0.0.1:5099/cm3.html ...' -ForegroundColor Green
Push-Location (Join-Path $repoRoot 'src\ICD.Engine.Api')
try {
    dotnet $dllPath --urls http://127.0.0.1:5099
}
finally {
    Pop-Location
}
