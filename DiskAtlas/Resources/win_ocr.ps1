param([string]$Path, [switch]$Worker)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
$null = [Windows.Media.Ocr.OcrEngine,Windows.Foundation,ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder,Windows.Foundation,ContentType=WindowsRuntime]
$methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
$asTaskGeneric = ($methods | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -like 'IAsyncOperation?1' })[0]
$asAction = ($methods | Where-Object { $_.Name -eq 'AsTask' -and !$_.IsGenericMethod -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncAction' })[0]
function Await($operation, $resultType) {
    $task = $asTaskGeneric.MakeGenericMethod($resultType).Invoke($null, @($operation))
    $task.GetAwaiter().GetResult()
}
function Await-Action($operation) {
    $task = $asAction.Invoke($null, @($operation))
    $task.GetAwaiter().GetResult() | Out-Null
}
function Close-WinRt($value) {
    if ($null -ne $value) { try { $value.Dispose() } catch { } }
}
$engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
if ($null -eq $engine) { Write-Output 'NO_OCR_ENGINE'; exit 1 }
$maxDim = [Math]::Min(2300, [int][Windows.Media.Ocr.OcrEngine]::MaxImageDimension)
$maxFrames = 96
$maxText = 750000

# Use at most one installed complementary recognizer; English resolves split Latin words
# on a CJK profile, and a CJK recognizer is useful for Han/Kana/Hangul on an English profile.
$primaryTag = [string]$engine.RecognizerLanguage.LanguageTag
$primaryCjk = $primaryTag -match '^(zh|ja|ko)(-|$)'
$otherEngine = $null
if ($primaryCjk -or $primaryTag -match '^en(-|$)') {
    try {
        foreach ($language in [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages) {
            $tag = [string]$language.LanguageTag
            if (($primaryCjk -and $tag -match '^en(-|$)') -or
                (!$primaryCjk -and $tag -match '^(zh|ja|ko)(-|$)')) {
                $otherEngine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($language)
                if ($null -ne $otherEngine) { break }
            }
        }
    } catch { }
}
$cjkPattern = '[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af\uf900-\ufaff]'
$latinPattern = '[A-Za-z]'
$script:pixelHelperLoaded = $false

function Get-Boxes($ocrResult) {
    if ($null -eq $ocrResult) { return }
    foreach ($line in $ocrResult.Lines) {
        if ([string]::IsNullOrWhiteSpace($line.Text)) { continue }
        $x = [double]::PositiveInfinity; $y = $x; $right = 0.0; $bottom = 0.0
        foreach ($word in $line.Words) {
            $bounds = $word.BoundingRect
            $x = [Math]::Min($x, [double]$bounds.X)
            $y = [Math]::Min($y, [double]$bounds.Y)
            $right = [Math]::Max($right, [double]$bounds.X + $bounds.Width)
            $bottom = [Math]::Max($bottom, [double]$bounds.Y + $bounds.Height)
        }
        if ($right -gt $x -and $bottom -gt $y) {
            [pscustomobject]@{ X = $x; Y = $y; R = $right; B = $bottom; Text = [string]$line.Text }
        }
    }
}

function Get-LanguageText($bitmap) {
    $first = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
    if ($null -eq $otherEngine) {
        if ($null -eq $first) { return '' }
        return (@($first.Lines | ForEach-Object { $_.Text }) -join [char]10)
    }
    try { $second = Await ($otherEngine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult]) }
    catch {
        if ($null -eq $first) { return '' }
        return (@($first.Lines | ForEach-Object { $_.Text }) -join [char]10)
    }
    $a = @(Get-Boxes $first); $b = @(Get-Boxes $second)
    $used = New-Object 'System.Collections.Generic.HashSet[int]'
    $output = New-Object 'System.Collections.Generic.List[object]'
    foreach ($p in $a) {
        $related = New-Object 'System.Collections.Generic.List[object]'
        for ($i = 0; $i -lt $b.Count; $i++) {
            if ($used.Contains($i)) { continue }
            $q = $b[$i]
            $w = [Math]::Min($p.R, $q.R) - [Math]::Max($p.X, $q.X)
            $h = [Math]::Min($p.B, $q.B) - [Math]::Max($p.Y, $q.Y)
            if ($w -ge 0.2 * [Math]::Min($p.R - $p.X, $q.R - $q.X) -and
                $h -ge 0.45 * [Math]::Min($p.B - $p.Y, $q.B - $q.Y)) {
                [void]$used.Add($i); $related.Add($q)
            }
        }
        $alt = (@($related | Sort-Object X | ForEach-Object { $_.Text }) -join ' ')
        $text = $p.Text
        if ($primaryCjk -and $alt -match $latinPattern) {
            $han = [regex]::Matches($text, $cjkPattern).Count
            $isolatedNoise = $false
            if ($han -eq 1 -and $text -match ('[A-Za-z]{2,}\s+' + $cjkPattern + '\s+[A-Za-z]{2,}')) {
                foreach ($word in [regex]::Matches($text, '[A-Za-z]{3,}')) {
                    if ([regex]::IsMatch($alt, '\b' + [regex]::Escape($word.Value) + '\b', 'IgnoreCase')) {
                        $isolatedNoise = $true; break
                    }
                }
            }
            if ($han -eq 0 -or $isolatedNoise) { $text = $alt }
        }
        if (!$primaryCjk -and [regex]::Matches($alt, $cjkPattern).Count -ge 2 -and $text -notmatch '[A-Za-z]{3}') { $text = $alt }
        $output.Add([pscustomobject]@{ X = $p.X; Y = $p.Y; Text = $text })
    }
    for ($i = 0; $i -lt $b.Count; $i++) {
        if ($used.Contains($i)) { continue }
        $q = $b[$i]
        if (($primaryCjk -and $q.Text -match '[A-Za-z]{2}') -or
            (!$primaryCjk -and [regex]::Matches($q.Text, $cjkPattern).Count -ge 2) -or $a.Count -eq 0) { $output.Add($q) }
    }
    return (@($output | Sort-Object Y, X | ForEach-Object { $_.Text }) -join [char]10)
}

function Add-PixelHelper {
    if ($script:pixelHelperLoaded) { return }
    Add-Type -TypeDefinition @'
namespace DiskAtlasOcr {
    public static class Pixels {
        public static int Pick(byte[] p) {
            long light = 0, alpha = 0; bool transparent = false;
            for (int i = 0; i < p.Length; i += 4) {
                int a = p[i+3];
                if (a < 255) transparent = true;
                // The BGRA channels are already premultiplied by alpha.
                light += p[i] * 19 + p[i+1] * 183 + p[i+2] * 54;
                alpha += a;
            }
            if (!transparent) return -1;
            return light > alpha * 160 ? 0 : 255;
        }
        public static void Composite(byte[] p, int background) {
            for (int i = 0; i < p.Length; i += 4) {
                int a = p[i+3];
                if (a == 255) continue;
                if (background != 0) {
                    int complement = 255 - a;
                    p[i] = (byte)(p[i] + complement);
                    p[i+1] = (byte)(p[i+1] + complement);
                    p[i+2] = (byte)(p[i+2] + complement);
                }
                p[i+3] = 255;
            }
        }
    }
}
'@
    $script:pixelHelperLoaded = $true
}

function Get-CompositeText($bitmap, $frame) {
    Add-PixelHelper
    $len = [uint32]($bitmap.PixelWidth * $bitmap.PixelHeight * 4)
    $buffer = New-Object Windows.Storage.Streams.Buffer -ArgumentList $len
    $buffer.Length = $len
    $bitmap.CopyToBuffer($buffer)
    $pixels = [System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions]::ToArray($buffer)
    $background = [DiskAtlasOcr.Pixels]::Pick($pixels)
    if ($background -lt 0) { return Get-LanguageText $bitmap }
    [DiskAtlasOcr.Pixels]::Composite($pixels, $background)
    $bitmap.CopyFromBuffer([System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions]::AsBuffer($pixels))
    $text = [string](Get-LanguageText $bitmap)
    if (![string]::IsNullOrWhiteSpace($text)) { return $text }
    $alternate = [System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions]::ToArray($buffer)
    [DiskAtlasOcr.Pixels]::Composite($alternate, (255 - $background))
    $bitmap.CopyFromBuffer([System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions]::AsBuffer($alternate))
    return Get-LanguageText $bitmap
}

function Get-FrameText($frame, [bool]$opaque = $false) {
    $longest = [Math]::Max([double]$frame.PixelWidth, [double]$frame.PixelHeight)
    if ($longest -le 0) { return '' }
    $bitmap = $null
    try {
        if ($longest -gt $maxDim) {
            $scale = $maxDim / $longest
            $t = New-Object Windows.Graphics.Imaging.BitmapTransform
            $t.ScaledWidth = [uint32][Math]::Max(1, [Math]::Round($frame.PixelWidth * $scale))
            $t.ScaledHeight = [uint32][Math]::Max(1, [Math]::Round($frame.PixelHeight * $scale))
            $bitmap = Await ($frame.GetSoftwareBitmapAsync([Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8, [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied, $t, [Windows.Graphics.Imaging.ExifOrientationMode]::IgnoreExifOrientation, [Windows.Graphics.Imaging.ColorManagementMode]::DoNotColorManage)) ([Windows.Graphics.Imaging.SoftwareBitmap])
        } else {
            $bitmap = Await ($frame.GetSoftwareBitmapAsync([Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8, [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied)) ([Windows.Graphics.Imaging.SoftwareBitmap])
        }
        if ($opaque) { return Get-LanguageText $bitmap }
        return Get-CompositeText $bitmap $frame
    } finally { Close-WinRt $bitmap }
}

function Read-Recognition($request, $onPage) {
    $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync([string]$request.Path)) ([Windows.Storage.StorageFile])
    $bodyCount = 0
    if ($request.Kind -eq 'pdf') {
        $null = [Windows.Data.Pdf.PdfDocument,Windows.Data.Pdf,ContentType=WindowsRuntime]
        $null = [Windows.Storage.Streams.InMemoryRandomAccessStream,Windows.Storage.Streams,ContentType=WindowsRuntime]
        $pdf = Await ([Windows.Data.Pdf.PdfDocument]::LoadFromFileAsync($file)) ([Windows.Data.Pdf.PdfDocument])
        try {
            $requested = @($request.Pages)
            if ($requested.Count -eq 0 -or $null -eq $requested[0]) {
                if ($pdf.PageCount -eq 0) { return }
                $requested = @(1..[Math]::Min([int]$pdf.PageCount, $maxFrames))
            }
            foreach ($number in ($requested | Select-Object -First $maxFrames)) {
                if ($number -lt 1 -or $number -gt $pdf.PageCount) { continue }
                $page = $null; $stream = $null
                try {
                    $page = $pdf.GetPage([uint32]($number - 1))
                    $shape = $page.Size
                    $scale = $maxDim / [Math]::Max([double]$shape.Width, [double]$shape.Height)
                    $opts = New-Object Windows.Data.Pdf.PdfPageRenderOptions
                    $opts.BackgroundColor = [Windows.UI.Colors,Windows.UI,ContentType=WindowsRuntime]::White
                    $opts.DestinationWidth = [uint32][Math]::Max(1, [Math]::Floor($shape.Width * $scale))
                    $opts.DestinationHeight = [uint32][Math]::Max(1, [Math]::Floor($shape.Height * $scale))
                    $stream = New-Object Windows.Storage.Streams.InMemoryRandomAccessStream
                    Await-Action ($page.RenderToStreamAsync($stream, $opts))
                    $stream.Seek(0)
                    $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                    $text = [string](Get-FrameText $decoder $true)
                    & $onPage @{ Number = [int]$number; Text = $text }
                    $bodyCount += $text.Length
                    if ($bodyCount -ge $maxText) { break }
                } finally { Close-WinRt $stream; Close-WinRt $page }
            }
        } finally { Close-WinRt $pdf }
        return
    }

    $imageStream = $null
    try {
        $imageStream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
        $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($imageStream)) ([Windows.Graphics.Imaging.BitmapDecoder])
        $frames = if ($request.Kind -eq 'tiff') { [Math]::Min([int]$decoder.FrameCount, $maxFrames) } else { 1 }
        for ($i = 0; $i -lt $frames; $i++) {
            $frame = if ($i -eq 0) { $decoder } else { Await ($decoder.GetFrameAsync([uint32]$i)) ([Windows.Graphics.Imaging.BitmapFrame]) }
            $suffix = [System.IO.Path]::GetExtension([string]$request.Path).ToLowerInvariant()
            $photographic = $suffix -eq '.jpg' -or $suffix -eq '.jpeg'
            $text = [string](Get-FrameText $frame $photographic)
            & $onPage @{ Number = $i + 1; Text = $text }
            $bodyCount += $text.Length
            if ($bodyCount -ge $maxText) { break }
        }
    } finally { Close-WinRt $imageStream }
}

function Get-WorkerIssue($exception, [bool]$raster) {
    # Explicit WIC format/corrupt/unrecognized-image errors are definitive for raster files.
    $invalidImage = @(
        '88982F07', '88982F0B', '88982F46', '88982F50', '88982F51', '88982F52',
        '88982F60', '88982F61', '88982F62', '88982F63', '88982F70', '88982F72',
        '88982F80', '88982F8F', '88982F95', '88982F96'
    )
    $resource = @('8007000E', '80070027', '80070070', '800705AD', '80070718')
    while ($null -ne $exception) {
        $code = $exception.HResult.ToString('X8')
        if ($resource -contains $code) { return '@@RESOURCE@@' }
        if ($raster -and $invalidImage -contains $code) { return '@@INVALID@@' }
        $exception = $exception.InnerException
    }
    return '@@ERR@@'
}

$utf8 = New-Object System.Text.UTF8Encoding($false)
$writer = New-Object System.IO.StreamWriter([Console]::OpenStandardOutput(), $utf8, 1024, $false)
$writer.AutoFlush = $true
if ($Worker) {
    $reader = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), $utf8, $false)
    $writer.WriteLine('@@READY@@')
    while ($true) {
        $line = $reader.ReadLine()
        if ($null -eq $line) { break }
        if ($line.Length -eq 0) { continue }
        $request = $null
        try {
            $request = ConvertFrom-Json -InputObject $line
            Read-Recognition $request { param($page) $writer.WriteLine((ConvertTo-Json -InputObject $page -Compress)) }
            $writer.WriteLine('@@END@@')
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
            $writer.WriteLine((Get-WorkerIssue $_.Exception ($null -ne $request -and $request.Kind -ne 'pdf')))
        }
    }
    exit 0
}

$kind = switch ([System.IO.Path]::GetExtension($Path).ToLowerInvariant()) {
    '.pdf' { 'pdf' }
    { $_ -eq '.tif' -or $_ -eq '.tiff' } { 'tiff' }
    default { 'image' }
}
Read-Recognition @{ Path = $Path; Kind = $kind; Pages = $null } { param($page) $writer.WriteLine($page.Text) }
