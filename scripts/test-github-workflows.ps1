[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$workflowRoot = Join-Path $repositoryRoot '.github\workflows'
$errors = [System.Collections.Generic.List[string]]::new()
$workflowFiles = @(Get-ChildItem -LiteralPath $workflowRoot -Filter '*.yml' -File)

function Get-WorkflowJob([string]$Content, [string]$Name, [string]$WorkflowName) {
    $escapedName = [regex]::Escape($Name)
    $match = [regex]::Match($Content, "(?ms)^  ${escapedName}:\r?\n.*?(?=^  [A-Za-z0-9_-]+:\r?\n|\z)")
    if (-not $match.Success) {
        $errors.Add("$WorkflowName is missing the '$Name' job.")
        return ''
    }
    return $match.Value
}

foreach ($file in $workflowFiles) {
    $relativePath = [IO.Path]::GetRelativePath($repositoryRoot, $file.FullName).Replace('\', '/')
    $content = Get-Content -LiteralPath $file.FullName -Raw

    if ($content -notmatch '(?m)^permissions:\s*$') {
        $errors.Add("$relativePath must declare top-level permissions.")
    }
    if ($content -match '(?m)runs-on:\s*[^\r\n]*-latest(?:\s|\]|$)') {
        $errors.Add("$relativePath uses a floating runner label.")
    }
    if ($content -match '(?m)^\s*dotnet-version:') {
        $errors.Add("$relativePath must select .NET through global.json.")
    }

    foreach ($match in [regex]::Matches($content, '(?m)^\s*-?\s*uses:\s*(?<action>[^\s#]+)')) {
        $action = $match.Groups['action'].Value
        if ($action.StartsWith('./', [StringComparison]::Ordinal)) { continue }
        if ($action -notmatch '@[0-9a-f]{40}$') {
            $errors.Add("$relativePath uses a non-immutable action reference: $action")
        }
    }

    foreach ($upload in [regex]::Matches(
        $content,
        '(?ms)^\s*-?\s*uses:\s*actions/upload-artifact@[0-9a-f]{40}[^\r\n]*\r?\n(?<body>(?:\s{8,}[^\r\n]*\r?\n){1,20})')) {
        if ($upload.Groups['body'].Value -notmatch '(?m)^\s+retention-days:\s*\d+\s*$') {
            $errors.Add("$relativePath upload-artifact step must declare retention-days.")
        }
    }

    $checkouts = [regex]::Matches($content, '(?ms)^\s*- uses: actions/checkout@[0-9a-f]{40}[^\r\n]*\r?\n(?<body>(?:\s{8,}[^\r\n]*\r?\n){0,5})')
    foreach ($checkout in $checkouts) {
        if ($checkout.Groups['body'].Value -notmatch '(?m)^\s+persist-credentials:\s*false\s*$') {
            $errors.Add("$relativePath checkout must disable persisted credentials.")
        }
    }
}

$benchmark = Get-Content -LiteralPath (Join-Path $workflowRoot 'benchmarks.yml') -Raw
if ($benchmark -notmatch 'node-version-file:\s*\.node-version') {
    $errors.Add('benchmarks.yml must use .node-version by default.')
}
if ($benchmark -notmatch 'bun-version-file:\s*\.bun-version') {
    $errors.Add('benchmarks.yml must use .bun-version.')
}

$ci = Get-Content -LiteralPath (Join-Path $workflowRoot 'ci.yml') -Raw
foreach ($requiredText in @(
    'scripts/get-ci-change-scope.ps1',
    'scripts/test-ci-change-scope.ps1',
    'scripts/test-standalone-shard-plan.ps1',
    'fetch-depth: 0',
    "mode: `${{ steps.scope.outputs.mode }}",
    "reason: `${{ steps.scope.outputs.reason }}",
    'name: Lightweight C# validation',
    'name: Gate'
)) {
    if (-not $ci.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml is missing change-routing contract text: $requiredText")
    }
}
foreach ($jobName in @('build', 'core-tests', 'gui-tests', 'benchmark-smoke', 'process-tests', 'standalone', 'typescript-conformance', 'editor-contract', 'dap-macos-smoke', 'aot-ratchet', 'native-aot-compile-smoke')) {
    $job = Get-WorkflowJob $ci $jobName 'ci.yml'
    if (-not $job.Contains('needs: workflow-policy', [StringComparison]::Ordinal) -or
        -not $job.Contains("if: needs.workflow-policy.outputs.mode == 'full'", [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml '$jobName' must run only after full change classification.")
    }
}
$lightweightJob = Get-WorkflowJob $ci 'lightweight-validation' 'ci.yml'
if (-not $lightweightJob.Contains("if: needs.workflow-policy.outputs.mode == 'csharp-trivia-only'", [StringComparison]::Ordinal)) {
    $errors.Add('ci.yml lightweight-validation must run only for C# trivia changes.')
}
$ciGateJob = Get-WorkflowJob $ci 'gate' 'ci.yml'
if ($ciGateJob -notmatch '(?m)^    needs: \[[^\r\n]*\bstandalone\b' -or
    $ciGateJob -notmatch '(?m)^          \$heavy = @\([^\r\n]*''standalone''') {
    $errors.Add('ci.yml Gate must require standalone tests in the full route and skip them in lightweight routes.')
}
$buildJob = Get-WorkflowJob $ci 'build' 'ci.yml'
$coreJob = Get-WorkflowJob $ci 'core-tests' 'ci.yml'
$guiJob = Get-WorkflowJob $ci 'gui-tests' 'ci.yml'
$processJob = Get-WorkflowJob $ci 'process-tests' 'ci.yml'
$standaloneJob = Get-WorkflowJob $ci 'standalone' 'ci.yml'
if ($coreJob -match 'osslsigncode|signature-verifier' -or
    [regex]::Matches($ci, 'get-osslsigncode\.ps1').Count -ne 1) {
    $errors.Add('Only the Windows process partition should acquire the signature verifier, once per run.')
}
$curlBudget = '--connect-timeout 10 --max-time 40 --retry 2 --retry-max-time 100'
$signatureTool = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'get-osslsigncode.ps1') -Raw
foreach ($requiredText in @("`$version = '2.16'",
    'https://github.com/mtrojnar/osslsigncode/releases/download/2.16/osslsigncode-2.16-windows-amd64.zip',
    '125903750deb7b633c57a81fe3c6ae945a271c30e382b9413a2af4e4d6248ee3',
    'osslsigncode-$version-windows-amd64/osslsigncode.exe',
    "curl.exe --disable --fail --location --proto '=https'", $curlBudget,
    '--remove-on-error --output $archivePath $uri',
    'Get-FileHash -LiteralPath $archivePath -Algorithm SHA256', 'archive checksum mismatch',
    'Expand-Archive -LiteralPath $archivePath', '& $executable --version', '$LASTEXITCODE -ne 0 -or $versionOutput')) {
    if (-not $signatureTool.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Independent signature verifier acquisition is missing its pinned/fail-closed contract: $requiredText")
    }
}
if ($signatureTool -notmatch '--output \$archivePath \$uri\s+if \(\$LASTEXITCODE -ne 0\) \{\s+throw\b') {
    $errors.Add('A failed verifier download must stop acquisition before the archive is used.')
}
if ($signatureTool.IndexOf('Get-FileHash', [StringComparison]::Ordinal) -gt
    $signatureTool.IndexOf('Expand-Archive', [StringComparison]::Ordinal)) {
    $errors.Add('Independent signature verifier acquisition must validate SHA256 before extracting or executing.')
}
$coreFilter = 'Category!=LiveNetwork&Category!=LoadSensitive&Category!=npm&FullyQualifiedName!~SharpTS.Tests.CompilerTests.StandaloneDllTests.'
$standaloneFilter = $coreFilter.Replace('FullyQualifiedName!~', 'FullyQualifiedName~')
. (Join-Path $PSScriptRoot 'core-test-partitions.ps1')
$corePartitions = Get-CoreTestFilters
if ($corePartitions.Base -cne $coreFilter) { $errors.Add('Core partitions changed the existing core/category boundary.') }
foreach ($partition in @($coreJob, $processJob, $standaloneJob)) {
    if (-not $partition.Contains('os: [ubuntu-24.04, windows-2025]', [StringComparison]::Ordinal)) {
        $errors.Add('ci.yml core and standalone jobs must cover complementary filters on both platforms.')
    }
}
$standaloneScript = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'test-standalone-shard.ps1') -Raw
$guiFailureUpload = [regex]::Match($guiJob,
    '(?ms)^      - name: Upload unexpected GUI conformance diagnostics\r?\n.*?(?=^      - |\z)').Value
foreach ($requiredText in @('name: gui-conformance-failures-${{ matrix.os }}',
    'path: artifacts/gui-conformance-failures/', 'if: always()', 'if-no-files-found: ignore', 'retention-days: 7')) {
    if (-not $guiFailureUpload.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Core GUI tests must retain unexpected failure diagnostics: $requiredText")
    }
}
if (-not $coreJob.Contains('./scripts/test-core-shard.ps1', [StringComparison]::Ordinal) -or
    -not $processJob.Contains('--filter "' + $corePartitions.Process + '"', [StringComparison]::Ordinal) -or
    -not $standaloneScript.Contains('$baseFilter = ''' + $standaloneFilter + '''', [StringComparison]::Ordinal)) {
    $errors.Add('Core and standalone discovery must retain their complementary category/class filters.')
}
foreach ($partition in @($buildJob, $processJob)) {
    foreach ($requiredText in @('./scripts/verify-core-test-partitions.ps1', 'timeout-minutes: 50',
        'artifacts/core-partitions/', 'retention-days: 7')) {
        if (-not $partition.Contains($requiredText, [StringComparison]::Ordinal)) {
            $errors.Add("Core partitions must retain full discovery proof and existing budgets: $requiredText")
        }
    }
}
foreach ($requiredText in @('name: Acquire pinned independent Authenticode verifier', 'id: signature-verifier',
    "if: runner.os == 'Windows'", './scripts/get-osslsigncode.ps1',
    'if (-not $verifier) { throw', '"executable=$verifier" >> $env:GITHUB_OUTPUT',
    'SHARPTS_TEST_OSSLSIGNCODE: ${{ steps.signature-verifier.outputs.executable }}',
    'trx;LogFileName=process-tests.trx', 'name: process-tests-${{ matrix.os }}')) {
    if (-not $processJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Process tests are missing an independent verifier or result artifact: $requiredText")
    }
}
if ($processJob.IndexOf('name: Acquire pinned independent Authenticode verifier', [StringComparison]::Ordinal) -gt
    $processJob.IndexOf('name: Test process integration and packaging', [StringComparison]::Ordinal)) {
    $errors.Add('Process tests must acquire their own signature verifier before execution.')
}
if ($ciGateJob -notmatch '(?m)^    needs: \[[^\r\n]*\bprocess-tests\b' -or
    $ciGateJob -notmatch '(?m)^          \$heavy = @\([^\r\n]*''process-tests''') {
    $errors.Add('Gate must require the complementary process tests on the full route.')
}
$coreProofScript = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'verify-core-test-partitions.ps1') -Raw
foreach ($requiredText in @('WaitForExit(60000)', '5000', 'New-CoreTestPartitionProof', 'core-partitions.json', '--list-tests')) {
    if (-not $coreProofScript.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Core partition discovery is missing a coverage or budget guard: $requiredText")
    }
}
foreach ($requiredText in @('shard: [0, 1, 2, 3, 4, 5, 6, 7]', 'shell: pwsh',
    './scripts/test-standalone-shard.ps1 -ShardIndex ${{ matrix.shard }} -ShardCount 8',
    '-ResultsDirectory artifacts/standalone/${{ matrix.os }}-${{ matrix.shard }}',
    'timeout-minutes: 35', 'timeout-minutes: 40', 'fail-fast: false', 'if: always()',
    'name: standalone-shard-${{ matrix.os }}-${{ matrix.shard }}',
    'path: artifacts/standalone/', 'retention-days: 7')) {
    if (-not $standaloneJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml standalone job is missing its complete shard contract: $requiredText")
    }
}
$policyJob = Get-WorkflowJob $ci 'workflow-policy' 'ci.yml'
foreach ($requiredText in @("curl --disable --fail --location --proto '=https'", $curlBudget,
    '--remove-on-error --output actionlint.tar.gz', 'sha256sum --check --strict')) {
    if (-not $policyJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml must bound and verify the actionlint download: $requiredText")
    }
}
if (-not $policyJob.Contains('./scripts/test-standalone-shard-plan.ps1', [StringComparison]::Ordinal)) {
    $errors.Add('ci.yml workflow-policy must execute the pure standalone planner regressions.')
}
if (-not $policyJob.Contains('./scripts/test-core-test-partitions.ps1', [StringComparison]::Ordinal)) {
    $errors.Add('Workflow policy must execute the pure core partition regressions.')
}
foreach ($requiredText in @('Get-TestInventory', 'New-TestCadenceProof',
    'Unrecognized standalone test identity; refusing partial coverage:',
    "[ValidateRange(1, 3600)][int]`$HangTimeoutSeconds = 120", '--blame-hang-timeout',
    "'--blame-hang-dump-type', 'mini'", 'New-StandaloneShardPlan')) {
    if (-not $standaloneScript.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Standalone runner is missing its coverage/budget contract: $requiredText")
    }
}
$standalonePlanner = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'standalone-shard-plan.ps1') -Raw
foreach ($requiredText in @('method-row-lpt-v1', 'discovered-entry', 'InventoryDigest', '24000')) {
    if (-not $standalonePlanner.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Standalone planner is missing its deterministic planning contract: $requiredText")
    }
}
foreach ($requiredText in @('benchmark-smoke, typescript-conformance,', "'typescript-conformance'")) {
    if (-not $ciGateJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml Gate must require the TypeScript job in the full route and skip it in lightweight routes: $requiredText")
    }
}
foreach ($requiredText in @('shard: [0, 1, 2, 3]', '-ShardCount 4', 'timeout-minutes: 30',
    'name: core-shard-${{ matrix.os }}-${{ matrix.shard }}', 'if-no-files-found: error')) {
    if (-not $coreJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Core shard contract missing: $requiredText")
    }
}
foreach ($jobName in @('core-tests', 'gui-tests', 'benchmark-smoke')) {
    if (-not $ciGateJob.Contains("'$jobName'", [StringComparison]::Ordinal) -or
        $ciGateJob -notmatch ('(?m)^    needs: \[[^\r\n]*\b' + $jobName + '\b')) {
        $errors.Add("Gate must require $jobName.")
    }
}
foreach ($requiredText in @("cron: '23 10 * * *'", 'workflow_dispatch:', 'ci:full',
    'scripts/get-test-coverage-scope.ps1', './scripts/test-ci-test-plans.ps1',
    '-Coverage ${{ needs.workflow-policy.outputs.deployment }}')) {
    if (-not $ci.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("CI cadence routing missing: $requiredText")
    }
}
if (-not $ciGateJob.Contains('./scripts/verify-ci-shard-results.ps1', [StringComparison]::Ordinal)) {
    $errors.Add('Gate must validate all shard execution artifacts.')
}
$discovery = Get-Content (Join-Path $PSScriptRoot 'test-inventory.ps1') -Raw
foreach ($requiredText in @('WaitForExit(60000)', '5000', 'No tests were discovered.', 'Get-InventoryDigest', 'EveryMethodOnPr')) {
    if (-not $discovery.Contains($requiredText, [StringComparison]::Ordinal)) { $errors.Add("Inventory contract missing: $requiredText") }
}
$typeScriptJob = Get-WorkflowJob $ci 'typescript-conformance' 'ci.yml'
$nativeHostJob = Get-WorkflowJob $ci 'native-aot-custom-host-smoke' 'ci.yml'
foreach ($requiredText in @('timeout-minutes: 15', 'samples/NativeInteropHost/NativeInteropHost.csproj',
    'samples/NativeInteropHost/custom-interop.ts', "grep -qx 'changed'", "grep -qx '42 42 counter'",
    "grep -qx '3'", 'NativeInteropExample.dll', 'System.Runtime.dll',
    'diff -u "$scratch/interpreted.txt" "$scratch/compiled.txt"')) {
    if (-not $nativeHostJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("The independent native host job must retain its complete workload and deadline: $requiredText")
    }
}
if ($ciGateJob -notmatch '(?m)^    needs: \[[^\r\n]*\bnative-aot-custom-host-smoke\b' -or
    -not $ciGateJob.Contains("'native-aot-custom-host-smoke'", [StringComparison]::Ordinal)) {
    $errors.Add('CI Gate must require the independent native host smoke in the full route.')
}
foreach ($requiredText in @('./scripts/test-typescript-conformance.ps1', './scripts/sync-typescript-libs.ps1', 'if: always()',
    'path: artifacts/typescript-conformance/', 'if-no-files-found: error', 'timeout-minutes: 10')) {
    if (-not $typeScriptJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml TypeScript gate is missing execution/artifact budget contract: $requiredText")
    }
}
$editorJob = Get-WorkflowJob $ci 'editor-contract' 'ci.yml'
foreach ($requiredText in @('os: [ubuntu-24.04, windows-2025]', 'timeout-minutes: 30',
    'global-json-file: global.json', 'node-version-file: .node-version',
    'cache-dependency-path: tools/formatter-interop/package-lock.json',
    'npm ci --prefix tools/formatter-interop --ignore-scripts',
    './scripts/test-editor-contract.ps1 -NoRestore -NoFormatterInstall',
    'timeout-minutes: 25', 'if: always()', 'artifacts/editor-contract/', 'retention-days: 7')) {
    if (-not $editorJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml editor contract is missing pinned execution/evidence contract: $requiredText")
    }
}
if ($ciGateJob -notmatch '(?m)^    needs: \[[^\r\n]*\beditor-contract\b' -or
    $ciGateJob -notmatch '(?m)^          \$heavy = @\([^\r\n]*''editor-contract''') {
    $errors.Add('ci.yml Gate must require editor-contract in the full route and skip it in lightweight routes.')
}
foreach ($requiredText in @('CHANGE_MODE:', "'csharp-trivia-only'", "'docs-only'", "'lightweight-validation'")) {
    if (-not $ciGateJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("ci.yml Gate is missing routed-result validation text: $requiredText")
    }
}

$ciScopeScript = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts\get-ci-change-scope.ps1') -Raw
if (-not $ciScopeScript.Replace("'", '').Replace(',', '').Contains($curlBudget)) {
    $errors.Add('The Difftastic download must use the CI tool download timeouts and retry limit.')
}
foreach ($requiredText in @(
    "difftasticVersion = '0.70.0'",
    '-TimeoutMilliseconds 150000',
    '2997d2bbe620534edbd79b0049f00ce84eef3fedb15c7822456d58e38d8b05c9',
    'b563ae76e22ce28c7080a8b628cfabf6fa86f9ee114a0f5697bc2ca26f9ce1d7',
    'Get-FileHash -LiteralPath $archivePath -Algorithm SHA256',
    '[Diagnostics.ProcessStartInfo]::new()',
    "ArgumentList.Add('--ignore-comments')",
    "ArgumentList.Add('--check-only')",
    "ArgumentList.Add('--exit-code')",
    'RedirectStandardOutput = $true',
    'RedirectStandardError = $true',
    "return New-ScopeResult 'full'"
)) {
    if (-not $ciScopeScript.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("get-ci-change-scope.ps1 is missing pinned or fail-safe routing text: $requiredText")
    }
}

$desktop = Get-Content -LiteralPath (Join-Path $workflowRoot 'desktop-gui.yml') -Raw
$macDesktopJob = Get-WorkflowJob $desktop 'macos-native' 'desktop-gui.yml'
if (-not $macDesktopJob.Contains('            artifacts/gui-conformance-failures/', [StringComparison]::Ordinal)) {
    $errors.Add('macOS desktop conformance must upload unexpected failure diagnostics before temporary-stage cleanup loses them.')
}
foreach ($requiredText in @(
    'name: Desktop GUI',
    'cancel-in-progress: ${{ github.event_name == ''pull_request'' }}',
    'scripts/get-ci-change-scope.ps1',
    'scripts/get-desktop-gui-ci-scope.ps1',
    '-ChangedPath $changeScope.BuildAffectingPaths',
    'runs-on: ubuntu-24.04',
    'retention-days: 3',
    'retention-days: 7',
    'runs-on: windows-11-vs2026-arm',
    'RUN_WINDOWS_ARM64_NATIVE:',
    'name: Gate'
)) {
    if (-not $desktop.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("desktop-gui.yml is missing routed desktop contract text: $requiredText")
    }
}
foreach ($forbiddenText in @(
    'windows-desktop-preview',
    'macos-desktop-preview',
    'self-hosted',
    'Hosted scheduler and lifecycle conformance`n        run: dotnet test tests/SharpTS.Tests'
)) {
    if ($desktop.Contains($forbiddenText, [StringComparison]::Ordinal)) {
        $errors.Add("desktop-gui.yml retains duplicated or obsolete text: $forbiddenText")
    }
}
$windowsJobStart = $desktop.IndexOf('  windows-x64:', [StringComparison]::Ordinal)
$windowsJobEnd = $desktop.IndexOf('  windows-arm64-cross-publish:', [StringComparison]::Ordinal)
$windowsJob = $desktop.Substring($windowsJobStart, $windowsJobEnd - $windowsJobStart)
if ($windowsJob -match 'FullyQualifiedName~HostedInterpreterRuntimeTests' -or
    $windowsJob -match 'dotnet test tests/gui-conformance/SharpTS\.Gui\.Conformance\.Tests') {
    $errors.Add('desktop-gui.yml duplicates Windows tests already executed by CI.')
}

$scopeScript = Join-Path $repositoryRoot 'scripts\get-desktop-gui-ci-scope.ps1'
$commonScope = & $scopeScript -ChangedPath 'src/SharpTS.Gui/runtime.ts'
$windowsScope = & $scopeScript -ChangedPath 'distribution/windows/AppxManifest.xml'
$macScope = & $scopeScript -ChangedPath 'distribution/macos/Entitlements.plist'
$irrelevantScope = & $scopeScript -ChangedPath 'docs/README.md'
if (-not $commonScope.Windows -or -not $commonScope.MacOS) { $errors.Add('Shared GUI changes must enable both desktop platforms.') }
if (-not $windowsScope.Windows -or $windowsScope.MacOS) { $errors.Add('Windows-only distribution changes must enable only Windows jobs.') }
if ($macScope.Windows -or -not $macScope.MacOS) { $errors.Add('macOS-only distribution changes must enable only macOS jobs.') }
if ($irrelevantScope.Windows -or $irrelevantScope.MacOS) { $errors.Add('Unrelated changes must skip desktop platform jobs.') }

$publish = Get-Content -LiteralPath (Join-Path $workflowRoot 'publish.yml') -Raw
foreach ($requiredText in @('./scripts/sync-gui-version.ps1 -Version','./scripts/sync-gui-version.ps1 -Check -Version','MinVerVersionOverride=$VERSION','NuGet/login@8d196754b4036150537f80ac539e15c2f1028841','user: nbn','steps.nuget_login.outputs.NUGET_API_KEY','-p:MinVerVersionOverride=${{ steps.version.outputs.VERSION }}','-p:SharpTSGuiHostLibrary=true','SharpTS.Gui.Sdk.${{ steps.version.outputs.VERSION }}.nupkg','-PackageVersion "${{ steps.version.outputs.VERSION }}"','SharpTS.Gui.Sdk.${{ needs.build.outputs.version }}.nupkg')) {
    if (-not $publish.Contains($requiredText, [StringComparison]::Ordinal)) { $errors.Add("publish.yml is missing unified GUI release contract text: $requiredText") }
}
foreach ($forbiddenText in @('SharpTSGuiSkipPack','Invoke-WebRequest','gui_package_filename','PACKAGE_FILE_NAME','sync-gui-preview-version','secrets.NUGET_API_KEY')) {
    if ($publish.Contains($forbiddenText, [StringComparison]::Ordinal)) { $errors.Add("publish.yml retains fixed or obsolete GUI publication logic: $forbiddenText") }
}

function Get-PublishJob([string] $Name) {
    $escapedName = [regex]::Escape($Name)
    $match = [regex]::Match($publish, "(?ms)^  ${escapedName}:\r?\n.*?(?=^  [A-Za-z0-9_-]+:\r?\n|\z)")
    if (-not $match.Success) {
        $errors.Add("publish.yml is missing the '$Name' job.")
        return ''
    }
    return $match.Value
}

$publishNuGetJob = Get-PublishJob 'publish-nuget'
$verifyNuGetJob = Get-PublishJob 'verify-nuget'
$releaseJob = Get-PublishJob 'release'
$publishBuildJob = Get-PublishJob 'build'
$publishStandaloneJob = Get-PublishJob 'standalone'
$releaseTestArguments = '--no-build --configuration Release --verbosity normal --filter "' + $coreFilter + '"'
$releaseCoreStep = [regex]::Match($publishBuildJob, '(?ms)^      - name: Test core\r?\n.*?(?=^      - |\z)').Value
$releaseGuiStep = [regex]::Match($publishBuildJob, '(?ms)^      - name: Test GUI conformance\r?\n.*?(?=^      - |\z)').Value
foreach ($test in @(
    @{ Step = $releaseCoreStep; Project = 'tests/SharpTS.Tests/SharpTS.Tests.csproj'; Arguments = $releaseTestArguments + ' --blame-hang-timeout 120s --blame-hang-dump-type mini'; Minutes = 30 },
    @{ Step = $releaseGuiStep; Project = 'tests/gui-conformance/SharpTS.Gui.Conformance.Tests/SharpTS.Gui.Conformance.Tests.csproj'; Arguments = $releaseTestArguments; Minutes = 10 }
)) {
    $command = '        run: dotnet test ' + $test.Project + ' ' + $test.Arguments
    if ($test.Step -notmatch ('(?m)^' + [regex]::Escape($command) + '\r?$') -or
        $test.Step -notmatch ('(?m)^        timeout-minutes: ' + $test.Minutes + '\r?$') -or
        $test.Step -match '(?m)^        if:') {
        $errors.Add("Publish must run the complete bounded '$($test.Project)' cohort with its unchanged filter and watchdog policy.")
    }
}
if ($publishBuildJob.IndexOf('name: Test core', [StringComparison]::Ordinal) -ge
    $publishBuildJob.IndexOf('name: Test GUI conformance', [StringComparison]::Ordinal)) {
    $errors.Add('Publish must finish core validation before starting GUI conformance.')
}
# Discover the solution's actual test projects so splitting the invocations
# cannot silently drop an existing or newly added solution test cohort.
$solution = Get-Content -LiteralPath (Join-Path $repositoryRoot 'SharpTS.sln') -Raw
$solutionTestProjects = @(
    foreach ($project in [regex]::Matches($solution, '(?m)^Project\([^\r\n]+ = "[^"]+", "(?<path>[^"]+\.csproj)"')) {
        $projectPath = $project.Groups['path'].Value.Replace('\', '/')
        [xml]$projectXml = Get-Content -LiteralPath (Join-Path $repositoryRoot $projectPath) -Raw
        if ($projectXml.SelectNodes("//*[local-name()='IsTestProject' and translate(normalize-space(.), 'TRUE', 'true')='true']").Count -gt 0 -or
            $projectXml.SelectNodes("//*[local-name()='PackageReference' and @Include='Microsoft.NET.Test.Sdk']").Count -gt 0) {
            $projectPath
        }
    }
)
$releaseTestProjects = @([regex]::Matches($publishBuildJob, '(?m)^        run: dotnet test (?<path>\S+\.csproj) ').ForEach({ $_.Groups['path'].Value }))
if ($releaseTestProjects.Count -ne $solutionTestProjects.Count -or
    @(Compare-Object ($solutionTestProjects | Sort-Object) ($releaseTestProjects | Sort-Object)).Count -gt 0 -or
    [regex]::Matches($publishBuildJob, '(?m)^        run: dotnet test ').Count -ne $releaseTestProjects.Count) {
    $errors.Add('Publish must explicitly run every solution test project exactly once, without an implicit overlapping solution invocation.')
}
if (-not $publishBuildJob.Contains($coreFilter, [StringComparison]::Ordinal) -or
    -not $standaloneScript.Contains('$baseFilter = ''' + $standaloneFilter + '''', [StringComparison]::Ordinal)) {
    $errors.Add('Publish core and standalone discovery must retain the complete complementary CI partitions.')
}
foreach ($requiredText in @('timeout-minutes: 50', '--blame-hang-timeout 120s', '--blame-hang-dump-type mini')) {
    if (-not $publishBuildJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Publish build must retain its bounded core budget and per-test hang guard: $requiredText")
    }
}
foreach ($requiredText in @('runs-on: ubuntu-24.04', 'shard: [0, 1, 2, 3, 4, 5, 6, 7]', 'shell: pwsh',
    './scripts/test-standalone-shard.ps1 -ShardIndex ${{ matrix.shard }} -ShardCount 8',
    '-ResultsDirectory artifacts/release-standalone/${{ matrix.shard }}',
    'timeout-minutes: 35', 'timeout-minutes: 40', 'fail-fast: false', 'if: always()',
    'name: release-standalone-${{ matrix.shard }}', 'path: artifacts/release-standalone/', 'retention-days: 7')) {
    if (-not $publishStandaloneJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Publish standalone job is missing its complete shard contract: $requiredText")
    }
}
foreach ($requiredText in @('./scripts/test-smoke-process.ps1', './scripts/test-debug-adapter-package.ps1',
    '-PackagePath "./nupkg/SharpTS.DebugAdapter.${{ steps.version.outputs.VERSION }}.nupkg"')) {
    if (-not $publishBuildJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Publish build must smoke-test the exact debug adapter release candidate: $requiredText")
    }
}
$adapterSmokePosition = $publishBuildJob.IndexOf('./scripts/test-debug-adapter-package.ps1', [StringComparison]::Ordinal)
foreach ($boundary in @('Validate NuGet package artifacts', 'Preflight NuGet package IDs and artifacts', 'Upload package artifacts')) {
    if ($adapterSmokePosition -lt 0 -or $adapterSmokePosition -gt $publishBuildJob.IndexOf($boundary, [StringComparison]::Ordinal)) {
        $errors.Add("The exact debug adapter package must pass protocol smoke before $boundary.")
    }
}

$artifactValidationStep = [regex]::Match($publishBuildJob, '(?ms)^      - name: Validate NuGet package artifacts\r?\n.*?(?=^      - |\z)').Value
if (-not $artifactValidationStep.Contains('-Action ValidateArtifacts', [StringComparison]::Ordinal) -or
    $artifactValidationStep -match '(?m)^        if:') {
    $errors.Add('Every Publish build must validate local package artifacts without a conditional guard.')
}
$registrationStep = [regex]::Match($publishBuildJob, '(?ms)^      - name: Preflight NuGet package IDs and artifacts\r?\n.*?(?=^      - |\z)').Value
if (-not $registrationStep.Contains("if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')", [StringComparison]::Ordinal) -or
    -not $registrationStep.Contains('-Action Preflight', [StringComparison]::Ordinal)) {
    $errors.Add('Tagged Publish builds must retain full NuGet registration preflight; dispatches must reach binary validation without it.')
}
$dryRunSummaryStep = [regex]::Match($publishBuildJob, '(?ms)^      - name: Summarize dry-run validation boundary\r?\n.*?(?=^      - |\z)').Value
foreach ($requiredText in @("if: github.event_name == 'workflow_dispatch'", 'GITHUB_STEP_SUMMARY',
    'NuGet registration and publication credentials were not validated', 'does not establish publication readiness')) {
    if (-not $dryRunSummaryStep.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("Publish dry runs must disclose their validation boundary: $requiredText")
    }
}

foreach ($requiredText in @(
    'needs: [build, standalone, binaries, native-binaries]',
    "if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')",
    'contents: read',
    'id-token: write',
    'timeout-minutes: 15',
    'environment: nuget-release',
    'name: nupkg',
    '-Action Publish'
)) {
    if (-not $publishNuGetJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("publish-nuget is missing publication boundary text: $requiredText")
    }
}
foreach ($forbiddenText in @("pattern: 'managed-*'", "pattern: 'native-*'", 'contents: write')) {
    if ($publishNuGetJob.Contains($forbiddenText, [StringComparison]::Ordinal)) {
        $errors.Add("publish-nuget must download only packages and retain only publication permissions: $forbiddenText")
    }
}

foreach ($requiredText in @(
    'needs: publish-nuget',
    'contents: read',
    'timeout-minutes: 75',
    'dotnet tool restore',
    'name: nupkg',
    'dotnet wait-for-package --directory ./nupkg --timeout 01:00:00',
    'if ($LASTEXITCODE -ne 0)'
)) {
    if (-not $verifyNuGetJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("verify-nuget is missing availability gate text: $requiredText")
    }
}
foreach ($forbiddenText in @('id-token:', 'contents: write', 'environment:', 'secrets.', 'NUGET_API_KEY', 'NuGet/login@')) {
    if ($verifyNuGetJob.Contains($forbiddenText, [StringComparison]::Ordinal)) {
        $errors.Add("verify-nuget must remain read-only and secret-free: $forbiddenText")
    }
}

foreach ($requiredText in @(
    'needs: [build, standalone, binaries, native-binaries, verify-nuget]',
    "if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')",
    'contents: write',
    'timeout-minutes: 20',
    "pattern: 'managed-*'",
    "pattern: 'native-*'",
    'softprops/action-gh-release@76df9a0d4636bcedaa4271df5a97749b18adabf5'
)) {
    if (-not $releaseJob.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("release is missing the post-verification release contract text: $requiredText")
    }
}
foreach ($forbiddenText in @('id-token:', 'environment:', 'NUGET_API_KEY', 'NuGet/login@')) {
    if ($releaseJob.Contains($forbiddenText, [StringComparison]::Ordinal)) {
        $errors.Add("release must retain only GitHub Release permissions: $forbiddenText")
    }
}

if ([regex]::Matches($publish, '(?m)^\s+id-token:\s*write\s*$').Count -ne 1) {
    $errors.Add('publish.yml must isolate OIDC write permission to publish-nuget.')
}
if ([regex]::Matches($publish, '(?m)^\s+environment:\s*nuget-release\s*$').Count -ne 1) {
    $errors.Add('publish.yml must isolate the nuget-release environment to publish-nuget.')
}

$toolManifestPath = Join-Path $repositoryRoot '.config\dotnet-tools.json'
if (-not (Test-Path -LiteralPath $toolManifestPath -PathType Leaf)) {
    $errors.Add('The root local-tool manifest is missing.')
}
else {
    $toolManifest = Get-Content -LiteralPath $toolManifestPath -Raw | ConvertFrom-Json
    $waiter = $toolManifest.tools.'martincostello.waitfornugetpackage'
    if ($toolManifest.version -ne 1 -or -not $toolManifest.isRoot -or
        $null -eq $waiter -or $waiter.version -cne '1.4.1' -or
        $waiter.rollForward -ne $false -or
        @($waiter.commands).Count -ne 1 -or $waiter.commands[0] -cne 'dotnet-wait-for-package') {
        $errors.Add('The root tool manifest must pin MartinCostello.WaitForNuGetPackage 1.4.1 with roll-forward disabled.')
    }
}

$wingetRequiredText = @(
    "if: github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v') && needs.build.outputs.is_stable == 'true'",
    'is_stable: ${{ steps.version.outputs.IS_STABLE }}',
    'IS_STABLE=false',
    'IS_STABLE=$IS_STABLE',
    "^v[0-9]+\.[0-9]+\.[0-9]+$",
    "needs: [build, release]",
    "needs.build.outputs.is_stable == 'true' && vars.WINGET_AUTOMATION_ENABLED == 'true'",
    'environment: winget-release',
    'WINGET_CREATE_GITHUB_TOKEN: ${{ secrets.WINGET_CREATE_GITHUB_TOKEN }}',
    'SharpTS.SharpTS',
    'SharpTS.SharpTS.NativeAOT',
    'https://github.com/microsoft/winget-create/releases/download/v1.12.13.0/wingetcreate.exe',
    '24042bd37915805615e6cf969ac57c6439124c3fe85823327f5f3fb24bd9ffea',
    '--submit',
    '--no-open',
    'win-x64.zip|x64',
    'win-arm64.zip|arm64'
)
foreach ($requiredText in $wingetRequiredText) {
    if (-not $publish.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("publish.yml is missing WinGet release contract text: $requiredText")
    }
}
$wingetJob = Get-WorkflowJob $publish 'winget' 'publish.yml'
$wingetDownload = [regex]::Match($wingetJob, '(?ms)^      - name: Download pinned WinGetCreate\r?\n.*?(?=^      - |\z)').Value
foreach ($requiredText in @("curl.exe --disable --fail --location --proto '=https'", $curlBudget,
    '--remove-on-error --output $toolPath $toolUrl', 'Get-FileHash -LiteralPath $toolPath -Algorithm SHA256')) {
    if (-not $wingetDownload.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("publish.yml must bound and verify the WinGetCreate download: $requiredText")
    }
}
if ($wingetJob -match '(?m)^\s*(?:--token|-t)\s' -or
    ($wingetJob -split 'name: Submit WinGet update')[0] -match 'WINGET_CREATE_GITHUB_TOKEN') {
    $errors.Add('Only the WinGet submission step may receive the token through WINGET_CREATE_GITHUB_TOKEN.')
}
$homebrew = Get-Content -LiteralPath (Join-Path $workflowRoot 'homebrew.yml') -Raw
$homebrewValidation = Get-WorkflowJob $homebrew 'validate' 'homebrew.yml'
foreach ($requiredText in @('timeout-minutes: 12', 'Invoke-SmokeProcess', '-TimeoutMilliseconds 120000',
    "foreach (`$sku in 'sharpts', 'sharpts-native')", '-Sku Managed -RequireSigned', '-Sku Native -RequireSigned')) {
    if (-not $homebrewValidation.Contains($requiredText, [StringComparison]::Ordinal)) {
        $errors.Add("homebrew.yml must bound each archive download and validate both signatures: $requiredText")
    }
}
$releaseCommand = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts\nuget-release.ps1') -Raw
$releaseModule = Get-Content -LiteralPath (Join-Path $repositoryRoot 'scripts\NuGetRelease.psm1') -Raw
foreach ($obsoleteText in @('VerificationAttempts', 'VerificationDelaySeconds')) {
    if ($releaseCommand.Contains($obsoleteText, [StringComparison]::Ordinal) -or
        $releaseModule.Contains($obsoleteText, [StringComparison]::Ordinal)) {
        $errors.Add("NuGet publication retains the old 30x20-second polling contract: $obsoleteText")
    }
}

if ($errors.Count -gt 0) {
    throw "GitHub workflow policy failed:`n - $($errors -join "`n - ")"
}

& (Join-Path $PSScriptRoot 'test-native-guest-corpus-contract.ps1')
& (Join-Path $PSScriptRoot 'test-release-dispatch.ps1')
Write-Host "Validated $($workflowFiles.Count) workflows: immutable actions, least-privilege declarations, fixed runners, and pinned toolchains."
