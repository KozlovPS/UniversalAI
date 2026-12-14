[CmdletBinding()]
param([string]$TokenFile)
$ErrorActionPreference = 'Stop'
$project = (Resolve-Path (Join-Path $PSScriptRoot '../UniversalAI.csproj')).Path
if ($TokenFile) { $env:UNIVERSALAI_TELEGRAM_TOKEN_FILE = (Resolve-Path -LiteralPath $TokenFile).Path }
Push-Location (Split-Path $project)
try {
    & dotnet run --project $project -- --telegram
    exit $LASTEXITCODE
} finally { Pop-Location }
