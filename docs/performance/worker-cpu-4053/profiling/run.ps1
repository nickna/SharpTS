# Windows PowerShell 7. Run one instrumented process, recording absolute monotonic
# clock readings (ms) and process CPU time for the measured interval (ms/job).
param(
    [Parameter(Mandatory)] [string] $GuestDirectory,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [ValidateSet('compiled','node','notier')] [string] $Engine,
    [Parameter(Mandatory)] [int] $Workers,
    [int] $Round = 1,
    [int] $Warm = 100,
    [int] $Trials = 100,
    [string] $Group = 'all',
    [long] $AffinityMask = 0
)
$ErrorActionPreference = 'Stop'
$guest = (Resolve-Path $GuestDirectory).Path
$out = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$info = [Diagnostics.ProcessStartInfo]::new()
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardOutput = $true
$info.Environment['PROFILE_WORKERS'] = [string]$Workers
$info.Environment['PROFILE_WARM'] = [string]$Warm
$info.Environment['PROFILE_TRIALS'] = [string]$Trials
if ($Engine -eq 'node') {
    $info.FileName = 'node'
    $info.ArgumentList.Add('--experimental-strip-types')
    $info.ArgumentList.Add('--no-warnings')
    $info.ArgumentList.Add((Join-Path $guest 'main.ts'))
} else {
    $info.FileName = 'dotnet'
    $info.ArgumentList.Add((Join-Path $guest 'main.dll'))
    if ($Engine -eq 'notier') { $info.Environment['DOTNET_TieredCompilation'] = '0' }
}

$launcher = [Diagnostics.Process]::GetCurrentProcess()
$previousMask = $launcher.ProcessorAffinity
$mask = if ($AffinityMask) { [IntPtr]$AffinityMask } else { $previousMask }
try {
    $launcher.ProcessorAffinity = $mask
    $guestProcess = [Diagnostics.Process]::Start($info)
} finally {
    $launcher.ProcessorAffinity = $previousMask
    $launcher.Dispose()
}

try {
    if ($guestProcess.ProcessorAffinity -ne $mask) { throw 'Child did not inherit the affinity mask' }
    $before = $null
    $after = $null
    $rows = [Collections.Generic.List[object]]::new()
    while ($null -ne ($line = $guestProcess.StandardOutput.ReadLine())) {
        switch -Wildcard ($line) {
            'PROFILE_BEGIN' { $guestProcess.Refresh(); $before = $guestProcess.TotalProcessorTime }
            'PROFILE_END'   { $guestProcess.Refresh(); $after = $guestProcess.TotalProcessorTime }
            'TRIAL|*' {
                $tag, $index, $begin, $end, $starts, $ends = $line -split '\|'
                $rows.Add(@{trial = [int]$index; begin = [double]$begin; end = [double]$end
                    starts = [double[]]($starts -split ','); ends = [double[]]($ends -split ',')})
            }
            default { Write-Host $line }
        }
    }
    $guestProcess.WaitForExit()
    if ($guestProcess.ExitCode -ne 0 -or $null -eq $before -or $null -eq $after -or
        @($rows.Where({$_.trial -ge 0})).Count -ne $Trials) {
        throw 'Guest failed or did not produce the expected phase and trial markers'
    }
    $result = @{engine = $Engine; group = $Group; mask = ('0x{0:x}' -f $mask.ToInt64()); workers = $Workers
        round = $Round; warm = $Warm; trials = $Trials; rows = $rows
        process_cpu_ms_per_job = ($after - $before).TotalMilliseconds / $Trials}
    $result | ConvertTo-Json -Depth 5 -Compress |
        Set-Content -Encoding utf8NoBOM (Join-Path $out "$Group-$Workers-$Engine-$Round.json")
} finally {
    $guestProcess.Dispose()
}
