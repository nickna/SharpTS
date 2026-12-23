[CmdletBinding()]
param(
    [ValidateSet('smoke', 'full')]
    [string]$Profile = 'smoke',
    [string]$ResultsDirectory = 'artifacts/typescript-conformance',
    [switch]$NoBuild,
    [switch]$NoAcquire
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$project = 'tests/conformance/SharpTS.TypeScriptConformance/SharpTS.TypeScriptConformance.csproj'
$results = [IO.Path]::GetFullPath($ResultsDirectory, $repositoryRoot)
# A unique run directory prevents a stale summary/TRX from passing a zero-test invocation.
$runDirectory = Join-Path $results ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runDirectory -Force | Out-Null
$environmentNames = @('SHARPTS_TSCONFORMANCE_GATE_PROFILE', 'SHARPTS_TSCONFORMANCE_REPORT_DIR')
$savedEnvironment = @{}
foreach ($name in $environmentNames) { $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }

Push-Location $repositoryRoot
try {
    if ($env:SHARPTS_TSCONFORMANCE_UPDATE_BASELINE -in @('1', 'true')) {
        throw 'Baseline updates are forbidden in this gate. Unset SHARPTS_TSCONFORMANCE_UPDATE_BASELINE.'
    }
    # submodule update reads the index, including during a staged corpus migration.
    $gitlink = & git ls-files --stage -- external/typescript
    if ($LASTEXITCODE -ne 0 -or @($gitlink).Count -ne 1 -or $gitlink -notmatch '^160000 ([0-9a-f]{40}) 0\s+external/typescript$') {
        throw 'Cannot resolve the pinned TypeScript corpus gitlink.'
    }
    $revision = $Matches[1]
    if ($revision -cne '715a8bf8d11b6ffac48be74167ea8caefa09e7a7') {
        throw "Unexpected TypeScript 7.1.2 gitlink: $revision."
    }
    if (-not $NoAcquire) {
        # Abort stalled HTTP transfers without limiting the duration of a progressing checkout.
        for ($attempt = 1; $attempt -le 2; $attempt++) {
            & git -c core.longpaths=true -c http.lowSpeedLimit=1024 -c http.lowSpeedTime=30 `
                submodule update --init --depth 1 external/typescript
            if ($LASTEXITCODE -eq 0) { break }
            if ($attempt -eq 2) { throw 'Cannot acquire the pinned TypeScript corpus (network/submodule failure).' }
            Write-Warning "TypeScript corpus acquisition failed (git exit $LASTEXITCODE). Retrying once in 2 seconds."
            Start-Sleep -Seconds 2
        }
    }
    $corpus = Join-Path $repositoryRoot 'external/typescript'
    $versionFile = Join-Path $corpus 'tsc/internal/core/version.go'
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf) -or
        (Get-Content -LiteralPath $versionFile -Raw) -cnotmatch '(?m)^var version = "([^"]+)"\s*$' -or
        $Matches[1] -cne '7.1.2') {
        throw 'Expected TypeScript 7.1.2 in tsc/internal/core/version.go. Run without -NoAcquire.'
    }
    $version = $Matches[1]
    foreach ($required in @('tsc/testdata/tests/cases/conformance', 'tsc/testdata/baselines/reference/conformance', 'tsc/testdata/tests/lib')) {
        $directory = Join-Path $corpus $required
        if (-not (Test-Path -LiteralPath $directory -PathType Container) -or
            -not (Get-ChildItem -LiteralPath $directory | Select-Object -First 1)) {
            throw "TypeScript corpus is unavailable/incomplete: missing or empty $required. Run without -NoAcquire."
        }
    }
    $actualRevision = & git -C $corpus rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $actualRevision -cne $revision) {
        throw "TypeScript corpus revision mismatch: expected $revision; got $actualRevision."
    }
    & git -C $corpus diff --quiet HEAD --
    if ($LASTEXITCODE -ne 0) { throw 'TypeScript corpus has modified/missing tracked files; use a clean pinned checkout.' }
    $untracked = & git -C $corpus ls-files --others --exclude-standard
    if ($LASTEXITCODE -ne 0 -or $untracked) { throw 'TypeScript corpus must not contain untracked reference inputs.' }
    @{
        profile = $Profile; corpus = $revision; referenceVersion = $version
        reference = 'Checked-in tsc diagnostics at tsc/testdata/baselines/reference/conformance'
        dotnet = (& dotnet --version)
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runDirectory 'inputs.json')
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve the .NET SDK from global.json.' }

    $env:SHARPTS_TSCONFORMANCE_GATE_PROFILE = $Profile
    $env:SHARPTS_TSCONFORMANCE_REPORT_DIR = $runDirectory
    $arguments = @('test', $project, '--configuration', 'Release', '-m:1',
        '--filter', 'FullyQualifiedName=SharpTS.TypeScriptConformance.TypeScriptConformanceTests.InterpretedBaseline|FullyQualifiedName~SharpTS.TypeScriptConformance.TypeScriptConformanceGateTests',
        '--logger', 'trx;LogFileName=conformance.trx', '--results-directory', $runDirectory,
        '--blame-hang-timeout', $(if ($Profile -eq 'smoke') { '3m' } else { '12m' }),
        '--blame-hang-dump-type', 'none')
    if ($NoBuild) { $arguments += '--no-build' }
    & dotnet @arguments 2>&1 | Tee-Object -FilePath (Join-Path $runDirectory 'test.log') | Write-Host
    if ($LASTEXITCODE -ne 0) { throw "TypeScript $Profile baseline gate failed. See $runDirectory." }
    $summaryPath = Join-Path $runDirectory 'summary.json'
    if (-not (Test-Path -LiteralPath $summaryPath)) { throw 'Baseline fact did not complete; no summary was produced.' }
    $summary = Get-Content -LiteralPath $summaryPath -Raw | ConvertFrom-Json
    [xml]$trx = Get-Content -LiteralPath (Join-Path $runDirectory 'conformance.trx') -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    if (-not $summary.completed -or -not $summary.passed -or $summary.count -le 0 -or
        [int]$counters.executed -le 0 -or [int]$counters.failed -ne 0) {
        throw 'TypeScript gate did not execute a successful, non-empty baseline comparison.'
    }
    Write-Host "TypeScript $Profile gate passed: $($summary.count) corpus cases in $($summary.seconds.ToString('F1'))s. Artifacts: $runDirectory"
}
catch {
    $_ | Out-String | Set-Content -LiteralPath (Join-Path $runDirectory 'failure.txt')
    throw
}
finally {
    foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
    Pop-Location
}
