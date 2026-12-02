import { spawn } from "node:child_process";
import path from "node:path";

const PS_OCR_WORKER = String.raw`
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Runtime.WindowsRuntime
[void][Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.BitmapPixelFormat, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.BitmapAlphaMode, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.BitmapTransform, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.BitmapInterpolationMode, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.ExifOrientationMode, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Graphics.Imaging.ColorManagementMode, Windows.Graphics, ContentType=WindowsRuntime]
[void][Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
[void][Windows.Globalization.Language, Windows.Globalization, ContentType=WindowsRuntime]

$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq ('IAsyncOperation' + [char]96 + '1')
})[0]

function Await-WinRt($op, $resultType) {
    $m = $asTaskGeneric.MakeGenericMethod($resultType)
    $t = $m.Invoke($null, @($op))
    return $t.GetAwaiter().GetResult()
}

$engineCache = @{}
function Get-OcrEngine([string]$langTag) {
    $key = if ([string]::IsNullOrWhiteSpace($langTag)) { 'auto' } else { $langTag }
    if ($engineCache.ContainsKey($key)) { return $engineCache[$key] }
    $eng = $null
    if ($key -ne 'auto') {
        try {
            $lang = [Windows.Globalization.Language]::new($key)
            if ([Windows.Media.Ocr.OcrEngine]::IsLanguageSupported($lang)) {
                $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
            }
        } catch {}
    }
    if (-not $eng) {
        foreach ($cand in @('zh-Hans-CN', 'zh-CN', 'en-US')) {
            try {
                $l = [Windows.Globalization.Language]::new($cand)
                if ([Windows.Media.Ocr.OcrEngine]::IsLanguageSupported($l)) {
                    $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($l)
                    if ($eng) { break }
                }
            } catch {}
        }
    }
    if (-not $eng) {
        $eng = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    }
    $engineCache[$key] = $eng
    return $eng
}

$maxDim = [int][Windows.Media.Ocr.OcrEngine]::MaxImageDimension

while ($true) {
    $line = [Console]::In.ReadLine()
    if ($null -eq $line) { break }
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $reqId = ''
    try {
        $req = $line | ConvertFrom-Json
        $reqId = [string]$req.id
        $rawPath = [string]$req.path
        $langTag = if ($req.lang) { [string]$req.lang } else { 'auto' }

        $fullPath = [System.IO.Path]::GetFullPath($rawPath)
        if (-not [System.IO.File]::Exists($fullPath)) {
            throw "Image not found: $fullPath"
        }

        $engine = Get-OcrEngine $langTag
        if (-not $engine) {
            throw "No Windows.Media.Ocr language pack available."
        }

        $fs = [System.IO.File]::Open($fullPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $stream = [System.IO.WindowsRuntimeStreamExtensions]::AsRandomAccessStream($fs)
        try {
            $decoder = Await-WinRt ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $srcW = [int]$decoder.PixelWidth
            $srcH = [int]$decoder.PixelHeight

            # Auto-upscale 96-DPI screenshots 2x via Fant resampling for crisp small CJK glyph recognition
            $scale = 1.0
            $maxSide = [Math]::Max($srcW, $srcH)
            if ($maxSide -gt 0 -and $maxSide -lt 2000) {
                $scale = [Math]::Min(2.0, ($maxDim - 32) / [double]$maxSide)
                if ($scale -lt 1.05) { $scale = 1.0 }
            }
            $dstW = [uint32][Math]::Max(1, [Math]::Round($srcW * $scale))
            $dstH = [uint32][Math]::Max(1, [Math]::Round($srcH * $scale))

            $transform = [Windows.Graphics.Imaging.BitmapTransform]::new()
            $transform.ScaledWidth = $dstW
            $transform.ScaledHeight = $dstH
            $transform.InterpolationMode = [Windows.Graphics.Imaging.BitmapInterpolationMode]::Fant

            $bitmap = Await-WinRt ($decoder.GetSoftwareBitmapAsync(
                [Windows.Graphics.Imaging.BitmapPixelFormat]::Bgra8,
                [Windows.Graphics.Imaging.BitmapAlphaMode]::Premultiplied,
                $transform,
                [Windows.Graphics.Imaging.ExifOrientationMode]::RespectExifOrientation,
                [Windows.Graphics.Imaging.ColorManagementMode]::ColorManageToSRgb
            )) ([Windows.Graphics.Imaging.SoftwareBitmap])
            try {
                $ocrRes = Await-WinRt ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
                $linesOut = New-Object System.Collections.ArrayList
                foreach ($ln in $ocrRes.Lines) {
                    $wordsOut = New-Object System.Collections.ArrayList
                    $minX = [double]::PositiveInfinity
                    $minY = [double]::PositiveInfinity
                    $maxX = 0.0
                    $maxY = 0.0
                    foreach ($w in $ln.Words) {
                        $r = $w.BoundingRect
                        if ($r.X -lt $minX) { $minX = $r.X }
                        if ($r.Y -lt $minY) { $minY = $r.Y }
                        if (($r.X + $r.Width) -gt $maxX) { $maxX = $r.X + $r.Width }
                        if (($r.Y + $r.Height) -gt $maxY) { $maxY = $r.Y + $r.Height }
                        [void]$wordsOut.Add(@{
                            text = $w.Text
                            x = [int][Math]::Round($r.X)
                            y = [int][Math]::Round($r.Y)
                            width = [int][Math]::Round($r.Width)
                            height = [int][Math]::Round($r.Height)
                        })
                    }
                    $lx = if ([double]::IsInfinity($minX)) { 0 } else { [int][Math]::Round($minX) }
                    $ly = if ([double]::IsInfinity($minY)) { 0 } else { [int][Math]::Round($minY) }
                    $lw = [Math]::Max(1, [int][Math]::Round($maxX - $lx))
                    $lh = [Math]::Max(1, [int][Math]::Round($maxY - $ly))
                    [void]$linesOut.Add(@{
                        rawText = $ln.Text
                        x = $lx
                        y = $ly
                        width = $lw
                        height = $lh
                        words = $wordsOut
                    })
                }
                $resp = @{
                    id = $reqId
                    ok = $true
                    result = @{
                        language = $engine.RecognizerLanguage.LanguageTag
                        imageWidth = [int]$bitmap.PixelWidth
                        imageHeight = [int]$bitmap.PixelHeight
                        sourceWidth = $srcW
                        sourceHeight = $srcH
                        lines = $linesOut
                    }
                }
                [Console]::Out.WriteLine(($resp | ConvertTo-Json -Depth 6 -Compress))
                [Console]::Out.Flush()
            } finally {
                $bitmap.Dispose()
            }
        } finally {
            $stream.Dispose()
            $fs.Dispose()
        }
    } catch {
        $errMsg = $_.Exception.Message
        if ($_.Exception.InnerException) { $errMsg += ' -> ' + $_.Exception.InnerException.Message }
        $errResp = @{
            id = $reqId
            ok = $false
            error = $errMsg
        }
        [Console]::Out.WriteLine(($errResp | ConvertTo-Json -Depth 4 -Compress))
        [Console]::Out.Flush()
    }
}
`;

