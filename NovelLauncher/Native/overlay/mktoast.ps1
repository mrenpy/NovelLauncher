Add-Type -AssemblyName System.Drawing
$W = 420; $H = 104; $S = 3  # рисуем в 3x и даунскейлим — гладкие края
$big = New-Object System.Drawing.Bitmap ($W*$S), ($H*$S)
$g = [System.Drawing.Graphics]::FromImage($big)
$g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'
$g.Clear([System.Drawing.Color]::Transparent)

# Панель
$rect = New-Object System.Drawing.Rectangle 0,0,($W*$S-1),($H*$S-1)
$path = New-Object System.Drawing.Drawing2D.GraphicsPath
$r = 10*$S
$path.AddArc($rect.X,$rect.Y,$r*2,$r*2,180,90)
$path.AddArc($rect.Right-$r*2,$rect.Y,$r*2,$r*2,270,90)
$path.AddArc($rect.Right-$r*2,$rect.Bottom-$r*2,$r*2,$r*2,0,90)
$path.AddArc($rect.X,$rect.Bottom-$r*2,$r*2,$r*2,90,90)
$path.CloseFigure()
$g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(232,20,23,28))), $path)
$g.DrawPath((New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(40,255,255,255), 2)), $path)

# Акцентная полоска слева
$g.FillRectangle((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255,123,85,217))), 14*$S, 20*$S, 5*$S, 64*$S)

# Текст (кириллица — кодами, чтобы не зависеть от кодировки файла)
$f1 = New-Object System.Drawing.Font -ArgumentList "Segoe UI",(13*$S),([System.Drawing.FontStyle]::Bold),([System.Drawing.GraphicsUnit]::Pixel)
$f2 = New-Object System.Drawing.Font -ArgumentList "Segoe UI",(10*$S),([System.Drawing.FontStyle]::Regular),([System.Drawing.GraphicsUnit]::Pixel)
$t1 = -join ([char[]](0x0421,0x043A,0x0440,0x0438,0x043D,0x0448,0x043E,0x0442,0x20,0x0441,0x043E,0x0445,0x0440,0x0430,0x043D,0x0451,0x043D))
$t2 = "F12 " + [char]0x2014 + " " + (-join ([char[]](0x0441,0x0434,0x0435,0x043B,0x0430,0x0442,0x044C,0x20,0x0435,0x0449,0x0451,0x20,0x043E,0x0434,0x0438,0x043D)))
$g.DrawString($t1, $f1, [System.Drawing.Brushes]::White, 32*$S, 18*$S)
$g.DrawString($t2, $f2, (New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(160,255,255,255))), 32*$S, 58*$S)

$bmp = New-Object System.Drawing.Bitmap $W, $H
$g2 = [System.Drawing.Graphics]::FromImage($bmp)
$g2.InterpolationMode = 'HighQualityBicubic'
$g2.DrawImage($big, 0, 0, $W, $H)
$bmp.Save("D:\NL\NovelLauncher\Native\overlay\res\toast.png")
$g.Dispose(); $g2.Dispose(); $big.Dispose(); $bmp.Dispose()
Write-Output "toast.png baked"
