<#
.SYNOPSIS
Starts a Windows build once with its own empty data folder and checks that it starts, saves its data and closes.
.DESCRIPTION
  pwsh -NoProfile -File eng/smoke-windows.ps1 -Version 1.1.7            the published ZIP
  pwsh -NoProfile -File eng/smoke-windows.ps1 -Version 1.1.7 -Commit <full SHA>   the ZIP of its draft, before publishing
  pwsh -NoProfile -File eng/smoke-windows.ps1 -Exe <path to HandyPlayer.exe>   a local build
Never touches the real user data. The window starts minimized. Expected time: under 1 minute.
#>
param([string]$Version, [string]$Exe, [string]$Commit)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path $root ".harness/smoke-$PID"
$data = Join-Path $work 'data'
$processes = @()

function Start-App {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = Split-Path $Exe
    $info.Environment['HANDYPLAYER_DATA_DIR'] = $data
    [Diagnostics.Process]::Start($info)
}
function Wait-Title($process, [string]$title, [int]$seconds) {
    $until = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $until) {
        $process.Refresh()
        if ($process.HasExited) { throw "The app ended by itself with exit code $($process.ExitCode)" }
        if ($process.MainWindowTitle -eq $title) { return }
        Start-Sleep -Milliseconds 200
    }
    throw "No window '$title' within $seconds s (title now: '$($process.MainWindowTitle)')"
}

New-Item -ItemType Directory -Force $data | Out-Null
try {
    if ($Version) {
        $release = $Commit ? "ci-test-win-x64-candidate-$Commit" : "v$Version"
        gh release download $release -R Belgian-Coder/HandyPlayer -p '*win-x64.zip' -D $work
        if ($LASTEXITCODE) { throw 'Download failed' }
        Expand-Archive (Get-Item "$work/*.zip").FullName "$work/app"
        $Exe = (Get-ChildItem "$work/app" -Recurse -Filter HandyPlayer.exe | Select-Object -First 1).FullName
    }
    $Exe = (Resolve-Path $Exe).Path
    $built = (Get-Item $Exe).VersionInfo.ProductVersion
    if ($Version -and ($built -split '[+]')[0] -ne $Version) { throw "The ZIP of $Version has version $built" }

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $app = Start-App; $processes += $app
    Wait-Title $app 'HandyPlayer' 30
    "Started $built in $([int]$watch.ElapsedMilliseconds) ms"
    Start-Sleep 5 # the startup work in the background
    if (-not (Test-Path "$data/handy.db")) { throw 'The app did not use the temporary data folder' }

    if ([version]($built -split '[+-]')[0] -ge [version]'1.1.7') {
        $second = Start-App; $processes += $second
        Wait-Title $second 'HandyPlayer cannot start' 30
        $second.CloseMainWindow() | Out-Null
        if (-not $second.WaitForExit(10000)) { throw 'The message window of the second copy did not close' }
        'A second copy is refused with a message'
    }

    $watch.Restart()
    $app.CloseMainWindow() | Out-Null
    if (-not $app.WaitForExit(15000)) { throw 'The app did not close within 15 s' }
    "Closed in $([int]$watch.ElapsedMilliseconds) ms with exit code $($app.ExitCode)"
    if ($app.ExitCode) { throw 'Wrong exit code' }
    $problems = Get-ChildItem "$data/logs" -Filter *.log | Select-String '\[(WRN|ERR|FTL)\]' | ForEach-Object Line
    if ($problems) { 'Warnings and errors in the log:'; $problems | Select-Object -First 20 }
    if ($problems -match '\[(ERR|FTL)\]') { throw 'The app logged an error' }
    if ([version]($built -split '[+-]')[0] -gt [version]'1.1.15' -and $problems -match 'Shutdown:') { throw 'Closing the app did not end in time' }
    'PASS'
}
finally {
    foreach ($p in $processes) { if (-not $p.HasExited) { $p.Kill($true); $p.WaitForExit(5000) | Out-Null } }
    Remove-Item -Recurse -Force $work
}
