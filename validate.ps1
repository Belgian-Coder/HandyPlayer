#Requires -Version 7
<#
.SYNOPSIS
    Single validation entry point for HandyPlayer: restore, build (warnings as errors), and run the hermetic test suite.
    Run locally on an approved native host; GitHub Actions only run it on local self-hosted runners via the shared build.yml.

.EXAMPLE
    pwsh ./validate.ps1
.EXAMPLE
    pwsh ./validate.ps1 -Coverage
.EXAMPLE
    # Also run the live Handy device tests (needs HANDY_CONNECTION_KEY and an online device)
    pwsh ./validate.ps1 -IncludeLiveDevice
#>
param(
    [string]$Configuration = "Release",
    # Collect Cobertura coverage via coverlet.MTP into TestResults/.
    [switch]$Coverage,
    # Reuse the existing build output (e.g. right after an IDE build).
    [switch]$NoBuild,
    [switch]$IncludeLiveDevice,
    [ValidateSet('All', 'Unit', 'UI')]
    [string]$Suite = 'All',
    # xUnit MTP class filter (fully qualified name, * wildcard supported).
    [string]$Class,
    # Use only after a successful restore for this checkout/configuration.
    [switch]$NoRestore,
    # Bound MSBuild workers and concurrently running test modules per invocation.
    [ValidateRange(1, 64)]
    [int]$MaxParallelism = 2,
    # The tests take about a minute. A test that hangs would keep the build machine busy for ever.
    [ValidateRange(0.01, 600)]
    [double]$TestTimeoutMinutes = 15,
    # Print the exact command plan without invoking dotnet or creating state.
    [switch]$Plan
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$solution = "HandyPlaylistPlayer.sln"
$results = Join-Path $PSScriptRoot "TestResults"
$target = switch ($Suite) {
    'Unit' { 'tests/HandyPlaylistPlayer.Tests/HandyPlaylistPlayer.Tests.csproj' }
    'UI' { 'tests/HandyPlaylistPlayer.UiTests/HandyPlaylistPlayer.UiTests.csproj' }
    default { $solution }
}
if (-not $Plan) { . "$PSScriptRoot/harness-env.ps1" }

# The build tools show these names, one per line, when a run on another machine fails.
function Write-FailedTests([datetime]$Since) {
    if (-not $env:BUILD_RELEASE_FAILED_TESTS) { return }
    try {
        $names = Get-ChildItem $results -Filter *.trx -Recurse -ErrorAction Stop |
            Where-Object LastWriteTime -ge $Since |
            ForEach-Object { ([xml](Get-Content -Raw -LiteralPath $_.FullName)).TestRun.Results.UnitTestResult } |
            Where-Object outcome -eq 'Failed' | ForEach-Object testName | Sort-Object -Unique
        if ($names) { $names | Set-Content -LiteralPath $env:BUILD_RELEASE_FAILED_TESTS -Encoding utf8 }
    }
    catch { Write-Warning "Could not list the failed tests: $_" }
}

# Ends everything that this script started when the time is over. The step then fails by itself.
$stopAfter = {
    param($Owner, $Seconds)
    Start-Sleep -Seconds $Seconds
    $all = Get-Process | Where-Object Id -ne $Owner
    $ids = [Collections.Generic.HashSet[int]]::new([int[]]@($Owner))
    do { $found = @($all | Where-Object { -not $ids.Contains($_.Id) -and $_.Parent -and $ids.Contains($_.Parent.Id) }); $found | ForEach-Object { [void]$ids.Add($_.Id) } } while ($found)
    'too long'
    $all | Where-Object { $ids.Contains($_.Id) } | Stop-Process -Force -ErrorAction SilentlyContinue
}

function Invoke-Step([string]$Name, [string[]]$Arguments) {
    Write-Host "==> $Name" -ForegroundColor Cyan
    if ($Plan) {
        Write-Host ('dotnet ' + (($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '))
        return
    }
    $started = Get-Date
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $watch = if ($Name -eq 'test') { Start-ThreadJob -ScriptBlock $stopAfter -ArgumentList $PID, ($TestTimeoutMinutes * 60) }
    $global:LASTEXITCODE = $null
    & dotnet @Arguments
    $code = $LASTEXITCODE
    if ($watch) {
        if (Receive-Job $watch) { [void](Wait-Job $watch -Timeout 10); if (-not $code) { $code = 124 }; Write-Host "The tests did not end within $TestTimeoutMinutes minutes and were stopped." -ForegroundColor Red }
        Remove-Job $watch -Force
    }
    if ($null -eq $code) { $code = 1 }
    if ($code -ne 0) {
        if ($Name -eq 'test') { Write-FailedTests $started }
        Write-Host "FAILED: $Name (exit $code)" -ForegroundColor Red
        exit $code
    }
    Write-Host ("    {0} ok in {1:n1}s" -f $Name, $sw.Elapsed.TotalSeconds) -ForegroundColor DarkGray
}

if (-not $NoBuild) {
    if (-not $NoRestore) {
        Invoke-Step 'restore' @('restore', $target, '--nologo', '--disable-parallel', "-maxcpucount:$MaxParallelism")
    }
    Invoke-Step 'build' @('build', $target, '-c', $Configuration, '--no-restore', '--nologo', '-warnaserror', "-maxcpucount:$MaxParallelism")
}

$testArgs = @(
    'test', $(if ($Suite -eq 'All') { '--solution' } else { '--project' }), $target,
    "-c", $Configuration, "--no-build",
    "--results-directory", $results,
    '--max-parallel-test-modules', "$MaxParallelism",
    '--minimum-expected-tests', '1',
    "--report-xunit-trx"
)
if (-not $IncludeLiveDevice) { $testArgs += @("--filter-not-trait", "Category=LiveDevice") }
if ($Coverage) { $testArgs += @("--coverlet", "--coverlet-output-format", "cobertura") }
if ($Class) { $testArgs += @('--filter-class', $Class) }

Invoke-Step "test" $testArgs

if ($Plan) { Write-Host 'Plan only; validation was not run.' }
else { Write-Host "Validation passed ($Suite). Test results: $results" -ForegroundColor Green }
