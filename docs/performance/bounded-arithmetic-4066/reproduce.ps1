param(
    [Parameter(Mandatory)][string]$MergedCli,
    [Parameter(Mandatory)][string]$CandidateCli,
    [string]$Node = 'node',
    [ValidateSet('all', 'scalar', 'stock', 'bounded', 'allocation')]
    [string]$Group = 'all'
)

$ErrorActionPreference = 'Stop'
$clis = @{ merged = (Resolve-Path $MergedCli).Path; candidate = (Resolve-Path $CandidateCli).Path }
$nodeExe = (Get-Command $Node -CommandType Application | Select-Object -First 1).Source
$nodeVersion = & $nodeExe --version
if ($LASTEXITCODE) { throw "Could not read the Node version from $nodeExe" }
if ($nodeVersion -ne 'v22.23.2') { Write-Warning "Using $nodeVersion. Published timings used v22.23.2." }
$repo = (Resolve-Path "$PSScriptRoot/../../..").Path
$scripts = Join-Path $repo 'benchmarks/cross-runtime/scripts'
$work = Join-Path ([IO.Path]::GetTempPath()) ("bounded-arithmetic-" + [guid]::NewGuid())
Write-Output "Node $nodeVersion. Compiled guest directory: $work"
$stock = @('worker-scaling', 'worker-allocation-scaling', 'worker-allocation-boundaries')
$scalar = @('remainder', 'arithmetic-loop', 'count-primes')
$sources = @{}
foreach ($family in $stock + $scalar) { $sources[$family] = "$scripts/$family.ts" }
$sources.remainder = "$repo/docs/performance/worker-cpu-4053/remainder-control.ts"

function Measure-Rounds([string[]]$Drivers) {
    $engines = @('merged', 'candidate', 'node')
    foreach ($round in 0..2) {
        $families = [string[]]$Drivers.Clone()
        if ($round -eq 1) { [array]::Reverse($families) }
        foreach ($family in $families) {
            foreach ($position in 0..2) {
                $engine = $engines[($round + $position) % 3]
                Write-Output "Round $($round + 1), position $($position + 1), $engine, $family"
                if ($engine -eq 'node') {
                    & $nodeExe --experimental-strip-types --no-warnings $sources[$family]
                } else {
                    dotnet "$work/$engine/$family/guest.dll"
                }
                if ($LASTEXITCODE) { throw "$engine failed for $family" }
            }
        }
    }
}

function Measure-Filtered([string]$Family, [string]$Case, [string[]]$Sizes) {
    $env:SHARPTS_BENCH_CASE = $Case
    $env:SHARPTS_BENCH_WARMUP_MS = '1500'
    $env:SHARPTS_BENCH_SAMPLE_MS = '1500'
    foreach ($size in $Sizes) {
        $env:SHARPTS_BENCH_PARAM = $size
        Measure-Rounds @($Family)
    }
}

$overridePattern = '^(SHARPTS_|PROFILE_WORKERS|DOTNET_STARTUP_HOOKS|(?:DOTNET|COMPlus)_(?:Jit|Tiered|EnableHWIntrinsic))'
$saved = @(Get-ChildItem Env: | Where-Object Name -match $overridePattern)
Push-Location $repo
try {
    foreach ($item in $saved) { Remove-Item -LiteralPath "Env:$($item.Name)" }
    $needed = switch ($Group) {
        'all'        { $stock + $scalar }
        'scalar'     { $scalar }
        'stock'      { $stock }
        'bounded'    { 'arithmetic-loop' }
        'allocation' { 'worker-allocation-scaling' }
    }
    foreach ($family in $needed) {
        foreach ($engine in $clis.Keys) {
            $directory = (New-Item -ItemType Directory -Force "$work/$engine/$family").FullName
            dotnet $clis[$engine] --compile $sources[$family] --verify -o "$directory/guest.dll"
            if ($LASTEXITCODE) { throw "Could not compile $family using $engine" }
        }
    }
    if ($Group -in 'all','scalar') { Measure-Rounds $scalar }
    if ($Group -in 'all','stock') { Measure-Rounds $stock }
    if ($Group -in 'all','bounded') { Measure-Filtered 'arithmetic-loop' 'bounded-arithmetic' @('1000','10000','100000') }
    if ($Group -in 'all','allocation') { Measure-Filtered 'worker-allocation-scaling' 'worker-allocation-fixed-work' @('2','4') }
} finally {
    foreach ($item in @(Get-ChildItem Env: | Where-Object Name -match $overridePattern)) {
        Remove-Item -LiteralPath "Env:$($item.Name)"
    }
    foreach ($item in $saved) { Set-Item -LiteralPath "Env:$($item.Name)" -Value $item.Value }
    Pop-Location
}
