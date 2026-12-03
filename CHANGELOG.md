# Changelog

## 1.0.4 (2026-12-03)

### 中文

- 改善 Chromium 窗口第一次双击取不到词的问题。第一次按下鼠标时开始准备选区读取，文本尚未就绪时，在同一次查词内等待并重试。普通应用沿用 UI Automation 取词路径。
- 在需要模拟复制的 PDF 查词路径中，可以按原样保存和还原常见的纯文本、HTML 和 RTF 剪贴板格式。遇到无法安全恢复的格式时跳过模拟复制，并在还原前核对剪贴板序列。
- 双击释义卡中的英文词，可以在同一张卡片继续查词。返回箭头恢复上一词条及其滚动位置。
- 输入查词窗口可按住标题栏或卡片边缘拖动。
- 可以直接覆盖升级，开机自启设置和用户数据保留。安装器关闭运行中的旧版，默认安静地启动新版到托盘。

### English

- Improve first-click selection in Chromium windows. Start preparing the accessibility tree on the first mouse press and retry within the same lookup if the selected text is still unavailable. Ordinary applications keep the existing UI Automation path.
- Preserve common plain-text, HTML, and RTF clipboard formats when PDF lookup needs simulated copying. Skip simulated copying for formats that cannot be restored safely and check the clipboard sequence before restoration.
- Double-click an English word in a definition to look it up in the same card. The back arrow restores the previous entry and its scroll position.
- Move the typed lookup window by dragging the header or the border around its content.
- Upgrade in place and retain the login startup preference and user data. Setup closes a running old version and starts the new version quietly in the tray by default.

## 1.0.1 (2026-11-24)

- PDF 浏览器选区与阅读器复制结果核对，改善旧选区和残缺文字造成的漏弹、错词。
- 默认随 Windows 登录安静启动到托盘。移除定时工作集裁剪和强制垃圾回收。
- Windows x64 安装 EXE 内置运行时和离线词典，可直接覆盖升级。

- Verify browser PDF selections against the viewer's copied text and protect the clipboard during fallback.
- Start quietly in the tray at Windows login. Remove periodic working-set trimming and forced garbage collection.
- Ship a Windows x64 setup EXE with the desktop runtime and offline dictionaries.

## 1.0.0 (2026-10-26)

First public release.

- Global double-click lookup in any Windows application, including Edge's
  built-in PDF viewer, Word, Notepad and browsers.
- Selection capture via UI Automation with a clipboard-safe Ctrl+C fallback
  (the previous clipboard contents are restored).
- Built-in offline English→Chinese (ECDICT) and Chinese→English (CC-CEDICT)
  dictionaries, with standard IPA merged from ipa-dict.
- Phonetic display normalisation, inflection fallback (`perceived → perceive`).
- Windows SAPI pronunciation (Zira / David / Huihui), rate and volume settings.
- Favorites, history, copy, browser search.
- Dictionary import: StarDict (ifo/zip, dictzip), CSV/TSV/TXT, JSON/JSONL,
  `.wlcdb`; enable/disable, priority ordering, delete.
- No-activate popup window, DPI aware, screen-edge flipping, Esc/click-outside/
  timeout dismissal.
- Per-user installation, desktop/start-menu shortcuts, HKCU autostart,
  uninstall entry, tray icon, single instance.
- Self-contained .NET 8 build and a double-click installer (no admin rights).
