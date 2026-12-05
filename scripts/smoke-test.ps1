<#
  Smoke test: build, start the host on its named pipe with a throw-away data folder, and run the
  same calls the desktop app makes (paste -> review -> apply -> rehydrate, and mask_file).
  Usage:  powershell -File scripts\smoke-test.ps1
  Needs Python 3 with openpyxl and python-docx for the scoring step.
#>
param([string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
dotnet build (Join-Path $root "Cloakwing.slnx") -c $Configuration -v q -nologo
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$hostExe = Join-Path $root "src\Sa.Host\bin\$Configuration\net11.0-windows\Sa.Host.exe"
$out = Join-Path $root "tests\accuracy\out"
$env:SA_DATA_DIR = Join-Path $out "data"
if (Test-Path $env:SA_DATA_DIR) { Remove-Item $env:SA_DATA_DIR -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null
$proc = Start-Process $hostExe -PassThru -WindowStyle Hidden
try {
  Start-Sleep -Seconds 3
  $c = Join-Path $root "shared\corpus\inba109203"
  $csv = (Get-ChildItem $c -Filter *.csv)[0].FullName
  $docx = (Get-ChildItem $c -Filter *.docx)[0].FullName
  $xlsx = (Get-ChildItem $c -Filter *.xlsx)[0].FullName
  python (Join-Path $root "tests\accuracy\pipe_test.py") (Join-Path $out "pipe") $csv $docx $xlsx
  if ($LASTEXITCODE -ne 0) { throw "pipe test failed" }
  "SMOKE TEST PASSED"
} finally {
  if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
}
