<#
  Builds the per-user installer: installer\out\Cloakwing-<version>.msi

    powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1 [-Version 1.1.0]

  Steps: publish the app, the host, the MCP server and the command line self-contained into
  installer\out\stage (no .NET runtime needed on the target PC), add the bin\sa.cmd and
  bin\cloakwing-mcp.cmd shims that go on PATH, then package that folder with WiX.

  Signing (required for the Microsoft Store and to avoid SmartScreen warnings): pass one of the
  signing methods of scripts\sign-files.ps1. Every unsigned EXE and DLL in the stage folder is
  signed before the WiX step, and the MSI after it. See docs\store-submission.md.

    ... -CertThumbprint <thumbprint>
    ... -PfxPath <file.pfx>            (password in SA_PFX_PASSWORD)

  Without one, the MSI is built unsigned (local testing).

  CI signs in between two runs instead (.github/workflows/release.yml):
    ... -StageOnly      prepare installer\out\stage and stop before WiX
    ... -PackageOnly    package the existing stage folder into the MSI (no publish)
#>
param(
  [string]$Version = "2.1.0",
  [string]$Configuration = "Release",
  [string]$CertThumbprint = "",
  [string]$PfxPath = "",
  [switch]$NoTimestamp,
  [switch]$StageOnly,
  [switch]$PackageOnly
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "installer\out"
$stage = Join-Path $out "stage"

$signing = @{}
if ($CertThumbprint) { $signing.CertThumbprint = $CertThumbprint }
if ($PfxPath) { $signing.PfxPath = $PfxPath }
if ($NoTimestamp) { $signing.NoTimestamp = $true }
$sign = $signing.Count -gt 0 -and -not ($signing.Count -eq 1 -and $NoTimestamp)
$signer = Join-Path $PSScriptRoot "sign-files.ps1"
if ($StageOnly -and $PackageOnly) { throw "Choose -StageOnly or -PackageOnly, not both." }

if (-not $PackageOnly) {
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# Start from clean Release outputs: an earlier ordinary build (the tests) leaves compiled files
# with this machine's paths in them, and publish would reuse them instead of compiling again.
foreach ($project in Get-ChildItem (Join-Path $root "src") -Directory) {
  foreach ($kind in "bin", "obj") {
    $dir = Join-Path $project.FullName (Join-Path $kind $Configuration)
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
  }
}

# Release builds leave out debug symbols (.pdb) and use neutral source paths
# (ContinuousIntegrationBuild), so the files carry no trace of the build machine: no user name,
# no folder layout, no repository URL.
# Each project is published to its own folder, then merged, the app first. Windows file names
# ignore case, so one project's program could silently replace another's (Cloakwing.exe and
# cloakwing.exe once did). A clash between programs, or between names that differ only in case,
# stops the build. Other shared files (the .NET runtime) keep the app's copy, which is the
# Windows desktop runtime and a superset of the command line's.
$parts = Join-Path $env:TEMP ("cw-publish-" + [guid]::NewGuid().ToString("N"))
foreach ($project in "src\Sa.App\Sa.App.csproj", "src\Sa.Cli\Sa.Cli.csproj") {
  $published = Join-Path $parts ([IO.Path]::GetFileNameWithoutExtension($project))
  dotnet publish (Join-Path $root $project) -c $Configuration -r win-x64 --self-contained true -o $published -v q -nologo -p:Version=$Version `
    -p:DebugType=none -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true
  if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
  foreach ($file in Get-ChildItem $published -Recurse -File) {
    $rel = $file.FullName.Substring($published.Length + 1)
    $dest = Join-Path $stage $rel
    if (Test-Path $dest) {
      $existing = (Get-Item $dest).Name
      $same = (Get-FileHash $dest).Hash -eq (Get-FileHash $file.FullName).Hash
      if (-not $same -and ($existing -cne $file.Name -or $file.Extension -eq ".exe")) {
        throw "two projects publish different files named $existing and $rel"
      }
      continue
    }
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    Copy-Item $file.FullName $dest
  }
}
Remove-Item $parts -Recurse -Force

foreach ($needed in "Cloakwing.exe", "Sa.Host.exe", "cloakwing-mcp.exe", "cloakwing-cli.exe", "Addin\Cloakwing.OfficeAddIn.dll", "rules\phipii.yaml", "rules\phipii.yaml.sha256") {
  if (!(Test-Path (Join-Path $stage $needed))) { throw "missing from the stage folder: $needed" }
}

# Nothing in the package may name the build machine's user folder (it gives away the user name).
$needle = $env:USERPROFILE
$latin1 = [Text.Encoding]::GetEncoding(28591)   # one character per byte, so binary files compare exactly
$patterns = @($needle, $latin1.GetString([Text.Encoding]::Unicode.GetBytes($needle)))
foreach ($file in Get-ChildItem $stage -Recurse -File) {
  if ($file.Length -gt 50MB) { continue }   # model and runtime data files, not built here
  $text = $latin1.GetString([IO.File]::ReadAllBytes($file.FullName))
  foreach ($pattern in $patterns) {
    if ($text.IndexOf($pattern, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
      throw "$($file.Name) contains the build machine's user folder ($needle)"
    }
  }
}

# Commands on PATH: small shims, so the install folder itself does not have to be on PATH.
$bin = Join-Path $stage "bin"
New-Item -ItemType Directory -Force $bin | Out-Null
Set-Content (Join-Path $bin "cloakwing.cmd") '@"%~dp0..\cloakwing-cli.exe" %*' -Encoding ascii
Set-Content (Join-Path $bin "cloakwing-mcp.cmd") '@"%~dp0..\cloakwing-mcp.exe" %*' -Encoding ascii

# The rule packs in the package must match their locks.
& (Join-Path $stage "cloakwing-cli.exe") policy show | Out-Host
if ($LASTEXITCODE -ne 0) { throw "a rule pack in the stage folder does not match its lock" }

# Notices that tell AI assistants not to open the install folder (the engine writes the same ones
# into the data folder when it starts).
& (Join-Path $stage "cloakwing-cli.exe") ai-notices $stage | Out-Null
if ($LASTEXITCODE -ne 0) { throw "could not write the AI notices" }

if ($sign) { & $signer -Path $stage @signing }
}
if ($StageOnly) { "Stage ready: $stage"; return }
if (!(Test-Path (Join-Path $stage "Cloakwing.exe"))) { throw "no stage folder to package: run with -StageOnly first" }

dotnet build (Join-Path $root "installer\Cloakwing.Installer.wixproj") -c $Configuration -v q -nologo "-p:ProductVersion=$Version" "-p:StageDir=$stage"
if ($LASTEXITCODE -ne 0) { throw "WiX build failed" }

$msi = Join-Path $out "Cloakwing-$Version.msi"
if (!(Test-Path $msi)) { throw "the MSI was not produced" }
if ($sign) { & $signer -Path $msi @signing }
$hash = (Get-FileHash $msi -Algorithm SHA256).Hash.ToLowerInvariant()
"{0}  {1:N0} MB  sha256 {2}" -f $msi, ((Get-Item $msi).Length / 1MB), $hash
$state = if ($sign) { "Signed by " + (Get-AuthenticodeSignature $msi).SignerCertificate.Subject + "." } else { "NOT SIGNED." }
"$state Install: msiexec /i `"$msi`" /qn    Remove: msiexec /x `"$msi`" /qn [DELETEDATA=1]"
