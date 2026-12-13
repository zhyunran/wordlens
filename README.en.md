# WordLens developer guide

[简体中文使用说明](README.md) · [Windows installer](https://github.com/zhyunran/wordlens/releases/latest)

WordLens is an offline Windows tray dictionary for Chinese-speaking readers. Double-clicking a word in another app shows its meaning beside the selection. The UI is in Simplified Chinese. The code demonstrates a local text-selection and lookup workflow built with C#, WPF, Windows UI Automation, SQLite, and SAPI.

To upgrade, run the latest `WordLens-*-Setup.exe`. Setup closes the running instance and, by default, starts the new version quietly in the tray. The login startup preference and user data carry over.

## Source map

| Component | Responsibility |
| --- | --- |
| [MouseHook.cs](src/WordLens/Core/MouseHook.cs) | Global left-button events and double-click detection |
| [SelectionCapture.cs](src/WordLens/Core/SelectionCapture.cs) | UI Automation `TextPattern` ranges, Chromium startup retries, PDF recognition, and the viewer's copy command |
| [ClipboardCompat.cs](src/WordLens/Core/ClipboardCompat.cs) | Win32 snapshots for supported text formats and sequence-guarded clipboard restoration |
| [LookupService.cs](src/WordLens/Core/LookupService.cs) | Local dictionary lookup and inflection handling |
| [PopupController.cs](src/WordLens/Core/PopupController.cs) | Lookup orchestration, in-card navigation, and the non-activating WPF popup |
| [StartupRegistration.cs](src/WordLens/Core/StartupRegistration.cs) | Shared per-user startup registration and Windows startup-app state for the app and installer |
| [Import/](src/WordLens/Import) | StarDict, tabular, JSON, and WordLens dictionary importers |
| [installer/](installer) | WinForms installer bootstrapper and embedded application payload |

The capture worker uses the native Windows UI Automation COM client. The first mouse press in a Chromium window starts preparing its accessibility tree before the second press. If the selected range is still unavailable, WordLens retries the same lookup while the gesture and its target window are current. Ordinary text controls also supply their selected ranges through UI Automation.

For browser PDF surfaces, WordLens can verify an incomplete or stale UI Automation range with the viewer's copied text. Before sending the copy shortcut, it checks the foreground window and snapshots supported clipboard formats, including plain text, HTML, and RTF. It skips simulated copying when it encounters a format it cannot restore safely. It checks the clipboard sequence before attempting restoration to protect newer clipboard contents.

Double-click an English word in a card's definition to look it up in that card. The back arrow returns to the previous entry and scroll position. The typed lookup window can be moved by dragging its header or the border around the content.

Fresh installations register the quiet `--startup` command. The installer uses `--after-install` for the immediate quiet launch and preserves Windows startup-app choices during upgrades. The tray and Settings read the registered state when opened. The user can explicitly change it from either place.

## Build

Use a Windows x64 development machine with the .NET 8 SDK and Python 3.10+. Packaging uses Windows PowerShell 5.1 and the system .NET Framework C# compiler.

```powershell
powershell -ExecutionPolicy Bypass -File tools\fetch_data.ps1
python tools\build_dicts.py --raw data\raw --out data\build
dotnet publish src\WordLens\WordLens.csproj -c Release -r win-x64 --self-contained true -o publish
powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
```

The setup EXE in `dist/` includes the .NET desktop runtime and both offline dictionaries. See [PACKAGING.md](PACKAGING.md) for the installer format and [data/README.md](data/README.md) for data generation.

## Test

```powershell
$env:WORDLENS_HOME = Join-Path $env:TEMP ('wordlens-dev-' + [guid]::NewGuid())
$env:WORDLENS_DICT_DIR = Join-Path $PWD 'data\build'
$out = Join-Path $env:WORDLENS_HOME 'query.json'
Start-Process .\publish\WordLens.exe -ArgumentList ('--query telescope --out "{0}"' -f $out) -Wait
Get-Content $out
dotnet run --project tests\StarDictTests\StarDictTests.csproj -c Release
```

The StarDict suite exercises the production parser. When changing capture, test ordinary text controls and PDF viewers separately. Compare the visible selection, the captured string, and the clipboard contents using synthetic text.

## Licenses

The application code is [MIT](LICENSE). The bundled dictionaries use ECDICT and ipa-dict under MIT and CC-CEDICT under CC BY-SA 4.0. Retain the data licenses and attribution when redistributing the databases. [Third-party notices](THIRD-PARTY-NOTICES.md)
