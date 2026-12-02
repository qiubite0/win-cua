import { spawn } from "node:child_process";

const PS_COM_WORKER = String.raw`
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

function Get-RunningCom([string[]]$progIds) {
    foreach ($id in $progIds) {
        try {
            $obj = [System.Runtime.InteropServices.Marshal]::GetActiveObject($id)
            if ($null -ne $obj) { return @{ progId = $id; app = $obj } }
        } catch {}
    }
    return $null
}

while ($true) {
    $line = [Console]::In.ReadLine()
    if ($null -eq $line) { break }
    if ([string]::IsNullOrWhiteSpace($line)) { continue }
    $reqId = ''
    try {
        $req = $line | ConvertFrom-Json
        $reqId = [string]$req.id
        $action = [string]$req.action
        $p = $req.params
        $res = $null

        switch ($action) {
            'excel.info' {
                $hit = Get-RunningCom @('Excel.Application', 'Ket.Application')
                if (-not $hit) { throw 'No running Excel or WPS Spreadsheet COM instance found.' }
                $app = $hit.app
                $wb = $app.ActiveWorkbook
                $sheets = @()
                if ($wb) {
                    foreach ($s in $wb.Worksheets) { $sheets += [string]$s.Name }
                }
                $res = @{
                    progId = $hit.progId
                    workbook = if ($wb) { [string]$wb.Name } else { '' }
                    fullName = if ($wb) { [string]$wb.FullName } else { '' }
                    activeSheet = if ($app.ActiveSheet) { [string]$app.ActiveSheet.Name } else { '' }
                    sheets = $sheets
                }
            }
            'excel.readRange' {
                $hit = Get-RunningCom @('Excel.Application', 'Ket.Application')
                if (-not $hit) { throw 'No running Excel or WPS Spreadsheet COM instance found.' }
                $app = $hit.app
                $ws = if ($p.sheet) { $app.ActiveWorkbook.Worksheets.Item([string]$p.sheet) } else { $app.ActiveSheet }
                $rng = $ws.Range([string]$p.range)
                $val = $rng.Value2
                $rows = New-Object System.Collections.ArrayList
                if ($val -is [System.Array] -and $val.Rank -eq 2) {
                    $r0 = $val.GetLowerBound(0); $r1 = $val.GetUpperBound(0)
                    $c0 = $val.GetLowerBound(1); $c1 = $val.GetUpperBound(1)
                    for ($r = $r0; $r -le $r1; $r++) {
                        $row = New-Object System.Collections.ArrayList
                        for ($c = $c0; $c -le $c1; $c++) {
                            $v = $val.GetValue($r, $c)
                            [void]$row.Add($(if ($null -eq $v) { '' } else { [string]$v }))
                        }
                        [void]$rows.Add($row)
                    }
                } else {
                    [void]$rows.Add(@($(if ($null -eq $val) { '' } else { [string]$val })))
                }
                $res = @{ ok = $true; progId = $hit.progId; sheet = [string]$ws.Name; range = [string]$p.range; rows = $rows }
            }
            'excel.writeRange' {
                $hit = Get-RunningCom @('Excel.Application', 'Ket.Application')
                if (-not $hit) { throw 'No running Excel or WPS Spreadsheet COM instance found.' }
                $app = $hit.app
                $ws = if ($p.sheet) { $app.ActiveWorkbook.Worksheets.Item([string]$p.sheet) } else { $app.ActiveSheet }
                $start = $ws.Range([string]$p.startCell)
                $rCount = $p.rows.Count
                $cCount = 1
                foreach ($row in $p.rows) { if ($row.Count -gt $cCount) { $cCount = $row.Count } }
                $arr = New-Object 'object[,]' $rCount, $cCount
                for ($r = 0; $r -lt $rCount; $r++) {
                    $row = $p.rows[$r]
                    for ($c = 0; $c -lt $cCount; $c++) {
                        $arr[$r, $c] = if ($c -lt $row.Count) { $row[$c] } else { '' }
                    }
                }
                $endCell = $ws.Cells.Item($start.Row + $rCount - 1, $start.Column + $cCount - 1)
                $target = $ws.Range($start, $endCell)
                $target.Value2 = $arr
                $res = @{ ok = $true; progId = $hit.progId; sheet = [string]$ws.Name; startCell = [string]$p.startCell; rows = $rCount; cols = $cCount }
            }
            'excel.exportPdf' {
                $hit = Get-RunningCom @('Excel.Application', 'Ket.Application')
                if (-not $hit) { throw 'No running Excel or WPS Spreadsheet COM instance found.' }
                $outPath = [System.IO.Path]::GetFullPath([string]$p.outPath)
                $hit.app.ActiveWorkbook.ExportAsFixedFormat(0, $outPath)
                $res = @{ ok = $true; progId = $hit.progId; outPath = $outPath }
            }
            'cad.info' {
                $hit = Get-RunningCom @('AutoCAD.Application', 'Gcad.Application', 'ZWCAD.Application')
                if (-not $hit) { throw 'No running AutoCAD / GstarCAD / ZWCAD COM instance found.' }
                $doc = $hit.app.ActiveDocument
                $layers = @()
                $i = 0
                foreach ($lay in $doc.Layers) {
                    $layers += [string]$lay.Name
                    $i++
                    if ($i -ge 50) { break }
                }
                $res = @{
                    ok = $true
                    progId = $hit.progId
                    docName = [string]$doc.Name
                    fullName = [string]$doc.FullName
                    layerCount = [int]$doc.Layers.Count
                    sampleLayers = $layers
                }
            }
            'cad.sendCommand' {
                $hit = Get-RunningCom @('AutoCAD.Application', 'Gcad.Application', 'ZWCAD.Application')
                if (-not $hit) { throw 'No running AutoCAD / GstarCAD / ZWCAD COM instance found.' }
                $doc = $hit.app.ActiveDocument
                $cmd = [string]$p.command
                $lf = [string][char]10
                if (-not $cmd.EndsWith($lf)) { $cmd = $cmd + $lf }
                $doc.SendCommand($cmd)
                $res = @{ ok = $true; progId = $hit.progId; docName = [string]$doc.Name; command = [string]$p.command }
            }
            'cad.save' {
                $hit = Get-RunningCom @('AutoCAD.Application', 'Gcad.Application', 'ZWCAD.Application')
                if (-not $hit) { throw 'No running AutoCAD / GstarCAD / ZWCAD COM instance found.' }
                $doc = $hit.app.ActiveDocument
                if ($p.outPath) {
                    $outPath = [System.IO.Path]::GetFullPath([string]$p.outPath)
                    $doc.SaveAs($outPath)
                    $res = @{ ok = $true; progId = $hit.progId; savedTo = $outPath }
                } else {
                    $doc.Save()
                    $res = @{ ok = $true; progId = $hit.progId; savedTo = [string]$doc.FullName }
                }
            }
            'word.info' {
                $hit = Get-RunningCom @('Word.Application', 'Kwps.Application')
                if (-not $hit) { throw 'No running Word or WPS Writer COM instance found.' }
                $doc = $hit.app.ActiveDocument
                $res = @{
                    ok = $true
                    progId = $hit.progId
                    docName = [string]$doc.Name
                    fullName = [string]$doc.FullName
                    paragraphs = [int]$doc.Paragraphs.Count
                }
            }
            'word.readText' {
                $hit = Get-RunningCom @('Word.Application', 'Kwps.Application')
                if (-not $hit) { throw 'No running Word or WPS Writer COM instance found.' }
                $doc = $hit.app.ActiveDocument
                $txt = [string]$doc.Content.Text
                $maxLen = if ($p.maxChars) { [int]$p.maxChars } else { 20000 }
                if ($txt.Length -gt $maxLen) { $txt = $txt.Substring(0, $maxLen) }
                $res = @{ ok = $true; progId = $hit.progId; docName = [string]$doc.Name; text = $txt }
            }
            'word.appendText' {
                $hit = Get-RunningCom @('Word.Application', 'Kwps.Application')
                if (-not $hit) { throw 'No running Word or WPS Writer COM instance found.' }
                $doc = $hit.app.ActiveDocument
                $doc.Content.InsertAfter([string]$p.text)
                $res = @{ ok = $true; progId = $hit.progId; docName = [string]$doc.Name; appended = ([string]$p.text).Length }
            }
            'word.exportPdf' {
                $hit = Get-RunningCom @('Word.Application', 'Kwps.Application')
                if (-not $hit) { throw 'No running Word or WPS Writer COM instance found.' }
                $outPath = [System.IO.Path]::GetFullPath([string]$p.outPath)
                $hit.app.ActiveDocument.ExportAsFixedFormat($outPath, 17)
                $res = @{ ok = $true; progId = $hit.progId; outPath = $outPath }
            }
            default {
                throw "Unknown COM action: $action"
            }
        }

        $resp = @{ id = $reqId; ok = $true; result = $res }
        [Console]::Out.WriteLine(($resp | ConvertTo-Json -Depth 6 -Compress))
        [Console]::Out.Flush()
    } catch {
        $msg = $_.Exception.Message
        if ($_.Exception.InnerException) { $msg += ' -> ' + $_.Exception.InnerException.Message }
        $errResp = @{ id = $reqId; ok = $false; error = $msg }
        [Console]::Out.WriteLine(($errResp | ConvertTo-Json -Depth 4 -Compress))
        [Console]::Out.Flush()
    }
}
`;

