<#
  Builds Cloakwing for Claude, no installer needed:

    powershell -ExecutionPolicy Bypass -File scripts\build-claude-plugin.ps1 [-Version 2.0.0]

  Produces, in installer\out:
    Cloakwing-claude-plugin-<version>.zip   a Claude plugin (Claude Code, and Cowork on this PC):
                                            the MCP server, the engine and the mask-before-sharing skill
    Cloakwing-<version>.mcpb                a Claude Desktop extension (local tools in ordinary chat)
    claude-plugin\cloakwing\                the unzipped plugin, for: claude --plugin-dir <that folder>

  Both carry only the engine (Sa.Host.exe) and the MCP server (cloakwing-mcp.exe), self-contained,
  under server\. The server starts the engine when needed and the engine exits with it. A
  vault-guard.on marker keeps the vault closed to AI tools wherever Claude unpacks the files.
#>
param(
  [string]$Version = "2.0.0",
  [string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root "installer\out"
$template = Join-Path $root "packaging\claude"
$pluginDir = Join-Path $out "claude-plugin\cloakwing"
$server = Join-Path $out "claude-server"

foreach ($dir in $pluginDir, $server) { if (Test-Path $dir) { Remove-Item $dir -Recurse -Force } }
New-Item -ItemType Directory -Force $server | Out-Null

# Start from clean Release outputs: an earlier ordinary build (the tests) leaves compiled files
# with this machine's paths in them, and publish would reuse them instead of compiling again.
foreach ($project in Get-ChildItem (Join-Path $root "src") -Directory) {
  foreach ($kind in "bin", "obj") {
    $dir = Join-Path $project.FullName (Join-Path $kind $Configuration)
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
  }
}

# Publish the engine and the MCP server, each to its own folder, then merge them (same clash rule
# as the installer: two different programs, or names that differ only in case, stop the build).
$parts = Join-Path $env:TEMP ("cw-plugin-" + [guid]::NewGuid().ToString("N"))
foreach ($project in "src\Sa.Host\Sa.Host.csproj", "src\Sa.Mcp\Sa.Mcp.csproj") {
  $published = Join-Path $parts ([IO.Path]::GetFileNameWithoutExtension($project))
  dotnet publish (Join-Path $root $project) -c $Configuration -r win-x64 --self-contained true -o $published -v q -nologo -p:Version=$Version `
    -p:DebugType=none -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true
  if ($LASTEXITCODE -ne 0) { throw "publish failed: $project" }
  foreach ($file in Get-ChildItem $published -Recurse -File) {
    $rel = $file.FullName.Substring($published.Length + 1)
    $dest = Join-Path $server $rel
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

foreach ($needed in "Sa.Host.exe", "cloakwing-mcp.exe", "rules\phipii.yaml", "rules\phipii.yaml.sha256", "models\bert-ner\bert-ner-int8.onnx") {
  if (!(Test-Path (Join-Path $server $needed))) { throw "missing from the server folder: $needed" }
}

# The vault guard is always on in these packages (see VaultGuard.MarkerFile).
Set-Content (Join-Path $server "vault-guard.on") "Cloakwing release package: AI tools may not restore original values." -Encoding ascii

# Nothing in the package may name the build machine's user folder (it gives away the user name).
$needle = $env:USERPROFILE
$latin1 = [Text.Encoding]::GetEncoding(28591)
$patterns = @($needle, $latin1.GetString([Text.Encoding]::Unicode.GetBytes($needle)))
foreach ($file in Get-ChildItem $server -Recurse -File) {
  if ($file.Length -gt 50MB) { continue }
  $text = $latin1.GetString([IO.File]::ReadAllBytes($file.FullName))
  foreach ($pattern in $patterns) {
    if ($text.IndexOf($pattern, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
      throw "$($file.Name) contains the build machine's user folder ($needle)"
    }
  }
}

function Copy-Template([string]$from, [string]$to) {
  foreach ($file in Get-ChildItem $from -Recurse -File -Force) {
    $dest = Join-Path $to $file.FullName.Substring($from.Length + 1)
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    if ($file.Extension -eq ".png") { Copy-Item $file.FullName $dest; continue }
    $text = [IO.File]::ReadAllText($file.FullName).Replace("{{VERSION}}", $Version)
    [IO.File]::WriteAllText($dest, $text, (New-Object Text.UTF8Encoding $false))
  }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
function New-Zip([string]$folder, [string]$zip) {
  if (Test-Path $zip) { Remove-Item $zip -Force }
  # Entry names with forward slashes: Windows PowerShell's CreateFromDirectory writes backslashes,
  # which other unzip tools (Claude's included) read as one long file name instead of folders.
  Add-Type -AssemblyName System.IO.Compression
  $stream = [IO.File]::Open($zip, [IO.FileMode]::CreateNew)
  $archive = New-Object IO.Compression.ZipArchive($stream, [IO.Compression.ZipArchiveMode]::Create)
  try {
    foreach ($file in Get-ChildItem $folder -Recurse -File -Force) {
      $name = $file.FullName.Substring($folder.Length + 1).Replace('\', '/')
      $entry = $archive.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
      $entry.LastWriteTime = $file.LastWriteTime
      $in = [IO.File]::OpenRead($file.FullName); $outStream = $entry.Open()
      try { $in.CopyTo($outStream) } finally { $outStream.Dispose(); $in.Dispose() }
    }
  } finally { $archive.Dispose(); $stream.Dispose() }
  $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
  "{0}  {1:N0} MB  sha256 {2}" -f $zip, ((Get-Item $zip).Length / 1MB), $hash
}

# 1. The Claude plugin.
Copy-Template (Join-Path $template "plugin") $pluginDir
Copy-Item (Join-Path $root "LICENSE") $pluginDir
Copy-Item $server (Join-Path $pluginDir "server") -Recurse
$pluginZip = Join-Path $out "Cloakwing-claude-plugin-$Version.zip"
New-Zip $pluginDir $pluginZip
if ((Get-Item $pluginZip).Length -gt 200MB) { Write-Warning "The plugin is over 200 MB: Claude's Upload plugin will refuse it (Claude Code still loads it)." }

# 2. The Claude Desktop extension (.mcpb is a zip with manifest.json at its root).
$mcpbDir = Join-Path $out "claude-mcpb"
if (Test-Path $mcpbDir) { Remove-Item $mcpbDir -Recurse -Force }
Copy-Template (Join-Path $template "mcpb") $mcpbDir
Copy-Item (Join-Path $root "LICENSE") $mcpbDir
Copy-Item (Join-Path $template "plugin\.claude-plugin\icon.png") $mcpbDir
Copy-Item $server (Join-Path $mcpbDir "server") -Recurse
New-Zip $mcpbDir (Join-Path $out "Cloakwing-$Version.mcpb")
Remove-Item $mcpbDir -Recurse -Force
Remove-Item $server -Recurse -Force

# 3. The marketplace entry. Claude installs the plugin from the release asset and checks its hash,
# so this file must be committed together with uploading exactly this zip to release v<version>.
$sha = (Get-FileHash $pluginZip -Algorithm SHA256).Hash.ToLowerInvariant()
$marketplace = [ordered]@{
  name = "cloakwing"
  owner = [ordered]@{ name = "ChazzDante"; url = "https://github.com/ChazzDante" }
  description = "Cloakwing: mask personal and health details on your PC before Claude reads them."
  plugins = @([ordered]@{
    name = "cloakwing"
    displayName = "Cloakwing"
    description = "Masks names, record numbers, dates of birth and other personal and health details in local files before Claude reads them. Windows, runs entirely on your PC."
    version = $Version
    category = "security"
    tags = @("privacy", "phi", "pii", "hipaa", "windows")
    source = [ordered]@{
      source = "archive"
      url = "https://github.com/ChazzDante/Cloakwing/releases/download/v$Version/Cloakwing-claude-plugin-$Version.zip"
      sha256 = $sha
    }
  })
}
$mpFile = Join-Path $root ".claude-plugin\marketplace.json"
New-Item -ItemType Directory -Force (Split-Path $mpFile) | Out-Null
[IO.File]::WriteAllText($mpFile, ($marketplace | ConvertTo-Json -Depth 6) + "`n", (New-Object Text.UTF8Encoding $false))
"Wrote $mpFile (sha256 $sha). Upload the zip to release v$Version, then commit this file."
