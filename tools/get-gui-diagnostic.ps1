param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$Id,
    [ValidatePattern('^[a-zA-Z0-9._@]+$')][string]$Server = 'root@47.103.99.229'
)
$ErrorActionPreference = 'Stop'
$report = ssh -o BatchMode=yes -o ConnectTimeout=10 $Server "cd /var/lib/picer-index/gui-diagnostics && cat -- *-$Id.json"
if ($LASTEXITCODE -ne 0 -or !$report) { throw 'Diagnostic report unavailable' }
$null = $report | ConvertFrom-Json
$folder = New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot '../artifacts/gui-diagnostics')
$file = Join-Path $folder.FullName "$Id.json"
[IO.File]::WriteAllText($file, ($report -join [Environment]::NewLine))
$file
