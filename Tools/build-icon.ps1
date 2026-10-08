# Renders PCAnalyzer/Assets/Logo.xaml into a multi-size AppIcon.ico (PNG-compressed entries).
# Run with Windows PowerShell after changing the logo:  powershell -File Tools/build-icon.ps1
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

$assets = Join-Path $PSScriptRoot '..\PCAnalyzer\Assets'
$dictionary = [Windows.Markup.XamlReader]::Parse((Get-Content (Join-Path $assets 'Logo.xaml') -Raw))
$logo = $dictionary['AppLogo']

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $visual = New-Object Windows.Media.DrawingVisual
    $context = $visual.RenderOpen()
    $context.DrawImage($logo, (New-Object Windows.Rect 0, 0, $size, $size))
    $context.Close()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $stream = New-Object IO.MemoryStream
    $encoder.Save($stream)
    if ($size -eq 256) { [IO.File]::WriteAllBytes((Join-Path $assets 'AppLogo-256.png'), $stream.ToArray()) }
    , $stream.ToArray()
}

$output = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter $output
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dimension = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
    $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write($image) }
$writer.Flush()
[IO.File]::WriteAllBytes((Join-Path $assets 'AppIcon.ico'), $output.ToArray())
"Wrote AppIcon.ico ($($sizes -join ', ') px)"
