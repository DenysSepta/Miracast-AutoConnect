# Run in Windows PowerShell with -STA after changing AppSymbol in App.xaml.
# The same drawing supplies the sidebar, the native EXE and the WPF window.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\MiracastAutoConnect.Desktop'
[xml]$app = Get-Content -LiteralPath (Join-Path $project 'App.xaml') -Raw -Encoding UTF8
$symbol = $app.SelectSingleNode("//*[local-name()='DrawingImage' and @*[local-name()='Key']='AppSymbol']")
if (!$symbol) { throw 'AppSymbol is missing' }
$symbol.RemoveAttribute('Key','http://schemas.microsoft.com/winfx/2006/xaml')
$image = [Windows.Markup.XamlReader]::Parse($symbol.OuterXml)
$sizes = 16,20,24,28,32,36,40,44,48,64,96,128,256
$frames = foreach ($size in $sizes) {
    $visual = [Windows.Media.DrawingVisual]::new()
    $dc = $visual.RenderOpen()
    $dc.DrawImage($image, [Windows.Rect]::new(0,0,$size,$size))
    $dc.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $png = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $png.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $buffer = [IO.MemoryStream]::new()
    try {
        $png.Save($buffer)
        [pscustomobject]@{ Size = $size; Bytes = $buffer.ToArray() }
    } finally { $buffer.Dispose() }
}

# ICO header and directory followed by one PNG per scale. Zero represents 256.
$assets = Join-Path $project 'Assets'
[void][IO.Directory]::CreateDirectory($assets)
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $assets 'AutoConnect.ico')))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $writer.Write([byte]($frame.Size % 256))
        $writer.Write([byte]($frame.Size % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write($frame.Bytes) }
} finally { $writer.Dispose() }
