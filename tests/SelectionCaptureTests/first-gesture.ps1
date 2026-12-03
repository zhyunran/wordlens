param([Parameter(Mandatory)] [string] $AppExe)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or !$env:RUNNER_TEMP) {
    throw 'Only a disposable GitHub-hosted Windows desktop can run this test.'
}
$AppExe = (Resolve-Path -LiteralPath $AppExe).Path
$testRoot = Join-Path $env:RUNNER_TEMP ("WordLens-first-gesture-" + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $testRoot
$priorHome = $env:WORDLENS_HOME
$priorDicts = $env:WORDLENS_DICT_DIR
$env:WORDLENS_HOME = Join-Path $testRoot 'profile'
$env:WORDLENS_DICT_DIR = Join-Path $testRoot 'dicts'
$env:WORDLENS_TRACE_CAPTURE = '1'
$null = New-Item -ItemType Directory -Path $env:WORDLENS_DICT_DIR

function Start-FixtureProcess([string]$Path, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Path)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    [Diagnostics.Process]::Start($info)
}
function Wait-For([string]$Label, [scriptblock]$Probe, [int]$Timeout = 20) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 100
    } while ($watch.Elapsed.TotalSeconds -lt $Timeout)
    throw "Timed out waiting for $Label."
}
function Read-FixtureLog {
    $log = Get-ChildItem -LiteralPath (Join-Path $env:WORDLENS_HOME 'logs') -Filter '*.log' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($log) { Get-Content -LiteralPath $log.FullName -Raw -Encoding UTF8 }
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
public static class FixtureDesktop {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    private delegate bool EnumProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr param);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect bounds);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point pt);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    public static IntPtr Find(string title, int pid) {
        IntPtr hit = IntPtr.Zero;
        EnumWindows((hwnd, p) => {
            if (!IsWindowVisible(hwnd)) return true;
            int owner;
            GetWindowThreadProcessId(hwnd, out owner);
            if (pid != 0 && pid != owner) return true;
            var text = new StringBuilder(512);
            GetWindowText(hwnd, text, text.Capacity);
            if (!text.ToString().StartsWith(title, StringComparison.Ordinal)) return true;
            hit = hwnd;
            return false;
        }, IntPtr.Zero);
        return hit;
    }
    public static void DoubleClickCenter(IntPtr browser) {
        Rect bounds;
        if (!GetWindowRect(browser, out bounds)) throw new Exception("Missing browser bounds");
        var point = new Point { X=(bounds.Left+bounds.Right)/2, Y=(bounds.Top+bounds.Bottom)/2 };
        if (GetForegroundWindow() != browser || GetAncestor(WindowFromPoint(point),2) != browser)
            throw new Exception("The disposable fixture browser does not own the target point");
        if (!SetCursorPos(point.X, point.Y)) throw new Exception("Unable to target the test page");
        Thread.Sleep(40);
        for (int i=0;i<2;i++) {
            mouse_event(0x0002,0,0,0,UIntPtr.Zero);
            Thread.Sleep(40);
            mouse_event(0x0004,0,0,0,UIntPtr.Zero);
            if (i==0) Thread.Sleep(75);
        }
    }
}
'@

