#Requires -Version 7
# No SDK, packages, application build, hardware or network required.
param([ValidateSet('restore', 'build', 'test', 'hang')][string]$FailureStep)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$global:HarnessCalls = [Collections.Generic.List[object]]::new()
$global:HarnessFailureStep = $FailureStep
$global:HarnessHangs = $FailureStep -eq 'hang'
function global:dotnet {
    if ($env:DOTNET_GENERATE_ASPNET_CERTIFICATE -ne 'false') {
        throw 'Certificate generation must be disabled before the first dotnet call.'
    }
    if ($env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH -ne 'false') {
        throw 'A build must not add folders to the user PATH: set this before the first dotnet call.'
    }
    $global:HarnessCalls.Add(@($args))
    if ($global:HarnessHangs -and $args[0] -eq 'test') { & pwsh -NoProfile -Command 'Start-Sleep 60'; return }
    $global:LASTEXITCODE = if ($args[0] -eq $global:HarnessFailureStep) { 19 } else { 0 }
}
function Assert([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}
if ($global:HarnessHangs) {
    & "$root/validate.ps1" -NoBuild -TestTimeoutMinutes 0.05
    exit $LASTEXITCODE
}
if ($FailureStep) {
    & "$root/validate.ps1" 6>$null
    $failureExit = $LASTEXITCODE
    $expectedCalls = [Array]::IndexOf(@('restore', 'build', 'test'), $FailureStep) + 1
    Assert ($global:HarnessCalls.Count -eq $expectedCalls) "A failed $FailureStep did not stop later stages."
    exit $failureExit
}
try {
    # Check the plan before any invocation can initialize the environment.
    $stateBefore = Test-Path (Join-Path $root '.harness')
    $cliHomeBefore = $env:DOTNET_CLI_HOME
    & "$root/validate.ps1" -Suite UI -Plan 6>$null
    Assert ($global:HarnessCalls.Count -eq 0) 'Plan must never invoke dotnet.'
    Assert ((Test-Path (Join-Path $root '.harness')) -eq $stateBefore) 'Plan must not create harness state.'
    Assert ($env:DOTNET_CLI_HOME -eq $cliHomeBefore) 'Plan must not change the environment.'

    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = [NullString]::Value
    & "$root/validate.ps1" -Coverage 6>$null
    Assert ($global:HarnessCalls.Count -eq 3) 'Full validation must restore, build and test.'
    Assert ($global:HarnessCalls[0][1] -eq 'HandyPlaylistPlayer.sln') 'Default gate must retain the solution.'
    Assert ($global:HarnessCalls[1] -contains '-warnaserror') 'Warnings-as-errors gate lost.'
    Assert ($global:HarnessCalls[2] -contains '--coverlet') 'Coverage flag lost.'
    Assert ($global:HarnessCalls[2] -contains '--minimum-expected-tests') 'Empty test selections must fail.'
    Assert ($global:HarnessCalls[2] -contains 'Category=LiveDevice') 'Live device exclusion lost.'
    Assert ($global:HarnessCalls[0] -contains '--disable-parallel') 'Restore project concurrency must be bounded.'
    Assert ($global:HarnessCalls[0] -contains '-maxcpucount:2') 'Restore workers must be bounded.'
    Assert ($global:HarnessCalls[1] -contains '-maxcpucount:2') 'Build workers must be bounded.'
    $moduleLimitIndex = [Array]::IndexOf($global:HarnessCalls[2], '--max-parallel-test-modules')
    Assert ($moduleLimitIndex -ge 0 -and $global:HarnessCalls[2][$moduleLimitIndex + 1] -eq '2') 'Test module concurrency must be bounded.'

    $global:HarnessCalls.Clear()
    & "$root/validate.ps1" -Suite Unit -Class '*PlaybackCoordinatorTests' -NoRestore -MaxParallelism 1 6>$null
    Assert ($global:HarnessCalls.Count -eq 2) 'NoRestore must still build and test.'
    Assert ($global:HarnessCalls[0][1] -eq 'tests/HandyPlaylistPlayer.Tests/HandyPlaylistPlayer.Tests.csproj') 'Unit build scope wrong.'
    Assert ($global:HarnessCalls[1] -contains '--project') 'MTP project selection lost.'
    Assert ($global:HarnessCalls[1] -contains '--filter-class') 'xUnit class filter lost.'
    Assert ($global:HarnessCalls[1] -contains '*PlaybackCoordinatorTests') 'Class glob changed.'
    Assert ($global:HarnessCalls[0] -contains '-maxcpucount:1') 'Build ignored the selected worker limit.'
    $moduleLimitIndex = [Array]::IndexOf($global:HarnessCalls[1], '--max-parallel-test-modules')
    Assert ($moduleLimitIndex -ge 0 -and $global:HarnessCalls[1][$moduleLimitIndex + 1] -eq '1') 'Tests ignored the selected module limit.'

    $global:HarnessCalls.Clear()
    & "$root/validate.ps1" -Suite UI -NoBuild -IncludeLiveDevice 6>$null
    Assert ($global:HarnessCalls.Count -eq 1) 'NoBuild must run only tests.'
    Assert ($global:HarnessCalls[0][2] -eq 'tests/HandyPlaylistPlayer.UiTests/HandyPlaylistPlayer.UiTests.csproj') 'UI scope wrong.'
    Assert ($global:HarnessCalls[0] -notcontains '--filter-not-trait') 'Live device opt-in ignored.'

    $global:HarnessCalls.Clear()
    & "$root/validate.ps1" -Suite UI -Plan 6>$null
    Assert ($global:HarnessCalls.Count -eq 0) 'Plan must never invoke dotnet.'
    Assert ($env:DOTNET_CLI_HOME -eq (Join-Path $root '.harness/dotnet')) 'CLI home escaped checkout.'
    Assert ($env:TMPDIR -eq (Join-Path $root '.harness/tmp')) 'Temporary files escaped checkout.'
    Assert ((Get-Content -Raw "$root/harness-env.sh") -match '(?m)^export DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false\r?$') 'The shell harness must not add folders to the user PATH.'
    Assert ($env:DOTNET_GENERATE_ASPNET_CERTIFICATE -eq 'false') 'Harness must not create unsolicited ASP.NET development certificates.'
    $common = git -C $root rev-parse --path-format=absolute --git-common-dir
    Assert ($env:NUGET_PACKAGES.StartsWith((Split-Path $common -Parent))) 'Package cache escaped primary project.'
    Assert (Test-Path $env:NUGET_PACKAGES) 'Package cache not initialized.'
    Assert ($env:NUGET_SCRATCH -eq (Join-Path (Split-Path $env:NUGET_PACKAGES -Parent) 'scratch')) 'NuGet locks must share the package cache scope.'
    Assert (Test-Path $env:NUGET_SCRATCH) 'Shared NuGet lock directory not initialized.'
    Assert ($env:NUGET_SCRATCH -ne $env:TEMP) 'NuGet coordination locks must not use checkout-local TEMP.'
    Assert ($env:NUGET_HTTP_CACHE_PATH -eq (Join-Path (Split-Path $env:NUGET_PACKAGES -Parent) 'http')) 'HTTP downloads must share the OS/architecture cache scope.'

    $global:HarnessCalls.Clear()
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = [NullString]::Value
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = [NullString]::Value
    $benchmarkOutput = Join-Path $root ('.harness/benchmark-contracts/' + [Guid]::NewGuid().ToString('N'))
    & "$root/benchmarks/run-benchmarks.ps1" -Root $root -OutDir $benchmarkOutput
    Assert ($global:HarnessCalls.Count -eq 1 -and $global:HarnessCalls[0][0] -eq 'run') 'Benchmark must use the initialized canonical CLI environment.'
    Assert ((Get-Location).Path -eq $root) 'Benchmark must select the checkout SDK policy.'

    foreach ($step in @('restore', 'build', 'test')) {
        & (Join-Path $PSHOME 'pwsh') -NoProfile -NonInteractive -File $PSCommandPath -FailureStep $step
        Assert ($LASTEXITCODE -eq 19) "$step failure must preserve exit code and stop later stages."
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $output = & (Join-Path $PSHOME 'pwsh') -NoProfile -NonInteractive -File $PSCommandPath -FailureStep hang 2>&1 | Out-String
    Assert ($LASTEXITCODE -ne 0 -and $output -match 'did not end within' -and $clock.Elapsed.TotalSeconds -lt 50) 'A test that hangs must be stopped and fail.'
    $global:LASTEXITCODE = 0
    $cacheContractShell = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
    & $cacheContractShell -NoProfile -NonInteractive -File "$root/tests/CacheRoot.Tests.ps1"
    if ($LASTEXITCODE -ne 0) { throw 'Canonical cache-root contracts failed.' }
    Write-Output 'Harness command, safety-gate, failure and containment checks passed.'
} finally {
    # Remove only the in-process mock function; no filesystem cleanup occurs.
    Remove-Item Function:global:dotnet
}
