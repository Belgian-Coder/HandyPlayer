$ErrorActionPreference = 'Stop'
# eng/ship.py tells how to wait for it with factory.exe await, and its log always ends with the line that wait needs.
$root = Split-Path -Parent $PSScriptRoot
$python = (Get-Command python, python3 -ErrorAction SilentlyContinue | Select-Object -First 1).Source
$work = Join-Path ([IO.Path]::GetTempPath()) "handy-ship-$([guid]::NewGuid().ToString('N'))"

# Every program that ship.py would start is faked, so nothing is built, pushed, tagged or published.
$driver = @'
import subprocess, sys, types
sys.path.insert(0, sys.argv[1] + "/eng")
import ship

def fake(argv, **_):
    words = [str(a) for a in argv]
    out = ""
    if words[:2] == ["git", "rev-parse"]:
        out = "" if "--verify" in words else "a" * 40
    if words[:3] == ["gh", "run", "list"]:
        out = '[{"databaseId": 1, "headSha": "%s", "status": "completed", "conclusion": "success"}]' % ("a" * 40)
    code = 1 if sys.argv[2] == "fail" and any("validate" == w for w in words) else 0
    if words[:2] == ["git", "merge-base"]:
        code = 0 if words[-2] != "origin/main" else 1
    return types.SimpleNamespace(returncode=code, stdout=out, stderr="")

ship.subprocess.run = fake
if sys.argv[2] == "overlap":
    ship.LOG.parent.mkdir(exist_ok=True)
    ship.LOG.write_text("active run\n", encoding="utf-8")
    with ship.release_lock():
        try:
            ship.main()
        except SystemExit as error:
            assert "release lock" in str(error)
        else:
            raise AssertionError("second release was admitted")
        assert ship.LOG.read_text(encoding="utf-8") == "active run\n"
    sys.exit(0)

ship.main()
'@

try {
    New-Item -ItemType Directory -Path "$work/eng", "$work/src/HandyPlaylistPlayer.App" | Out-Null
    Copy-Item "$root/eng/ship.py" "$work/eng/ship.py"
    Set-Content "$work/src/HandyPlaylistPlayer.App/HandyPlaylistPlayer.App.csproj" '<Project><Version>9.9.9</Version></Project>'
    Set-Content "$work/driver.py" $driver
    $log = "$work/.harness/ship.log".Replace('\', '/')

    foreach ($case in @(
            @{ Name = 'pass'; Notes = '9.9.9'; Code = 0; End = 'SHIP ENDED: released 9.9.9 *' },
            @{ Name = 'fail'; Notes = '9.9.9'; Code = 1; End = 'SHIP ENDED: FAILED (exit 1)*validate*' },
            @{ Name = 'early'; Notes = '1.0.0'; Code = 1; End = 'SHIP ENDED: FAILED: the project is version 9.9.9*' })) {
        Set-Content "$work/RELEASE-NOTES.md" "# HandyPlayer $($case.Notes)"
        $output = @(& $python -B "$work/driver.py" $work.Replace('\', '/') $case.Name 2>&1 | ForEach-Object { "$_" })
        if ($LASTEXITCODE -ne $case.Code) { throw "$($case.Name): exit $LASTEXITCODE, expected $($case.Code)`n$($output -join "`n")" }
        $wait = "D:/Projects/factory/factory.exe await `"HandyPlayer`" --file `"*/.harness/ship.log`" --line `"SHIP ENDED`""
        if ($output[0] -notlike "*$wait*") { throw "$($case.Name): the first line does not say how to wait: $($output[0])" }
        $lines = @(Get-Content $log)
        if ($lines[-1] -notlike $case.End) { throw "$($case.Name): the log ends with '$($lines[-1])'" }
        if (@($lines -like '*SHIP ENDED*').Count -ne 1) { throw "$($case.Name): the log must hold one end line, not one of an earlier run" }
        if ($case.Name -ne 'early' -and -not ($lines -like '*eng/build.py validate*')) { throw "$($case.Name): the steps are not in the log" }
    }
    & $python -B "$work/driver.py" $work.Replace('\', '/') overlap
    if ($LASTEXITCODE) { throw 'Overlapping release damaged the active log' }
    Write-Host 'Ship tests passed'
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