function collapseCjkSpaces(text) {
  if (!text) return "";
  // Windows.Media.Ocr inserts spaces between CJK glyphs ("卡 密 总 览" -> "卡密总览")
  return String(text)
    .replace(/([\u3400-\u9FFF\uF900-\uFAFF\u3000-\u303F\uFF00-\uFFEF])\s+(?=[\u3400-\u9FFF\uF900-\uFAFF\u3000-\u303F\uFF00-\uFFEF])/g, "$1")
    .replace(/\s+/g, " ")
    .trim();
}

export class OcrBridge {
  constructor() {
    this.proc = null;
    this.nextId = 1;
    this.pending = new Map();
    this.stdoutBuf = "";
    this.stderrTail = [];
  }

  ensureStarted() {
    if (this.proc && !this.proc.killed && this.proc.exitCode === null) return;

    const encoded = Buffer.from(PS_OCR_WORKER, "utf16le").toString("base64");
    const child = spawn("powershell.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded], {
      stdio: ["pipe", "pipe", "pipe"],
      windowsHide: true
    });

    this.proc = child;
    this.stdoutBuf = "";

    child.stdout.setEncoding("utf8");
    child.stdout.on("data", (chunk) => {
      this.stdoutBuf += chunk;
      let nl;
      while ((nl = this.stdoutBuf.indexOf("\n")) !== -1) {
        const line = this.stdoutBuf.slice(0, nl).trim();
        this.stdoutBuf = this.stdoutBuf.slice(nl + 1);
        if (!line) continue;
        this._handleLine(line);
      }
    });

