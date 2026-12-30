param([string]$OutDir, [string[]]$Files, [string]$Extra = "", [string]$SolverArgs = "", [int]$Timeout = 600)
# Starts a windowless copy of the game as "the player's game" that plays the given recordings back one after
# another; its mod starts the solver copy, hands every position to it, and the solver searches.
# Writes result.json, main.log and solver.log into OutDir. Safe to run several at once: the solver is found by
# its parent process, and every run has its own solver log.
$exe = "C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\SlayTheSpire2.exe"
New-Item -ItemType Directory -Force $OutDir | Out-Null
$log = Join-Path $OutDir "main.log"
$solverLog = Join-Path $OutDir "solver.log"
$list = Join-Path $OutDir "list.txt"
$out = Join-Path $OutDir "result.json"
Remove-Item $log, $out, $solverLog -ErrorAction SilentlyContinue
Set-Content -Path $list -Value $Files -Encoding ascii
$argList = @("--headless", "--force-steam=off", "--log-file", "`"$log`"",
    "--deepspire-dev-play=`"$($list.Replace('\','/'))`"", "--deepspire-dev-play-out=`"$($out.Replace('\','/'))`"",
    "--deepspire-dev-solver-log=`"$($solverLog.Replace('\','/'))`"")
if ($SolverArgs) { $argList += "--deepspire-dev-solver-args=$SolverArgs" }
if ($Extra) { $argList += $Extra.Split(' ') }
$sw = [Diagnostics.Stopwatch]::StartNew()
$main = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru -ArgumentList $argList
$peak = 0; $solverId = 0
while (-not $main.HasExited -and $sw.Elapsed.TotalSeconds -lt $Timeout) {
    Start-Sleep 2
    if (-not $solverId) {
        $child = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($main.Id) AND Name='SlayTheSpire2.exe'" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($child) { $solverId = $child.ProcessId }
    }
    if ($solverId) {
        $s = Get-Process -Id $solverId -ErrorAction SilentlyContinue
        if ($s -and $s.WorkingSet64 -gt $peak) { $peak = $s.WorkingSet64 }
    }
}
if (-not $main.HasExited) { Stop-Process -Id $main.Id -Force -Confirm:$false; "main killed after $([int]$sw.Elapsed.TotalSeconds) s" } else { "main exited after $([int]$sw.Elapsed.TotalSeconds) s" }
"solver pid $solverId, largest working set seen {0:F0} MB" -f ($peak / 1MB)
Start-Sleep 4
if ($solverId) {
    $left = Get-Process -Id $solverId -ErrorAction SilentlyContinue
    if ($left -and $left.ProcessName -eq "SlayTheSpire2") { Stop-Process -Id $solverId -Force -Confirm:$false; "solver was still running: stopped" } else { "solver gone by itself" }
}
