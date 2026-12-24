# Rebuilds DeskSplit.exe with the C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$out = Join-Path (Split-Path $src) 'DeskSplit.exe'
$fw  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"

# Icon: three desktops side by side, one lit.
Add-Type -AssemblyName System.Drawing
$pngs = foreach ($s in 16, 24, 32, 48, 256) {
    $bmp = New-Object Drawing.Bitmap $s, $s
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $u = $s / 16
    foreach ($c in @(0.5, 3, '#8A93A3'), @(5.75, 1, '#5CC8A8'), @(11, 3, '#8A93A3')) {
        $brush = New-Object Drawing.SolidBrush ([Drawing.ColorTranslator]::FromHtml($c[2]))
        $g.FillRectangle($brush, [single]($c[0] * $u), [single]($c[1] * $u), [single](4.5 * $u), [single]((16 - 2 * $c[1]) * $u))
    }
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    [pscustomobject]@{ Size = $s; Bytes = $ms.ToArray() }
}
$ico = Join-Path $src 'icon.ico'
$w = New-Object IO.BinaryWriter ([IO.File]::Create($ico))
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $w.Write([byte]($p.Size % 256)); $w.Write([byte]($p.Size % 256)); $w.Write([uint16]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$p.Bytes.Length); $w.Write([uint32]$offset)
    $offset += $p.Bytes.Length
}
foreach ($p in $pngs) { $w.Write([byte[]]$p.Bytes) }
$w.Close()

& "$fw\csc.exe" /nologo /codepage:65001 /optimize /platform:x64 /target:winexe "/out:$out" `
    "/win32icon:$ico" "/win32manifest:$src\app.manifest" "/lib:$fw\WPF" `
    /r:PresentationFramework.dll /r:PresentationCore.dll /r:WindowsBase.dll /r:System.Xaml.dll `
    /r:UIAutomationTypes.dll /r:System.Drawing.dll /r:System.Runtime.Serialization.dll `
    "$src\Desktops.cs" "$src\Layouts.cs" "$src\App.cs"
if ($LASTEXITCODE) { throw 'Build failed' }
"Built $out"
