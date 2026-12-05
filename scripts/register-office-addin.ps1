# Registers (or removes) the Cloakwing sidebar add-in for Word and Excel.
# Current Windows user only: no admin rights, nothing written outside HKEY_CURRENT_USER.
#
#   powershell -ExecutionPolicy Bypass -File scripts\register-office-addin.ps1              # register
#   powershell -ExecutionPolicy Bypass -File scripts\register-office-addin.ps1 -Unregister  # remove
#
# Close Word and Excel first; they read add-in registrations when they start.
param(
  [switch]$Unregister,
  # Registers the add-in switched off, the way an installer leaves it; the app's first-run bar (or
  # Settings) turns it on. Pass -Enable to turn it on here.
  [switch]$Enable,
  # The app folder: holds Sa.Host.exe, and the add-in in its "Addin" subfolder.
  [string]$AppDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "src\Sa.App\bin\Release\net11.0-windows")
)
$ErrorActionPreference = "Stop"

$addInProgId = "Cloakwing.OfficeAddIn"
$classes = @(
  @{ ProgId = $addInProgId;                   Clsid = "{7B0E6C52-3C1A-4F6B-9E2D-5A1C8D4F2B10}"; Type = "Cloakwing.OfficeAddIn.Connect";    Control = $false },
  @{ ProgId = "Cloakwing.ReviewPane";  Clsid = "{C4A9D1E7-82B3-4E5F-A6C0-9D3B7F1E2A44}"; Type = "Cloakwing.OfficeAddIn.ReviewPane"; Control = $true }
)
# 64-bit Office reads the first root, 32-bit Office the second.
$clsidRoots = @("HKCU:\Software\Classes\CLSID", "HKCU:\Software\Classes\Wow6432Node\CLSID")
$officeApps = @("Word", "Excel")

if ($Unregister) {
  foreach ($c in $classes) {
    Remove-Item "HKCU:\Software\Classes\$($c.ProgId)" -Recurse -Force -ErrorAction SilentlyContinue
    foreach ($root in $clsidRoots) { Remove-Item "$root\$($c.Clsid)" -Recurse -Force -ErrorAction SilentlyContinue }
  }
  foreach ($app in $officeApps) {
    Remove-Item "HKCU:\Software\Microsoft\Office\$app\Addins\$addInProgId" -Recurse -Force -ErrorAction SilentlyContinue
  }
  Write-Host "Cloakwing add-in removed from Word and Excel."
  return
}

$dll = Join-Path $AppDir "Addin\Cloakwing.OfficeAddIn.dll"
if (!(Test-Path $dll)) { throw "Add-in not found at $dll. Build it first (see RUN.md) or pass -AppDir." }
$assemblyName = [Reflection.AssemblyName]::GetAssemblyName($dll).FullName
# Plain file URL: the .NET loader does not decode %20, so spaces must stay as spaces.
$codeBase = "file:///" + ((Resolve-Path $dll).Path -replace "\\", "/")

function Set-Default($path, $value) {
  New-Item $path -Force | Out-Null
  Set-ItemProperty $path -Name "(default)" -Value $value
}

foreach ($c in $classes) {
  Set-Default "HKCU:\Software\Classes\$($c.ProgId)" $c.Type
  Set-Default "HKCU:\Software\Classes\$($c.ProgId)\CLSID" $c.Clsid
  foreach ($root in $clsidRoots) {
    $key = "$root\$($c.Clsid)"
    Set-Default $key $c.Type
    Set-Default "$key\ProgId" $c.ProgId
    # Marks the class as a .NET component.
    New-Item "$key\Implemented Categories\{62C8FE65-4EBB-45e7-B440-6E39B2CDBF29}" -Force | Out-Null
    if ($c.Control) { New-Item "$key\Control" -Force | Out-Null }
    $inproc = "$key\InprocServer32"
    Set-Default $inproc "mscoree.dll"
    Set-ItemProperty $inproc -Name "ThreadingModel" -Value "Both"
    Set-ItemProperty $inproc -Name "Class" -Value $c.Type
    Set-ItemProperty $inproc -Name "Assembly" -Value $assemblyName
    Set-ItemProperty $inproc -Name "RuntimeVersion" -Value "v4.0.30319"
    Set-ItemProperty $inproc -Name "CodeBase" -Value $codeBase
  }
}

foreach ($app in $officeApps) {
  $key = "HKCU:\Software\Microsoft\Office\$app\Addins\$addInProgId"
  New-Item $key -Force | Out-Null
  Set-ItemProperty $key -Name "FriendlyName" -Value "Cloakwing"
  Set-ItemProperty $key -Name "Description" -Value "Review and mask sensitive information before sharing a document with an LLM."
  $load = 0; if ($Enable) { $load = 3 }                              # 3 = load at start-up
  Set-ItemProperty $key -Name "LoadBehavior" -Value $load -Type DWord
}

# The sidebar starts the engine from here when it is not already running.
New-Item "HKCU:\Software\Cloakwing" -Force | Out-Null
Set-ItemProperty "HKCU:\Software\Cloakwing" -Name "InstallDir" -Value $AppDir

Write-Host "Cloakwing add-in registered for Word and Excel (this Windows account only)."
Write-Host "Restart Word or Excel, then use Home > Cloakwing > Mask document."
