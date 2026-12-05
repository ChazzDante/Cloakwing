<#
  Authenticode-signs files for distribution. Used by build-installer.ps1; can be run on its own.

    powershell -ExecutionPolicy Bypass -File scripts\sign-files.ps1 -Path <file or folder>... <one signing method>

  Signing methods (choose one):
    -TrustedSigningMetadata <metadata.json> -TrustedSigningDlib <Azure.CodeSigning.Dlib.dll>
        Microsoft Trusted Signing (Azure). Sign in first with the Azure CLI (az login) or set the
        AZURE_* environment variables; see docs\store-submission.md.
    -CertThumbprint <thumbprint>
        A code-signing certificate in Cert:\CurrentUser\My (for example on a USB token).
    -PfxPath <file.pfx>
        A certificate file; its password is read from the SA_PFX_PASSWORD environment variable.

  Every .exe, .dll and .msi under -Path that is not already validly signed (Microsoft's own .NET
  files are) gets signed with SHA-256 and an RFC 3161 timestamp, so the signature stays valid after
  the certificate expires. -NoTimestamp skips the timestamp (local tests only: it contacts a
  timestamp server otherwise).
#>
param(
  [Parameter(Mandatory)] [string[]]$Path,
  [string]$TrustedSigningMetadata = "",
  [string]$TrustedSigningDlib = "",
  [string]$CertThumbprint = "",
  [string]$PfxPath = "",
  [string]$TimestampUrl = "",
  [string]$Description = "Cloakwing",
  [switch]$NoTimestamp
)
$ErrorActionPreference = "Stop"

$methods = @($TrustedSigningMetadata, $CertThumbprint, $PfxPath) | Where-Object { $_ }
if ($methods.Count -ne 1) { throw "Choose exactly one signing method: -TrustedSigningMetadata, -CertThumbprint or -PfxPath." }

$signtool = (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" -ErrorAction SilentlyContinue |
             Sort-Object FullName | Select-Object -Last 1).FullName
if (!$signtool) { throw "signtool.exe not found: install the Windows SDK (Signing Tools for Desktop Apps)." }

$how = @()
if ($TrustedSigningMetadata) {
  if (!(Test-Path $TrustedSigningMetadata)) { throw "Trusted Signing metadata not found: $TrustedSigningMetadata" }
  if (!(Test-Path $TrustedSigningDlib)) { throw "Trusted Signing dlib not found (Azure.CodeSigning.Dlib.dll): $TrustedSigningDlib" }
  $how = @("/dlib", $TrustedSigningDlib, "/dmdf", $TrustedSigningMetadata)
  if (!$TimestampUrl) { $TimestampUrl = "http://timestamp.acs.microsoft.com" }
} elseif ($CertThumbprint) {
  $how = @("/sha1", $CertThumbprint)
} else {
  if (!(Test-Path $PfxPath)) { throw "PFX not found: $PfxPath" }
  if (!$env:SA_PFX_PASSWORD) { throw "Set SA_PFX_PASSWORD to the PFX password." }
  $how = @("/f", $PfxPath, "/p", $env:SA_PFX_PASSWORD)
}
if (!$TimestampUrl) { $TimestampUrl = "http://timestamp.digicert.com" }
$stamp = if ($NoTimestamp) { @() } else { @("/tr", $TimestampUrl, "/td", "SHA256") }

# What to sign: our own and third-party files that carry no valid signature yet.
$files = foreach ($p in $Path) {
  if (Test-Path $p -PathType Container) { Get-ChildItem $p -Recurse -File -Include *.exe, *.dll, *.msi }
  else { Get-Item $p }
}
$todo = @($files | Where-Object { (Get-AuthenticodeSignature $_.FullName).Status -ne "Valid" } | ForEach-Object FullName)
"Signing {0} of {1} file(s) ({2} already signed)." -f $todo.Count, @($files).Count, (@($files).Count - $todo.Count)

for ($i = 0; $i -lt $todo.Count; $i += 40) {
  $batch = $todo[$i..([Math]::Min($i + 39, $todo.Count - 1))]
  & $signtool sign /fd SHA256 @how @stamp /d $Description @batch | Out-Null
  if ($LASTEXITCODE -ne 0) { throw "signtool failed (batch starting with $($batch[0]))" }
}

# Every file must now carry a signature (Valid with a trusted certificate; with a test
# certificate Windows reports it as not trusted, which is expected).
$unsigned = @($todo | Where-Object { (Get-AuthenticodeSignature $_).SignerCertificate -eq $null })
if ($unsigned.Count) { throw "still unsigned: $($unsigned -join ', ')" }
"Signed {0} file(s)." -f $todo.Count
