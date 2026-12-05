# package-msix.ps1 - build, package, and sign the Cloakwing MSIX.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\package-msix.ps1
param(
  [string]$Configuration = "Release",
  [string]$OutMsix = "Cloakwing.msix"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $env:ProgramFiles "dotnet\dotnet.exe"
if (!(Test-Path $dotnet)) { $dotnet = "dotnet" }

# 1. Publish the WPF app (self-contained) into a layout folder. The app bundles the engine service.
$layout = Join-Path $root "out\layout"
if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
Write-Host "Publishing app ..."
& $dotnet publish (Join-Path $root "src\Sa.App\Sa.App.csproj") `
    -c $Configuration -r win-x64 --self-contained true -p:PublishSingleFile=false -o $layout | Out-Null
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

# 2. Copy the manifest + assets (logos) into the layout.
Copy-Item (Join-Path $root "packaging\AppxManifest.xml") (Join-Path $layout "AppxManifest.xml") -Force
$assets = Join-Path $root "packaging\Assets"
if (!(Test-Path $assets)) { & (Join-Path $root "scripts\generate-logos.ps1") | Out-Null }
New-Item -ItemType Directory -Force -Path (Join-Path $layout "Assets") | Out-Null
Copy-Item (Join-Path $root "packaging\Assets\*") (Join-Path $layout "Assets") -Force

# 3. Locate makeappx + signtool from the Windows SDK.
$makeappx = (Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction Stop |
             Sort-Object FullName | Select-Object -First 1).FullName
$signtool = (Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction Stop |
             Sort-Object FullName | Select-Object -First 1).FullName

# 4. Self-signed code-signing cert (for local/testing). Use an EV/OV cert for real distribution.
Write-Host "Generating self-signed certificate ..."
$cert = New-SelfSignedCertificate -Subject "CN=Cloakwing" -Type CodeSigningCert `
    -CertStoreLocation Cert:\CurrentUser\My -NotAfter (Get-Date).AddYears(2)
$thumb = $cert.Thumbprint

# 5. Package.
$msix = Join-Path $root "out\$OutMsix"
New-Item -ItemType Directory -Force -Path (Split-Path $msix) | Out-Null
Write-Host "Packaging MSIX ..."
& $makeappx pack /d $layout /p $msix | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx failed" }

# 6. Sign.
Write-Host "Signing MSIX ..."
& $signtool sign /fd SHA256 /sha1 $thumb $msix | Out-Null
if ($LASTEXITCODE -ne 0) { throw "signtool failed" }

Write-Host ""
Write-Host "Done: $msix"
Write-Host "Self-signed cert thumbprint: $thumb (for local testing only - use a trusted EV/OV cert for distribution)"
Write-Host "To install locally: Add-AppxPackage -Path `"$msix`""
