# Regenerate the original ShareUSB application icon. Windows/System.Drawing is used only at build time.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$output = Join-Path (Split-Path $PSScriptRoot -Parent) 'Dorbit.ShareUSB.App/Resources'
$bitmap = [Drawing.Bitmap]::new(1024, 1024)
$graphics = [Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.ScaleTransform(4, 4)
$shape = [Drawing.Drawing2D.GraphicsPath]::new()
$shape.AddArc(8, 8, 80, 80, 180, 90)
$shape.AddArc(168, 8, 80, 80, 270, 90)
$shape.AddArc(168, 168, 80, 80, 0, 90)
$shape.AddArc(8, 168, 80, 80, 90, 90)
$shape.CloseFigure()
$gradient = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(24, 8), [Drawing.Point]::new(232, 248), [Drawing.ColorTranslator]::FromHtml('#2563EB'), [Drawing.ColorTranslator]::FromHtml('#0B2455'))
$graphics.FillPath($gradient, $shape)
$outline = [Drawing.Pen]::new([Drawing.Color]::FromArgb(55, 147, 197, 253), 2)
$graphics.DrawPath($outline, $shape)
$white = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#F8FAFC'))
$mint = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#5EEAD4'))
$pen = [Drawing.Pen]::new($white, 12)
$pen.StartCap = [Drawing.Drawing2D.LineCap]::Round
$pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
$pen.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
$graphics.DrawLine($pen, 128, 69, 128, 175)
$graphics.DrawLines($pen, [Drawing.Point[]]@([Drawing.Point]::new(128, 127), [Drawing.Point]::new(80, 101), [Drawing.Point]::new(80, 84)))
$graphics.DrawLines($pen, [Drawing.Point[]]@([Drawing.Point]::new(128, 150), [Drawing.Point]::new(176, 122), [Drawing.Point]::new(176, 104)))
$graphics.FillPolygon($white, [Drawing.Point[]]@([Drawing.Point]::new(128, 42), [Drawing.Point]::new(109, 72), [Drawing.Point]::new(147, 72)))
$graphics.FillRectangle($mint, 66, 60, 28, 28)
$graphics.FillEllipse($mint, 161, 77, 30, 30)
$graphics.DrawEllipse($pen, 110, 171, 36, 36)
$graphics.Dispose()
$images = @()
foreach ($size in @(16, 20, 24, 32, 40, 48, 64, 128, 256)) {
    $scaled = [Drawing.Bitmap]::new($size, $size)
    $canvas = [Drawing.Graphics]::FromImage($scaled)
    $canvas.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $canvas.DrawImage($bitmap, 0, 0, $size, $size)
    $stream = [IO.MemoryStream]::new()
    $scaled.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
    $images += ,@($size, $stream.ToArray())
    if ($size -eq 256) { $scaled.Save((Join-Path $output 'ShareUSB.png'), [Drawing.Imaging.ImageFormat]::Png) }
    $stream.Dispose(); $canvas.Dispose(); $scaled.Dispose()
}
$file = [IO.File]::Create((Join-Path $output 'ShareUSB.ico'))
$writer = [IO.BinaryWriter]::new($file)
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($entry in $images) {
    $dimension = if ($entry[0] -eq 256) { 0 } else { $entry[0] }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
    $writer.Write([byte]0); $writer.Write([byte]0); $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$entry[1].Length); $writer.Write([uint32]$offset)
    $offset += $entry[1].Length
}
foreach ($entry in $images) { $writer.Write([byte[]]$entry[1]) }
$writer.Dispose(); $bitmap.Dispose(); $shape.Dispose(); $gradient.Dispose(); $outline.Dispose(); $white.Dispose(); $mint.Dispose(); $pen.Dispose()
