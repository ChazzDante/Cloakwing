<#
  Shows what the installer set up for the current Windows user, read through Windows' own
  registry service (some sandboxed shells show a private copy of the registry instead).

    powershell -ExecutionPolicy Bypass -File scripts\show-install.ps1
#>
$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$HKU = [uint32]2147483651
function Reg($method, $path, $name) {
  Invoke-CimMethod -Namespace root\default -ClassName StdRegProv -MethodName $method -Arguments @{ hDefKey = $HKU; sSubKeyName = $path; sValueName = $name }
}
$dir = (Reg GetStringValue "$sid\Software\Cloakwing" "InstallDir").sValue
"Install folder      : $dir" + $(if ($dir -and (Test-Path (Join-Path $dir "Cloakwing.exe"))) { "" } else { "   (app not found there)" })
"Sidebar DLL         : " + (Reg GetStringValue "${sid}_Classes\CLSID\{7B0E6C52-3C1A-4F6B-9E2D-5A1C8D4F2B10}\InprocServer32" "CodeBase").sValue
foreach ($app in "Word", "Excel") {
  $v = (Reg GetDWORDValue "$sid\Software\Microsoft\Office\$app\Addins\Cloakwing.OfficeAddIn" "LoadBehavior").uValue
  "Sidebar in $($app.PadRight(8)) : " + $(if ($null -eq $v) { "not registered" } elseif ($v -eq 3) { "on" } else { "off (LoadBehavior $v)" })
}
"Right-click command : " + (Reg GetStringValue "${sid}_Classes\SystemFileAssociations\.docx\shell\SAReview\command" "").sValue
"Host at sign-in     : " + (Reg GetStringValue "$sid\Software\Microsoft\Windows\CurrentVersion\Run" "CloakwingHost").sValue
$path = (Reg GetExpandedStringValue "$sid\Environment" "Path").sValue
"bin folder on PATH  : " + [bool]($path -split ';' | Where-Object { $_ -like "*\Cloakwing\bin" })
"Send To shortcut    : " + (Test-Path "$env:APPDATA\Microsoft\Windows\SendTo\Cloakwing - masked copy.lnk")
"Start menu shortcut : " + (Test-Path "$env:APPDATA\Microsoft\Windows\Start Menu\Programs\Cloakwing.lnk")
"Data kept in        : $env:LOCALAPPDATA\Cloakwing  (vault, audit log, settings)"