    child.stderr.setEncoding("utf8");
    child.stderr.on("data", (chunk) => {
      this.stderrTail.push(chunk);
      if (this.stderrTail.length > 20) this.stderrTail.shift();
    });

    child.on("exit", (code) => {
      const err = new Error(`OCR worker exited (code=${code}): ${this.stderrTail.join("").slice(-240)}`);
      for (const [, p] of this.pending) {
        clearTimeout(p.timer);
        p.reject(err);
      }
      this.pending.clear();
      if (this.proc === child) this.proc = null;
    });
  }

  _handleLine(line) {
    let msg;
    try {
      msg = JSON.parse(line);
    } catch {
      return;
    }
    const entry = this.pending.get(String(msg.id));
    if (!entry) return;
    this.pending.delete(String(msg.id));
    clearTimeout(entry.timer);
    if (msg.ok) entry.resolve(msg.result);
    else entry.reject(new Error(msg.error || "OCR error"));
  }

  recognizeFile(imagePath, opts = {}) {
    this.ensureStarted();
    const resolved = path.resolve(String(imagePath || ""));
    const id = String(this.nextId++);
    const timeoutMs = Math.max(2000, Number(opts.timeoutMs) || 15000);
    const payload = JSON.stringify({ id, path: resolved, lang: opts.lang || "auto" }) + "\n";

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`OCR recognition timed out after ${timeoutMs}ms.`));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
      try {
        this.proc.stdin.write(payload, "utf8");
      } catch (err) {
        clearTimeout(timer);
        this.pending.delete(id);
        reject(err);
      }
    });
  }

  async recognizeShot(shot, opts = {}) {
    const raw = await this.recognizeFile(shot.path, opts);
    const crop = shot.crop || { x: 0, y: 0, width: shot.width, height: shot.height };
    const sx = raw.imageWidth > 0 ? crop.width / raw.imageWidth : 1;
    const sy = raw.imageHeight > 0 ? crop.height / raw.imageHeight : 1;

    const lines = (raw.lines || []).map((ln) => {
      const x = Math.round(crop.x + ln.x * sx);
      const y = Math.round(crop.y + ln.y * sy);
      const width = Math.max(1, Math.round(ln.width * sx));
      const height = Math.max(1, Math.round(ln.height * sy));
      const words = (ln.words || []).map((w) => {
        const wx = Math.round(crop.x + w.x * sx);
        const wy = Math.round(crop.y + w.y * sy);
        const ww = Math.max(1, Math.round(w.width * sx));
        const wh = Math.max(1, Math.round(w.height * sy));
        return {
          text: w.text,
          x: wx,
          y: wy,
          width: ww,
          height: wh,
          cx: Math.round(wx + ww / 2),
          cy: Math.round(wy + wh / 2)
        };
      });
      return {
        text: collapseCjkSpaces(ln.rawText),
        rawText: ln.rawText,
        x,
        y,
        width,
        height,
        cx: Math.round(x + width / 2),
        cy: Math.round(y + height / 2),
        words
      };
    });

    return {
      language: raw.language,
      lineCount: lines.length,
      text: lines.map((l) => l.text).join("\n"),
      lines
    };
  }

  shutdown() {
    if (this.proc && !this.proc.killed) {
      try { this.proc.stdin.end(); } catch {}
      try { this.proc.kill(); } catch {}
    }
    this.proc = null;
  }
}
