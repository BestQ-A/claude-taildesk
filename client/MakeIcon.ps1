# Render the TailDesk bridge on a 40 × 40 grid at each native icon size.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationCore,WindowsBase
$teal = [Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(18,102,91))
$mint = [Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(150,235,201))
$nearScreen = [Windows.Media.Pen]::new([Windows.Media.Brushes]::White,3)
$farScreen = [Windows.Media.Pen]::new($mint,3)
$nearScreen.StartLineCap = $nearScreen.EndLineCap = 'Round'
$farScreen.StartLineCap = $farScreen.EndLineCap = 'Round'
$images=foreach($size in @(16,20,24,32,40,48,64,128,256)){
    $visual=[System.Windows.Media.DrawingVisual]::new()
    $dc=$visual.RenderOpen()
    $dc.PushTransform([System.Windows.Media.ScaleTransform]::new($size/40,$size/40))
    $dc.DrawRoundedRectangle($teal,$null,[Windows.Rect]::new(0,0,40,40),11,11)
    $dc.DrawLine($farScreen,[Windows.Point]::new(17,18),[Windows.Point]::new(23,18))
    $dc.DrawRoundedRectangle($null,$nearScreen,[Windows.Rect]::new(6.5,11.5,10,13),2,2)
    $dc.DrawRoundedRectangle($null,$farScreen,[Windows.Rect]::new(23.5,11.5,10,13),2,2)
    $dc.DrawLine($nearScreen,[Windows.Point]::new(11.5,24.5),[Windows.Point]::new(11.5,29))
    $dc.DrawLine($nearScreen,[Windows.Point]::new(8,29),[Windows.Point]::new(15,29))
    $dc.DrawLine($farScreen,[Windows.Point]::new(28.5,24.5),[Windows.Point]::new(28.5,29))
    $dc.DrawLine($farScreen,[Windows.Point]::new(25,29),[Windows.Point]::new(32,29))
    $dc.Pop();$dc.Close()
    $bitmap=[Windows.Media.Imaging.RenderTargetBitmap]::new($size,$size,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $enc=[Windows.Media.Imaging.PngBitmapEncoder]::new()
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $buf=[IO.MemoryStream]::new()
    $enc.Save($buf)
    [pscustomobject]@{Size=$size;Bytes=$buf.ToArray()}
    $buf.Dispose()
}
$stream=[IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot 'app.ico')))
try{
    $stream.Write([uint16]0);$stream.Write([uint16]1);$stream.Write([uint16]$images.Count)
    $offset=6+16*$images.Count
    foreach($img in $images){
        $stream.Write([byte]($img.Size%256));$stream.Write([byte]($img.Size%256))
        $stream.Write([uint16]0);$stream.Write([uint16]1);$stream.Write([uint16]32)
        $stream.Write([uint32]$img.Bytes.Length);$stream.Write([uint32]$offset)
        $offset+=$img.Bytes.Length
    }
    foreach($img in $images){$stream.Write([byte[]]$img.Bytes)}
}finally{$stream.Dispose()}
