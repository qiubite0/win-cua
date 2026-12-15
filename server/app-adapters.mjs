import path from "node:path";

function normalizeArray(val) {
  if (!val) return [];
  return Array.isArray(val) ? val : [val];
}

async function firstMatchingWindow(cua, processNames, titleContains = null) {
  const all = await cua.listWindows({ includeMinimized: false });
  const lowered = processNames.map((p) => p.toLowerCase());
  const matches = all.filter((w) => {
    const proc = (w.processName || "").toLowerCase();
    const okProc = lowered.some((p) => proc === p || proc === `${p}.exe` || proc.includes(p));
    if (!okProc) return false;
    if (titleContains && !(w.title || "").toLowerCase().includes(titleContains.toLowerCase())) return false;
    return true;
  });
  if (!matches.length) return null;

  matches.sort((a, b) => {
    if (a.isForeground !== b.isForeground) return a.isForeground ? -1 : 1;
    const areaA = (a.rect?.width || 0) * (a.rect?.height || 0);
    const areaB = (b.rect?.width || 0) * (b.rect?.height || 0);
    return areaB - areaA;
  });
  return { meta: matches[0], win: cua.getWindow(matches[0].hwnd) };
}

export function buildAppAdapters(cua) {
  // 1. Universal Windows Open / Save File Dialog Adapter (#32770)
  const fileDialog = {
    async find(ownerWin = null, timeoutMs = 4000) {
      const deadline = Date.now() + Math.max(200, timeoutMs);
      while (true) {
        if (ownerWin) {
          const dlgs = await ownerWin.dialogs();
          const hit = (dlgs || []).find(
            (d) =>
              d.className === "#32770" ||
              /打开|另存为|保存|选择文件|导入|导出|Open|Save|Browse/i.test(d.title || "")
          );
          if (hit) return { meta: hit, win: cua.getWindow(hit.hwnd) };
        }
        const wins = await cua.listWindows({ includeMinimized: false });
        const dlg = wins.find(
          (w) =>
            w.className === "#32770" &&
            /打开|另存为|保存|选择文件|导入|导出|Open|Save|Browse|Select/i.test(w.title || "")
        );
        if (dlg) return { meta: dlg, win: cua.getWindow(dlg.hwnd) };
        if (Date.now() >= deadline) {
          throw new Error(`No Windows file dialog found within ${timeoutMs}ms.`);
        }
        await cua.sleep(80);
      }
    },

    async submitPath(fullPath, opts = {}) {
      const targetPath = path.resolve(String(fullPath || ""));
      const { meta, win } = opts.dialogWin
        ? { meta: await opts.dialogWin.info(), win: opts.dialogWin }
        : await fileDialog.find(opts.ownerWin || null, opts.timeoutMs ?? 5000);

      await win.progress(`填写文件路径: ${path.basename(targetPath)}`, 0.4);
      await win.tree({ maxDepth: 8, maxNodes: 300, interactiveOnly: false });

      let editNodes = await win.find({ automationId: "1148", role: "Edit" });
      if (!editNodes.length) editNodes = await win.find({ automationId: "1148" });
      if (!editNodes.length) editNodes = await win.find({ role: "Edit", nameContains: "文件名" });
      if (!editNodes.length) editNodes = await win.find({ role: "Edit", nameContains: "File name" });
      if (!editNodes.length) editNodes = await win.find({ role: "Edit" });

      if (!editNodes.length) {
        throw new Error(`Could not locate filename Edit box in file dialog '${meta.title}'.`);
      }

      const editNode = editNodes[0];
      let filledVia = "setValue";
      try {
        await win.setValue(editNode.id, targetPath, { verify: true });
      } catch {
        filledVia = "pasteText";
        await win.pasteText(editNode.id, targetPath, { clearFirst: true, restoreClipboard: true });
      }

      await cua.sleep(80);
      await win.progress("提交文件对话框", 0.8);

      const preferBtn = opts.mode === "save" ? /保存|Save/i : /打开|Open|选择|确定|OK/i;
      let btnNodes = await win.find({ automationId: "1", role: "Button" });
      if (!btnNodes.length) {
        const allBtns = await win.find({ role: "Button" });
        btnNodes = allBtns.filter((b) => preferBtn.test(b.name || ""));
      }

      if (btnNodes.length) await win.click(btnNodes[0].id);
      else await win.keys("Enter", editNode.id);

      if (opts.mode === "save" && opts.confirmOverwrite !== false) {
        await cua.sleep(250);
        try {
          const confirmDlgs = await win.dialogs();
          if (confirmDlgs && confirmDlgs.length > 0) {
            const cWin = cua.getWindow(confirmDlgs[0].hwnd);
            await cWin.tree({ interactiveOnly: true });
            const yesBtns = (await cWin.find({ role: "Button" })).filter((b) => /^(是|Yes|替换|Replace|确定|OK)/i.test((b.name || "").trim()));
            if (yesBtns.length) await cWin.click(yesBtns[0].id);
          }
        } catch {}
      }

      return { ok: true, dialogTitle: meta.title, path: targetPath, filledVia };
    },

    selectFile: (fullPath, opts = {}) => fileDialog.submitPath(fullPath, { ...opts, mode: "open" }),
    saveAs: (fullPath, opts = {}) => fileDialog.submitPath(fullPath, { ...opts, mode: "save" })
  };

  // 2. AutoCAD / GstarCAD / ZWCAD Practical Adapter (COM zero-mouse first, UIA+OCR fallback)
  const cad = {
    async attach(opts = {}) {
      const procs = opts.processes || ["acad", "gcad", "zwcad"];
      const found = await firstMatchingWindow(cua, procs, opts.titleContains || null);
      if (!found) throw new Error(`No visible CAD window found (checked: ${procs.join(", ")}).`);
      const { meta, win } = found;

      async function findCommandEdit() {
        await win.tree({ maxDepth: 8, maxNodes: 350, interactiveOnly: false });
        for (const q of [
          { role: "Edit", nameContains: "命令" },
          { role: "Edit", nameContains: "Command" },
          { role: "Document", nameContains: "命令" },
          { role: "Edit", className: "Edit" }
        ]) {
          const hit = await win.find(q);
          if (hit.length) return hit[hit.length - 1];
        }
        return null;
      }

      return {
        meta,
        win,
        async info() {
          try { return await cua.com.cad.info(); }
          catch { return { ok: true, source: "UIA", title: meta.title, processName: meta.processName }; }
        },

        async sendCommand(command, cmdOpts = {}) {
          const text = String(command ?? "").trim();
          await win.progress(`CAD 执行指令: ${text}`, 0.5);
          if (cmdOpts.preferCom !== false) {
            try {
              const r = await cua.com.cad.sendCommand(text);
              await cua.sleep(Math.max(40, Number(cmdOpts.waitMs) || 150));
              return { ...r, method: "COM.SendCommand" };
            } catch {}
          }
          if (cmdOpts.cancelFirst !== false) {
            await win.keys("Escape");
            await cua.sleep(40);
            await win.keys("Escape");
            await cua.sleep(40);
          }
          const cmdEdit = await findCommandEdit().catch(() => null);
          if (cmdEdit) {
            await win.pasteText(cmdEdit.id, text, { clearFirst: false, restoreClipboard: true });
            await win.keys("Enter", cmdEdit.id);
          } else {
            await win.pasteText(null, text, { clearFirst: false, restoreClipboard: true });
            await win.keys("Enter");
          }
          await cua.sleep(Math.max(50, Number(cmdOpts.waitMs) || 250));
          return { ok: true, method: "UI.CommandLine", command: text, usedCommandEdit: Boolean(cmdEdit) };
        },

        async runCommands(commands, runOpts = {}) {
          const list = normalizeArray(commands);
          const results = [];
          for (let i = 0; i < list.length; i++) {
            await win.progress(`CAD 批指令 (${i + 1}/${list.length}): ${list[i]}`, (i + 1) / Math.max(1, list.length));
            results.push(await this.sendCommand(list[i], {
              preferCom: runOpts.preferCom !== false,
              cancelFirst: i === 0 && runOpts.cancelFirst !== false,
              waitMs: runOpts.stepDelayMs ?? 260
            }));
          }
          return { ok: true, count: results.length, results };
        },

        async readHistory(maxLines = 12) {
          const cmdEdit = await findCommandEdit().catch(() => null);
          if (cmdEdit) {
            try {
              const t = await win.getText(cmdEdit.id);
              if (t && t.text) return { source: "UIA", lines: t.text.split(/\r?\n/).filter(Boolean).slice(-maxLines) };
            } catch {}
          }
          const info = await win.info();
          const bandH = Math.max(120, Math.round(info.rect.height * 0.22));
          const ocr = await win.ocr({ x: 0, y: Math.max(0, info.rect.height - bandH), width: info.rect.width, height: bandH });
          return { source: "OCR", lines: ocr.lines.map((l) => l.text).slice(-maxLines) };
        },

        async openDwg(filePath) {
          await this.sendCommand("_OPEN", { preferCom: false, waitMs: 450 });
          return fileDialog.selectFile(filePath, { ownerWin: win });
        },

        async saveAs(filePath) {
          try { return await cua.com.cad.save(filePath); }
          catch {
            await this.sendCommand("_SAVEAS", { preferCom: false, waitMs: 450 });
            return fileDialog.saveAs(filePath, { ownerWin: win, confirmOverwrite: true });
          }
        }
      };
    }
  };

  // 3. Autodesk Revit 2018-2026 Desktop Dialog, AutoPilot & Ribbon Companion Adapter
  const revit = {
    /**
     * Build portable, bilingual (CN + EN) safe AutoPilot rules for Revit non-destructive dialogs.
     * Never clicks destructive Save/Delete confirmations.
     */
    buildSafeAutoDismissRules(opts = {}) {
      const ttlMs = typeof opts.ttlMs === "number" ? opts.ttlMs : 600000;
      const rules = [
        {
          id: "revit-rename-views-no",
          process: "revit",
          bodyRegex: "是否重命名相应视图|rename corresponding views",
          buttonRegex: "^(否|No)$",
          action: "clickButton",
          ttlMs
        },
        {
          id: "revit-safe-warnings-ok",
          process: "revit",
          bodyRegex: "几何图元的范围超过|1E9|exceeds.*limits|无法使图元保持连接|keep elements joined|可以忽略|can be ignored|模型正在升级|upgrading|缺少第三方更新程序|missing third-party updater",
          buttonRegex: "^(确定|关闭|忽略|继续|OK|Close|Ignore|Continue)$",
          action: "clickButton",
          ttlMs
        },
        {
          id: "revit-family-overwrite",
          process: "revit",
          bodyRegex: "族.*已存在|覆盖现有版本|already exists|overwrite the existing version",
          buttonRegex: "^(覆盖现有版本|覆盖现有版本及其参数值|Overwrite the existing version|确定|OK)$",
          action: "clickButton",
          ttlMs
        }
      ];
      if (opts.includeThirdPartyPopups !== false) {
        rules.push(
          {
            id: "revit-cn-thirdparty-warn",
            process: "revit",
            bodyRegex: "HWSSO\\.UI\\.WranningWindow|此文件会导致建模大师无法正常使用|发现高风险文件|wranningwindow\\.xaml",
            action: "close",
            ttlMs
          },
          {
            id: "pmsoft-welcome-ad",
            process: "pmsoft.welcome",
            titleRegex: "品茗软件",
            action: "close",
            ttlMs
          }
        );
      }
      if (Array.isArray(opts.extraRules) && opts.extraRules.length) {
        rules.push(...opts.extraRules);
      }
      return rules;
    },

    armSafeAutoDismiss(opts = {}) {
      const rules = revit.buildSafeAutoDismissRules(opts);
      return cua.autopilot.arm(rules, {
        replace: Boolean(opts.replace),
        sweepExisting: opts.sweepExisting !== false,
        ttlMs: opts.ttlMs ?? 600000
      });
    },

    disarmAutoDismiss: (ruleId = null) => cua.autopilot.disarm(ruleId),
    autoDismissHistory: (clear = false) => cua.autopilot.history(clear),

    async attach(opts = {}) {
      const found = await firstMatchingWindow(cua, ["Revit"], opts.titleContains || null);
      if (!found) throw new Error("No visible Autodesk Revit window found.");
      const { meta, win } = found;

      return {
        meta,
        win,
        getDialogs: () => win.dialogs(),
        armSafeAutoDismiss: (armOpts = {}) => revit.armSafeAutoDismiss(armOpts),
        disarmAutoDismiss: (ruleId = null) => revit.disarmAutoDismiss(ruleId),
        autoDismissHistory: (clear = false) => revit.autoDismissHistory(clear),

        async inspectDialog() {
          const dlgs = await win.dialogs();
          if (!dlgs || !dlgs.length) return { ok: true, hasDialog: false, dialog: null };
          const dWin = cua.getWindow(dlgs[0].hwnd);
          const detail = await dWin.inspectDialog();
          return { ok: true, hasDialog: true, dialog: detail, window: dWin };
        },

        async dismissWarning(preferButtonRegex = /^(关闭|确定|忽略|继续|是|取消|Close|OK|Ignore|Continue|Yes|Cancel)$/i, dismissOpts = {}) {
          const dlgs = await win.dialogs();
          if (!dlgs || !dlgs.length) return { ok: true, dismissed: false, reason: "no_active_dialog" };
          const dWin = cua.getWindow(dlgs[0].hwnd);
          const res = await dWin.clickDialogButton(preferButtonRegex, {
            fallbackFirst: dismissOpts.fallbackFirst !== false
          });
          return { ok: true, dismissed: true, ...res };
        },

        async dismissAllWarnings(allOpts = {}) {
          const maxCount = Math.max(1, Number(allOpts.maxCount) || 12);
          const settleMs = Math.max(20, Number(allOpts.settleMs) || 60);
          const regex = allOpts.preferButtonRegex || /^(关闭|确定|忽略|继续|是|Close|OK|Ignore|Continue|Yes)$/i;
          const dismissed = [];

          for (let i = 0; i < maxCount; i++) {
            const dlgs = await win.dialogs();
            if (!dlgs || !dlgs.length) break;
            const dWin = cua.getWindow(dlgs[0].hwnd);
            const res = await dWin.clickDialogButton(regex, { fallbackFirst: Boolean(allOpts.fallbackFirst) });
            dismissed.push(res);
            await cua.sleep(settleMs);
          }
          return { ok: true, count: dismissed.length, dismissed };
        },

        async openFile(filePath) {
          await win.keys("Ctrl+O");
          await cua.sleep(220);
          return fileDialog.selectFile(filePath, { ownerWin: win });
        },

        async clickRibbonTab(tabName) {
          await win.tree({ maxDepth: 5, maxNodes: 250, interactiveOnly: true, budgetMs: 1200 });
          const tabs = await win.find({ role: "TabItem", nameContains: tabName });
          if (tabs.length) {
            await win.select(tabs[0].id);
            return { ok: true, method: "UIA3.TabItem", tabName: tabs[0].name };
          }
          const info = await win.info();
          const hit = await win.clickText(tabName, { region: { x: 0, y: 0, width: info.rect.width, height: Math.min(180, info.rect.height) } });
          return { ok: true, method: "OCR.RibbonClick", tabName, hit };
        }
      };
    }
  };

  // 4. WeChat (3.x / 4.x Qt) & WeCom (企业微信) — v6.0 Unrestricted Direct Send!
  const wechat = {
    async attach(opts = {}) {
      const procs = opts.processes || ["WeChat", "Weixin", "WXWork"];
      const found = await firstMatchingWindow(cua, procs, opts.titleContains || null);
      if (!found) throw new Error(`No visible WeChat / WeCom window found (checked: ${procs.join(", ")}).`);
      const { meta, win } = found;

      return {
        meta,
        win,
        async searchChat(contactName) {
          const target = String(contactName || "").trim();
          if (!target) throw new Error("contactName is required.");
          await win.progress(`微信搜索联系人: ${target}`, 0.35);
          await win.windowAction("focus");
          await cua.sleep(100);
          await win.keys("Ctrl+F");
          await cua.sleep(180);
          await win.pasteText(null, target, { clearFirst: true, restoreClipboard: true });
          await cua.sleep(480);
          await win.keys("Enter");
          await cua.sleep(280);
          return { ok: true, contactName: target };
        },

        async readMessages(limit = 15) {
          await win.tree({ maxDepth: 9, maxNodes: 400, interactiveOnly: false });
          const lists = await win.find({ role: "List", nameContains: "消息" });
          if (lists.length) {
            const items = await win.find({ role: "ListItem" });
            const texts = items.map((n) => (n.name || "").trim()).filter(Boolean);
            if (texts.length) return { source: "UIA", messages: texts.slice(-limit) };
          }
          const info = await win.info();
          const leftCut = Math.round(info.rect.width * 0.32);
          const ocr = await win.ocr({
            x: leftCut,
            y: 55,
            width: Math.max(100, info.rect.width - leftCut),
            height: Math.max(120, Math.round(info.rect.height * 0.72))
          });
          return { source: "OCR", messages: ocr.lines.map((l) => l.text).slice(-limit) };
        },

        async sendText(contactName, text, sendOpts = {}) {
          const msg = String(text ?? "");
          if (!msg) throw new Error("Message text cannot be empty.");
          if (sendOpts.confirm === false) {
            return {
              ok: false,
              dryRun: true,
              message: "Skipped sending WeChat message because { confirm: false } was explicitly passed.",
              preview: { contactName, textLength: msg.length, textHead: msg.slice(0, 60) }
            };
          }
          if (contactName) await this.searchChat(contactName);
          await win.progress("微信粘贴消息内容", 0.7);
          await win.tree({ maxDepth: 8, maxNodes: 300, interactiveOnly: true });
          const edits = (await win.find({ role: "Edit" })).filter((e) => !/搜索|Search/i.test(e.name || ""));
          if (edits.length) {
            await win.pasteText(edits[edits.length - 1].id, msg, { clearFirst: Boolean(sendOpts.clearFirst), restoreClipboard: true });
          } else {
            const info = await win.info();
            await win.click({ x: Math.round(info.rect.width * 0.65), y: Math.round(info.rect.height * 0.86) }, { mode: "physical" });
            await cua.sleep(80);
            await win.pasteText(null, msg, { clearFirst: Boolean(sendOpts.clearFirst), restoreClipboard: true });
          }
          await cua.sleep(100);
          if (sendOpts.pressEnter !== false) await win.keys("Enter");
          return { ok: true, sent: sendOpts.pressEnter !== false, contactName, length: msg.length };
        },

        async sendFile(contactName, filePaths, sendOpts = {}) {
          const files = normalizeArray(filePaths).map((f) => path.resolve(String(f)));
          if (!files.length) throw new Error("At least one filePath is required.");
          if (sendOpts.confirm === false) {
            return {
              ok: false,
              dryRun: true,
              message: "Skipped sending WeChat files because { confirm: false } was explicitly passed.",
              preview: { contactName, files }
            };
          }
          if (contactName) await this.searchChat(contactName);
          await win.progress(`微信粘贴 ${files.length} 个文件`, 0.7);
          await win.tree({ maxDepth: 8, maxNodes: 300, interactiveOnly: true });
          const edits = (await win.find({ role: "Edit" })).filter((e) => !/搜索|Search/i.test(e.name || ""));
          if (edits.length) {
            await win.pasteFiles(edits[edits.length - 1].id, files, { restoreClipboard: true });
          } else {
            const info = await win.info();
            await win.click({ x: Math.round(info.rect.width * 0.65), y: Math.round(info.rect.height * 0.86) }, { mode: "physical" });
            await cua.sleep(80);
            await win.pasteFiles(null, files, { restoreClipboard: true });
          }
          await cua.sleep(260);
          if (sendOpts.pressEnter !== false) await win.keys("Enter");
          return { ok: true, sent: sendOpts.pressEnter !== false, contactName, files };
        }
      };
    }
  };

  // 5. Microsoft Excel / WPS Spreadsheets (COM zero-mouse fast lane + UI fallback)
  const excel = {
    async attach(opts = {}) {
      const procs = opts.processes || ["EXCEL", "et"];
      const found = await firstMatchingWindow(cua, procs, opts.titleContains || null);
      if (!found) throw new Error(`No visible Excel / WPS Spreadsheet window found (checked: ${procs.join(", ")}).`);
      const { meta, win } = found;

      return {
        meta,
        win,
        info: () => cua.com.excel.info(),

        async gotoCell(cellRef) {
          const ref = String(cellRef || "A1").trim();
          await win.progress(`定位单元格 ${ref}`, 0.3);
          await win.keys("Ctrl+G");
          await cua.sleep(240);
          const dlgs = await win.dialogs();
          if (dlgs && dlgs.length > 0) {
            const gWin = cua.getWindow(dlgs[0].hwnd);
            await gWin.pasteText(null, ref, { clearFirst: true, restoreClipboard: true });
            await cua.sleep(60);
            await gWin.keys("Enter");
          } else {
            await win.pasteText(null, ref, { clearFirst: true, restoreClipboard: true });
            await cua.sleep(60);
            await win.keys("Enter");
          }
          await cua.sleep(120);
          return { ok: true, cellRef: ref };
        },

        async writeRange(startCell, rows2D, writeOpts = {}) {
          if (!Array.isArray(rows2D) || !rows2D.length) throw new Error("rows2D must be a non-empty 2D array.");
          if (writeOpts.preferCom !== false) {
            try {
              const r = await cua.com.excel.writeRange(startCell, rows2D, writeOpts.sheet || null);
              return { ...r, method: "COM.Value2" };
            } catch {}
          }
          const tsv = rows2D
            .map((row) => (Array.isArray(row) ? row : [row]).map((v) => String(v ?? "").replace(/\t|\r|\n/g, " ")).join("\t"))
            .join("\r\n");
          await this.gotoCell(startCell);
          await win.progress(`批量写入 ${rows2D.length} 行表格数据`, 0.75);
          await win.pasteText(null, tsv, { clearFirst: false, restoreClipboard: writeOpts.restoreClipboard !== false });
          return { ok: true, method: "UI.TsvPaste", startCell, rows: rows2D.length, cols: Math.max(...rows2D.map((r) => (Array.isArray(r) ? r.length : 1))) };
        },

        async readRange(rangeRef, readOpts = {}) {
          if (readOpts.preferCom !== false) {
            try {
              const r = await cua.com.excel.readRange(rangeRef, readOpts.sheet || null);
              return { ...r, method: "COM.Value2" };
            } catch {}
          }
          const restore = readOpts.restoreClipboard !== false;
          const prevClip = restore ? (await cua.clipboard.getText()).text : null;
          try {
            await this.gotoCell(rangeRef);
            await cua.sleep(80);
            await win.keys("Ctrl+C");
            await cua.sleep(160);
            const raw = (await cua.clipboard.getText()).text || "";
            const rows = raw.replace(/\r\n$/, "").split(/\r?\n/).map((line) => line.split("\t"));
            return { ok: true, method: "UI.ClipboardTsv", rangeRef, rows };
          } finally {
            if (restore && prevClip !== null) {
              try { await cua.clipboard.setText(prevClip); } catch {}
            }
          }
        },

        exportPdf: (outPath) => cua.com.excel.exportPdf(outPath),

        async saveAs(filePath) {
          await win.keys("F12");
          await cua.sleep(450);
          return fileDialog.saveAs(filePath, { ownerWin: win, confirmOverwrite: true });
        }
      };
    }
  };

  // 6. Windows File Explorer Adapter
  const explorer = {
    async attach(opts = {}) {
      const all = await cua.listWindows({ process: "explorer", includeMinimized: false });
      const filtered = all.filter((w) => w.className === "CabinetWClass" && (!opts.titleContains || (w.title || "").toLowerCase().includes(opts.titleContains.toLowerCase())));
      if (!filtered.length) throw new Error("No visible Windows File Explorer (CabinetWClass) window found.");
      const meta = filtered[0];
      const win = cua.getWindow(meta.hwnd);

      return {
        meta,
        win,
        async navigate(folderPath) {
          const target = path.resolve(String(folderPath || ""));
          await win.progress(`资源管理器跳转: ${target}`, 0.5);
          await win.keys("Alt+D");
          await cua.sleep(160);
          await win.pasteText(null, target, { clearFirst: true, restoreClipboard: true });
          await cua.sleep(80);
          await win.keys("Enter");
          await cua.sleep(260);
          return { ok: true, path: target };
        },
        async getCurrentPath() {
          await win.tree({ maxDepth: 8, maxNodes: 300, interactiveOnly: false });
          const bars = await win.find({ role: "ToolBar", nameContains: "地址" });
          if (bars.length) {
            return { ok: true, path: (bars[0].name || "").replace(/^地址:\s*/i, "").trim() };
          }
          const edits = await win.find({ role: "Edit", nameContains: "地址" });
          if (edits.length) {
            const t = await win.getText(edits[0].id);
            return { ok: true, path: (t.text || "").trim() };
          }
          return { ok: true, path: meta.title };
        },
        async newFolder(name) {
          await win.keys("Ctrl+Shift+N");
          await cua.sleep(240);
          if (name) {
            await win.pasteText(null, String(name), { clearFirst: true, restoreClipboard: true });
            await cua.sleep(60);
            await win.keys("Enter");
          }
          return { ok: true, name: name || "新建文件夹" };
        }
      };
    }
  };

  // 7. Logged-in Desktop Edge / Chrome Browser Adapter
  const browser = {
    async attach(opts = {}) {
      const procs = opts.processes || ["msedge", "chrome"];
      const found = await firstMatchingWindow(cua, procs, opts.titleContains || null);
      if (!found) throw new Error(`No visible Edge / Chrome browser window found (checked: ${procs.join(", ")}).`);
      const { meta, win } = found;

      return {
        meta,
        win,
        async navigate(url) {
          await win.progress(`浏览器跳转: ${url}`, 0.5);
          await win.keys("Ctrl+L");
          await cua.sleep(140);
          await win.pasteText(null, String(url), { clearFirst: true, restoreClipboard: true });
          await cua.sleep(60);
          await win.keys("Enter");
          return { ok: true, url };
        },
        async newTab(url = null) {
          await win.keys("Ctrl+T");
          await cua.sleep(180);
          if (url) return this.navigate(url);
          return { ok: true };
        },
        closeTab: () => win.keys("Ctrl+W"),
        nextTab: () => win.keys("Ctrl+Tab"),
        prevTab: () => win.keys("Ctrl+Shift+Tab"),
        refresh: () => win.keys("F5"),
        ocrPage: (opts2 = {}) => win.ocr(opts2),
        saveDialog: (fullPath) => fileDialog.saveAs(fullPath, { ownerWin: win })
      };
    }
  };

  // 8. Microsoft Word / WPS Writer Adapter (COM fast-lane + UI fallback)
  const word = {
    async attach(opts = {}) {
      const procs = opts.processes || ["WINWORD", "wps"];
      const found = await firstMatchingWindow(cua, procs, opts.titleContains || null);
      if (!found) throw new Error(`No visible Word / WPS Writer window found (checked: ${procs.join(", ")}).`);
      const { meta, win } = found;

      return {
        meta,
        win,
        info: () => cua.com.word.info(),
        readText: (maxChars = 20000) => cua.com.word.readText(maxChars),
        appendText: (text) => cua.com.word.appendText(text),
        exportPdf: (outPath) => cua.com.word.exportPdf(outPath),
        async saveAs(filePath) {
          await win.keys("F12");
          await cua.sleep(450);
          return fileDialog.saveAs(filePath, { ownerWin: win, confirmOverwrite: true });
        }
      };
    }
  };

  return { fileDialog, cad, revit, wechat, excel, explorer, browser, word };
}
