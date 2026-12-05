# generate-logos.ps1 - create placeholder MSIX logo PNGs (solid accent + "SA" mark).
# Usage: powershell -ExecutionPolicy Bypass -File scripts\generate-logos.ps1
Add-Type -AssemblyName System.Drawing

$out = Join-Path (Split-Path -Parent $PSScriptRoot) "packaging\Assets"
New-Item -ItemType Directory -Force -Path $out | Out-Null

function New-Logo([string]$name, [int]$w, [int]$h, [bool]$text) {
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::FromArgb(0, 120, 212))  # #0078D4 accent
    if ($text) {
        $font = New-Object System.Drawing.Font "Segoe UI", ([Math]::Max(10, [int]($h * 0.4))), ([System.Drawing.FontStyle]::Bold)
        $sf = New-Object System.Drawing.StringFormat
        $sf.Alignment = [System.Drawing.StringAlignment]::Center
        $sf.LineAlignment = [System.Drawing.StringAlignment]::Center
        $rect = New-Object System.Drawing.RectangleF 0, 0, $w, $h
        $g.DrawString("SA", $font, [System.Drawing.Brushes]::White, $rect, $sf)
    }
    $bmp.Save((Join-Path $out $name), [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
}

New-Logo "StoreLogo.png" 50 50 $true
New-Logo "Square150x150Logo.png" 150 150 $true
New-Logo "Square44x44Logo.png" 44 44 $false
New-Logo "Square71x71Logo.png" 71 71 $false
New-Logo "Wide310x150Logo.png" 310 150 $true

Write-Host "Logos written to $out"
