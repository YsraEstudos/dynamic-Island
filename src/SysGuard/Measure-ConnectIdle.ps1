[CmdletBinding()]
param(
    [Parameter(Mandatory)][int] $ProcessId,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $Scenario,
    [ValidateRange(0, 600)][int] $WarmupSeconds = 60,
    [ValidateRange(2, 3600)][int] $SampleSeconds = 300,
    [ValidateRange(1, 20)][int] $Rounds = 3
)

$ErrorActionPreference = 'Stop'
$process = Get-Process -Id $ProcessId
$exePath = $process.Path
$processStart = $process.StartTime
$dll = Get-Item -LiteralPath ([IO.Path]::ChangeExtension($exePath, '.dll')) -ErrorAction SilentlyContinue
$os = Get-CimInstance Win32_OperatingSystem
$output = New-Item -ItemType Directory -Path $OutputDirectory
[ordered]@{
    Scenario = $Scenario
    Computer = $env:COMPUTERNAME
    Windows = "$($os.Caption) $($os.Version)"
    LogicalProcessors = [Environment]::ProcessorCount
    StartedUtc = [DateTime]::UtcNow.ToString('o')
    Executable = $exePath
    ExecutableSha256 = (Get-FileHash -LiteralPath $exePath).Hash
    DllSha256 = if ($dll) { (Get-FileHash -LiteralPath $dll.FullName).Hash }
    WarmupSeconds = $WarmupSeconds
    SampleSeconds = $SampleSeconds
    Rounds = $Rounds
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output.FullName 'scenario.json') -Encoding utf8

Start-Sleep -Seconds $WarmupSeconds
for ($round = 1; $round -le $Rounds; $round++) {
    $clock = [Diagnostics.Stopwatch]::new()
    & {
        do {
            $process.Refresh()
            if ($process.HasExited -or $process.StartTime -ne $processStart) {
                throw "O processo $ProcessId encerrou durante a medição."
            }
            $io = Get-CimInstance Win32_PerfRawData_PerfProc_Process -Filter "IDProcess = $ProcessId"
            if (-not $clock.IsRunning) { $clock.Start() }
            $elapsed = $clock.Elapsed.TotalSeconds
            [pscustomobject]@{
                Utc = [DateTime]::UtcNow.ToString('o')
                ElapsedSeconds = $elapsed
                CpuSeconds = $process.TotalProcessorTime.TotalSeconds
                PrivateBytes = $process.PrivateMemorySize64
                WorkingSetBytes = $process.WorkingSet64
                Threads = $process.Threads.Count
                Handles = $process.HandleCount
                ProcessWriteOperations = $io.IOWriteOperationsPersec
                ProcessWriteBytes = $io.IOWriteBytesPersec
            }
            if ($elapsed -lt $SampleSeconds) { Start-Sleep -Milliseconds 1000 }
        } while ($elapsed -lt $SampleSeconds)
    } | Export-Csv -LiteralPath (Join-Path $output.FullName "round-$round.csv") -NoTypeInformation
}
