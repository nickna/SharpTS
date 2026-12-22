#Requires -Version 7.2
[CmdletBinding()]
param(
    [switch]$Update
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$typescriptRoot = Join-Path $repoRoot "external/typescript"
if (-not (Test-Path -LiteralPath (Join-Path $typescriptRoot "tsc/internal/core/version.go") -PathType Leaf)) {
    throw "Missing TypeScript compiler version. Run 'git submodule update --init external/typescript'."
}

$entry = git -C $repoRoot ls-files --stage -- external/typescript
if ($LASTEXITCODE -ne 0 -or @($entry).Count -ne 1 -or $entry -cnotmatch '^160000 ([0-9a-f]{40}) 0\s+external/typescript$') {
    throw "Could not read the external/typescript gitlink from the index."
}
$gitlink = $Matches[1]
$head = git -C $typescriptRoot rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $head -cne $gitlink) {
    throw "Expected external/typescript at the staged revision $gitlink, found '$head'."
}
$changes = git --no-optional-locks -C $typescriptRoot status --porcelain --untracked-files=all -- `
    LICENSE.txt NOTICE.txt tsc/internal/core/version.go tsc/internal/bundled/libs
if ($LASTEXITCODE -ne 0 -or $changes) {
    throw "The TypeScript compiler version, library and license inputs must be clean."
}

# Shallow submodules may lack tag refs. The release check also verifies the
# commit ID, compiler version, complete declarations and both embedded bundles.
& (Join-Path $PSScriptRoot "sync-typescript-libs71.ps1") -FromSubmodule -Update:$Update
