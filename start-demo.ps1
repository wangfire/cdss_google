$ErrorActionPreference = 'Stop'
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5088'

Write-Host "Starting ICD Multi-Path Matching Engine Demo UI at http://127.0.0.1:5088 ..." -ForegroundColor Cyan
dotnet run --project "$PSScriptRoot\src\ICD.Engine.Api\ICD.Engine.Api.csproj" --no-launch-profile
