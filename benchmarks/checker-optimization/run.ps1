#Requires -Version 7.3
[CmdletBinding()]
param(
    [string[]] $CompilerRoots = @("$PSScriptRoot/../.."),
    [string] $OutputDirectory = "$PSScriptRoot/../../obj/checker-optimization",
    [ValidateRange(1, 100)] [int] $Rounds = 3,
    [ValidateRange(3, 1000)] [int] $Samples = 9,
    [switch] $SkipCompilerBuild,
    [switch] $VerifyOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$output = [IO.Path]::GetFullPath($OutputDirectory)
$variants = @($CompilerRoots | ForEach-Object { Get-Item -LiteralPath $_ })
$names = @($variants | ForEach-Object Name)
if (!$names.Count -or ($names | Sort-Object -Unique).Count -ne $names.Count) {
    throw "Each compiler root must have a unique folder name."
}

function Get-Median([double[]] $values) {
    $sorted = @($values | Sort-Object)
    $index = $sorted.Count -shr 1
    if ($sorted.Count % 2) { return $sorted[$index] }
    return ($sorted[$index - 1] + $sorted[$index]) / 2
}

$build = @('-c', 'Release', '--nologo', '-p:MinVerVersionOverride=0.0.0-benchmark', '-p:NuGetAudit=false', '-v:q')
$baselineHash = $null
$originalTiering = $env:DOTNET_TieredCompilation
try {
    foreach ($variant in $variants) {
        $name = $variant.Name
        $compiler = Join-Path $variant.FullName 'src/SharpTS'
        $library = "$compiler/bin/Release/net10.0"
        $destination = "$output/$name"
        if (!$SkipCompilerBuild) { dotnet build "$compiler/SharpTS.csproj" @build }
        dotnet build "$PSScriptRoot/CheckerOptimization.csproj" @build "-p:LibraryDirectory=$library" `
            "-p:BaseIntermediateOutputPath=$destination/obj/" -o "$destination/bin"
        if ((Get-FileHash "$library/SharpTS.dll").Hash -ne (Get-FileHash "$destination/bin/SharpTS.dll").Hash) {
            throw "Runner for $name did not load the expected checker build."
        }
        dotnet "$destination/bin/CheckerOptimization.dll" verify "$destination/snapshot.json"
        $hash = (Get-FileHash "$destination/snapshot.json").Hash
        if ($null -eq $baselineHash) {
            $baselineHash = $hash
            Copy-Item -LiteralPath "$destination/snapshot.json" -Destination "$output/snapshot.json"
        } elseif ($baselineHash -ne $hash) {
            throw "Checker results changed. Compare $output/snapshot.json with $destination/snapshot.json."
        }
        Write-Host "$name snapshot $hash"
    }
    if ($VerifyOnly) { return }
    $env:DOTNET_TieredCompilation = '0'
    $workloads = @(dotnet "$output/$($names[0])/bin/CheckerOptimization.dll" list)
    for ($round = 1; $round -le $Rounds; $round++) {
        foreach ($workload in $workloads) {
            Write-Host "Round $round of $Rounds, $workload"
            # Rotate the first variant to limit bias from machine warm-up.
            for ($i = 0; $i -lt $names.Count; $i++) {
                $name = $names[($i + $round - 1) % $names.Count]
                $destination = "$output/$name"
                dotnet "$destination/bin/CheckerOptimization.dll" $workload "$destination/$workload-$round.json" $Samples
            }
        }
    }
} finally {
    $env:DOTNET_TieredCompilation = $originalTiering
}

$rows = foreach ($workload in $workloads) {
    foreach ($name in $names) {
        $runs = @(for ($round = 1; $round -le $Rounds; $round++) {
            Get-Content -Raw -LiteralPath "$output/$name/$workload-$round.json" | ConvertFrom-Json
        })
        $warm = $runs.Warm
        $cold = $runs.Cold
        $perRound = foreach ($run in $runs) { Get-Median $run.Warm.Milliseconds }
        [pscustomobject]@{
            Workload = $workload
            Variant = $name
            Files = $runs[0].Modules
            Characters = $runs[0].Characters
            Batch = $runs[0].Batch
            ColdMs = Get-Median $cold.Milliseconds
            ColdMinMs = ($cold.Milliseconds | Measure-Object -Minimum).Minimum
            ColdMaxMs = ($cold.Milliseconds | Measure-Object -Maximum).Maximum
            ColdBytes = Get-Median $cold.AllocatedBytes
            WarmMs = Get-Median $warm.Milliseconds
            WarmMinMs = ($warm.Milliseconds | Measure-Object -Minimum).Minimum
            WarmMaxMs = ($warm.Milliseconds | Measure-Object -Maximum).Maximum
            WarmBytes = Get-Median $warm.AllocatedBytes
            RoundMediansMs = $perRound -join ' '
        }
    }
}
$rows | Export-Csv -LiteralPath "$output/results.csv" -UseQuotes AsNeeded
Write-Host "Wrote $output/results.csv"
