param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or !$env:RUNNER_TEMP) {
    throw 'This test needs a fresh GitHub-hosted Windows account.'
}

$setup = (Resolve-Path -LiteralPath $Installer).Path
$appDir = Join-Path $env:LOCALAPPDATA 'WordLens'
$app = Join-Path $appDir 'WordLens.exe'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvalKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$expected = '"' + $app + '" --startup'
$testHome = Join-Path $env:RUNNER_TEMP ('WordLens-startup-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $testHome
Remove-Item Env:WORDLENS_HOME, Env:WORDLENS_DICT_DIR -ErrorAction SilentlyContinue

function Get-RunValue {
    (Get-ItemProperty -LiteralPath $runKey -Name WordLens -ErrorAction SilentlyContinue).WordLens
}

function Install-WordLens {
    $process = Start-Process -FilePath $setup -ArgumentList '--silent','--no-launch' -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "Installer exit code $($process.ExitCode)" }
}

function Wait-ForQuietLaunch([Diagnostics.Process]$Process, [string]$Origin) {
    $deadline = [DateTime]::UtcNow.AddSeconds(22)
    $record = ''
    do {
        $Process.Refresh()
        if ($Process.HasExited) { throw "WordLens exited with $($Process.ExitCode)." }
        $log = @(Get-ChildItem -Path (Join-Path $appDir 'logs\wordlens-*.log') -File -ErrorAction SilentlyContinue |
            ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 }) -join "`n"
        $start = $log.LastIndexOf("starting, pid=$($Process.Id),", [StringComparison]::Ordinal)
        if ($start -ge 0) { $record = $log.Substring($start) }
        if ($record -match "launch=$Origin quietStartup=True" -and $record -match 'Mouse hook installed' -and
            $record -match 'tray mode ready.*quietStartup=True' -and $Process.MainWindowHandle -eq [intptr]::Zero) {
            return
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The $Origin command did not start a quiet ready tray process.`n$record"
}

function Invoke-WordLensCli([string]$Mode) {
    $out = Join-Path $testHome ([guid]::NewGuid().ToString('N') + '.json')
    $process = Start-Process -FilePath $app -ArgumentList "$Mode --out `"$out`"" -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw "WordLens $Mode failed with $($process.ExitCode)" }
    Get-Content -Raw -LiteralPath $out -Encoding UTF8 | ConvertFrom-Json
}

if ((Test-Path -LiteralPath $app) -or (Get-RunValue) -or (Get-Process WordLens -ErrorAction SilentlyContinue)) {
    throw 'The Windows runner already has WordLens.'
}
Install-WordLens
if ((Get-RunValue) -cne $expected -or !(Invoke-WordLensCli '--diag').autostart) {
    throw 'Fresh install did not register quiet startup correctly.'
}
Write-Host '[PASS] Fresh install enables quiet login startup'

$null = New-Item -Path $approvalKey -Force
$disabled = [byte[]](3, 0, 0, 0) + [BitConverter]::GetBytes([DateTime]::UtcNow.ToFileTimeUtc())
$null = New-ItemProperty -LiteralPath $approvalKey -Name WordLens -PropertyType Binary -Value $disabled -Force
Install-WordLens
if ((Invoke-WordLensCli '--diag').autostart -or
    [Convert]::ToHexString((Get-ItemProperty -LiteralPath $approvalKey -Name WordLens).WordLens) -ne
    [Convert]::ToHexString($disabled)) { throw 'The upgrade did not preserve the Windows startup-app preference.' }
Write-Host '[PASS] Upgrade preserves the Windows startup-app switch'

$off = Invoke-WordLensCli '--autostart-off'
if (!$off.ok -or $off.autostart -or (Get-RunValue)) { throw 'Explicit disable did not remove the Run registration.' }
Install-WordLens
if ((Get-RunValue) -or (Invoke-WordLensCli '--diag').autostart) { throw 'Upgrade re-enabled explicit opt-out.' }
Write-Host '[PASS] Explicit disable survives an upgrade'

$on = Invoke-WordLensCli '--autostart-on'
if (!$on.ok -or !$on.autostart -or (Get-RunValue) -cne $expected) {
    throw 'Explicit enable did not register and enable startup.'
}
Remove-ItemProperty -LiteralPath $runKey -Name WordLens
if ((Invoke-WordLensCli '--diag').autostart -or (Get-RunValue)) { throw 'Diagnostics resurrected a missing Run entry.' }
Install-WordLens
if ((Get-RunValue) -cne $expected) { throw 'Upgrade did not repair missing registration for explicit opt-in.' }
Write-Host '[PASS] Upgrade repairs a missing registration for users who opted in'

$command = Get-RunValue
if ($command -cnotmatch '^"(.+)" (--startup)$' -or $Matches[1] -cne $app) { throw 'Run command cannot be executed.' }
$launched = Start-Process -FilePath $Matches[1] -ArgumentList $Matches[2] -PassThru -WindowStyle Hidden
try {
    Wait-ForQuietLaunch $launched 'startup-argument'
    $again = Start-Process -FilePath $app -ArgumentList '--startup' -Wait -PassThru -WindowStyle Hidden
    if ($again.ExitCode -ne 0 -or @(Get-Process -Name WordLens).Count -ne 1) {
        throw 'Repeated startup did not leave exactly one instance.'
    }
    Write-Host '[PASS] Registered command starts WordLens quietly, waits ready, and stays single-instance'

    $upgrade = Start-Process -FilePath $setup -ArgumentList '--silent' -PassThru -WindowStyle Hidden
    if (!$upgrade.WaitForExit(40000) -or $upgrade.ExitCode -ne 0) { throw 'Silent installer failed to relaunch.' }
    $launched.Refresh()
    $newProcess = @(Get-Process -Name WordLens -ErrorAction SilentlyContinue)
    if (!$launched.HasExited -or $newProcess.Count -ne 1 -or $newProcess[0].Id -eq $launched.Id) {
        throw 'Upgrade did not replace the live WordLens process.'
    }
    Wait-ForQuietLaunch $newProcess[0] 'installer'
    Write-Host '[PASS] Upgrade closes the old process and launches WordLens quietly'
}
finally {
    Get-Process -Name WordLens -ErrorAction SilentlyContinue | Stop-Process
}