$app = $null
$browser = $null
try {
    $null = [FixtureDesktop]::SetThreadDpiAwarenessContext([intptr](-4))
    $csv = Join-Path $testRoot 'fixture.csv'
    [IO.File]::WriteAllText($csv, "word,translation`ntelescope,望远镜`n")
    $import = Join-Path $testRoot 'import.json'
    $cli = Start-FixtureProcess $AppExe @('--import', $csv, '--out', $import)
    if (!$cli.WaitForExit(20000) -or $cli.ExitCode -ne 0 -or !(Get-Content $import -Raw | ConvertFrom-Json).ok) {
        throw 'The one-entry test dictionary did not import.'
    }
    $app = Start-FixtureProcess $AppExe @('--startup')
    $null = Wait-For 'WordLens quiet startup and idle mouse hook' {
        $log = Read-FixtureLog
        $log -match 'Mouse hook installed' -and $log -match 'tray mode ready.+quietStartup=True'
    }
    $page = Join-Path $testRoot 'first.html'
    @'
<!doctype html><meta charset="utf-8">
<style>
html,body { width:100%;height:100%;margin:0;overflow:hidden }
body { display:grid;place-items:center;font:bold 96px/1.2 Arial,sans-serif }
</style>
<span>telescope</span>
<script>
requestAnimationFrame(() => requestAnimationFrame(() => document.title = 'WL-fixture-ready'));
let count = 0;
document.addEventListener('dblclick', () => {
  count++;
  setTimeout(() => { document.title = 'WL-fixture-selected-' + count + '-' + getSelection().toString().trim(); }, 30);
});
</script>
'@ | Set-Content -LiteralPath $page -Encoding utf8
    $browserExe = @(
        (Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe')
        (Join-Path ${env:ProgramFiles(x86)} 'Microsoft\Edge\Application\msedge.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$browserExe) { throw 'Chrome and Edge are unavailable.' }
    $browser = Start-FixtureProcess $browserExe @(
        "--user-data-dir=$(Join-Path $testRoot 'browser')", '--no-first-run', '--no-default-browser-check',
        '--disable-search-engine-choice-screen', '--disable-sync', '--window-position=0,0', '--window-size=860,660',
        "--app=$([uri]::new($page).AbsoluteUri)"
    )
    $window = Wait-For 'the painted Chromium fixture' {
        $handle = [FixtureDesktop]::Find('WL-fixture-ready', 0)
        if ($handle -ne [intptr]::Zero) { $handle }
    }
    $null = [FixtureDesktop]::SetForegroundWindow($window)
    $null = Wait-For 'the fixture to own foreground' { [FixtureDesktop]::GetForegroundWindow() -eq $window } 5
    if ((Read-FixtureLog) -match 'double-click at|popup shown') { throw 'Unexpected gesture before the test.' }
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    [FixtureDesktop]::DoubleClickCenter($window)
    $null = Wait-For 'one page double-click and its exact native selection' {
        [FixtureDesktop]::Find('WL-fixture-selected-1-telescope', 0) -eq $window
    } 8
    $popup = Wait-For 'the WordLens popup window and dictionary hit' {
        if ($app.HasExited) { throw "WordLens exited during capture with code $($app.ExitCode)." }
        if ((Read-FixtureLog) -notmatch "popup shown for 'telescope' found=True") { return }
        $handle = [FixtureDesktop]::Find('WordLens', $app.Id)
        if ($handle -ne [intptr]::Zero) { $handle }
    } 10
    $elapsed.Stop()
    # Use the Windows PowerShell desktop assemblies after the page's first gesture.
    $checkScript = Join-Path $testRoot 'read-popup.ps1'
    @'
param([long]$WindowHandle)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$root = [System.Windows.Automation.AutomationElement]::FromHandle([intptr]$WindowHandle)
$entry = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::NameProperty, 'telescope')
$label = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $entry)
if (!$label -or $label.Current.IsOffscreen) { throw 'The visible headword is missing.' }
'@ | Set-Content -LiteralPath $checkScript -Encoding ascii
    $winps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $check = Start-FixtureProcess $winps @('-NoLogo', '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
        '-File', $checkScript, $popup.ToInt64().ToString())
    if (!$check.WaitForExit(12000) -or $check.ExitCode -ne 0) { throw 'The WordLens headword check failed.' }
    if ([FixtureDesktop]::GetForegroundWindow() -ne $window) { throw 'The source page lost foreground.' }
    $log = Read-FixtureLog
    if ([regex]::Matches($log, 'double-click at').Count -ne 1 -or [regex]::Matches($log, 'popup shown for').Count -ne 1 -or
        $log -notmatch 'capture hwnd=.+method=uia pdf=False') { throw 'Unexpected capture or duplicate gestures.' }
    Write-Output "PASS: first double-click in fresh Chromium selected telescope and displayed its visible entry in $($elapsed.ElapsedMilliseconds) ms, with the browser still in the foreground."
}
catch {
    Write-Host ("Hosted runner session {0}, foreground HWND {1}" -f
        [Diagnostics.Process]::GetCurrentProcess().SessionId, [FixtureDesktop]::GetForegroundWindow())
    Write-Host (Read-FixtureLog)
    throw
}
finally {
    if ($app -and !$app.HasExited) { $app.Kill() }
    if ($browser -and !$browser.HasExited) { $browser.Kill($true) }
    if ($app) { $app.Dispose() }
    if ($browser) { $browser.Dispose() }
    $env:WORDLENS_HOME = $priorHome
    $env:WORDLENS_DICT_DIR = $priorDicts
}