export class ComBridge {
  constructor() {
    this.proc = null;
    this.nextId = 1;
    this.pending = new Map();
    this.stdoutBuf = "";
    this.stderrTail = [];
  }

  ensureStarted() {
    if (this.proc && !this.proc.killed && this.proc.exitCode === null) return;

    const encoded = Buffer.from(PS_COM_WORKER, "utf16le").toString("base64");
    const child = spawn("powershell.exe", ["-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-EncodedCommand", encoded], {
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
      const err = new Error(`COM worker exited (code=${code}): ${this.stderrTail.join("").slice(-240)}`);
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
    try { msg = JSON.parse(line); } catch { return; }
    const entry = this.pending.get(String(msg.id));
    if (!entry) return;
    this.pending.delete(String(msg.id));
    clearTimeout(entry.timer);
    if (msg.ok) entry.resolve(msg.result);
    else entry.reject(new Error(msg.error || "COM error"));
  }

  call(action, params = {}, timeoutMs = 15000) {
    this.ensureStarted();
    const id = String(this.nextId++);
    const payload = JSON.stringify({ id, action, params }) + "\n";

    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(new Error(`COM action '${action}' timed out after ${timeoutMs}ms.`));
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

  shutdown() {
    if (this.proc && !this.proc.killed) {
      try { this.proc.stdin.end(); } catch {}
      try { this.proc.kill(); } catch {}
    }
    this.proc = null;
  }
}

export function buildComApi(comBridge) {
  return {
    excel: {
      info: () => comBridge.call("excel.info"),
      readRange: (range, sheet = null) => comBridge.call("excel.readRange", { range, sheet }),
      writeRange: (startCell, rows, sheet = null) => comBridge.call("excel.writeRange", { startCell, rows, sheet }),
      exportPdf: (outPath) => comBridge.call("excel.exportPdf", { outPath })
    },
    cad: {
      info: () => comBridge.call("cad.info"),
      sendCommand: (command) => comBridge.call("cad.sendCommand", { command }),
      save: (outPath = null) => comBridge.call("cad.save", { outPath })
    },
    word: {
      info: () => comBridge.call("word.info"),
      readText: (maxChars = 20000) => comBridge.call("word.readText", { maxChars }),
      appendText: (text) => comBridge.call("word.appendText", { text }),
      exportPdf: (outPath) => comBridge.call("word.exportPdf", { outPath })
    }
  };
}
