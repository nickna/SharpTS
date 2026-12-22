#Requires -Version 7.2
[CmdletBinding()]
param(
    [switch]$VerifyUpstream,
    [switch]$Update
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# This release is independent of external/typescript and the typesVersions selector.
$version = "7.1.2"
$tag = "v$version"
$commit = "715a8bf8d11b6ffac48be74167ea8caefa09e7a7"
$manifestHash = "d104ce0f7404295fae8a500d3e655f47c87ce3722c56b5949deab9f97461d155"
$repoRoot = Split-Path -Parent $PSScriptRoot
$resources = Join-Path $repoRoot "src/SharpTS/Modules/TypeScriptLibResources71"
$manifest = Join-Path $resources "SHA256SUMS"

function Get-UpstreamBundle {
    $cache = Join-Path $repoRoot "obj/typescript-$tag-source"
    $archivePath = Join-Path $repoRoot "obj/typescript-$tag-libs.zip"
    if (-not (Test-Path -LiteralPath $cache)) {
        git clone --depth=1 --single-branch --branch $tag --no-checkout https://github.com/microsoft/TypeScript.git $cache
        if ($LASTEXITCODE -ne 0) { throw "Could not fetch TypeScript $tag." }
    }

    # Read from immutable Git objects. The cache needs no worktree and local
    # checkout edits and line ending settings must not change the bundle.
    $revision = git --no-replace-objects -C $cache rev-parse --verify "refs/tags/$tag^{commit}"
    if ($LASTEXITCODE -ne 0 -or $revision -cne $commit) {
        throw "Expected TypeScript $tag at $commit, found '$revision' in $cache."
    }
    $compiler = git --no-replace-objects -C $cache show "$commit`:tsc/internal/core/version.go"
    if ($LASTEXITCODE -ne 0 -or $compiler -cnotcontains "var version = `"$version`"") {
        throw "tsc/internal/core/version.go does not declare TypeScript $version."
    }

    git --no-replace-objects -C $cache -c core.autocrlf=false archive --format=zip -o $archivePath `
        $commit LICENSE.txt NOTICE.txt tsc/internal/bundled/libs
    if ($LASTEXITCODE -ne 0) { throw "Could not archive TypeScript $tag." }

    $files = [Collections.Generic.Dictionary[string, byte[]]]::new([StringComparer]::Ordinal)
    $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        foreach ($entry in $archive.Entries) {
            if ($entry.Name.Length -eq 0) { continue }
            if ($entry.FullName -cnotin @("LICENSE.txt", "NOTICE.txt") -and
                $entry.FullName -cnotmatch '^tsc/internal/bundled/libs/lib(?:\.[a-z0-9]+)*\.d\.ts$') {
                throw "Unexpected upstream file '$($entry.FullName)'."
            }
            $stream = $entry.Open()
            $buffer = [IO.MemoryStream]::new()
            try {
                $stream.CopyTo($buffer)
                $files.Add($entry.Name, $buffer.ToArray())
            }
            finally {
                $buffer.Dispose()
                $stream.Dispose()
            }
        }
    }
    finally {
        $archive.Dispose()
    }
    return $files
}

function Get-BundleManifest($Files) {
    [string[]]$names = $Files.Keys
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $lines = @(
        "# TypeScript $tag ($commit)"
        "# SHA-256 hashes for the upstream license, notices and bundled declarations."
        foreach ($name in $names) {
            $hash = [Security.Cryptography.SHA256]::HashData($Files[$name])
            "$([Convert]::ToHexString($hash).ToLowerInvariant())  $name"
        }
    )
    return ($lines -join "`n") + "`n"
}

if ($VerifyUpstream -or $Update) {
    $upstream = Get-UpstreamBundle
    $expected = [Text.Encoding]::UTF8.GetBytes((Get-BundleManifest $upstream))
    # Pin the complete manifest so an incomplete archive cannot replace known
    # good resources, and offline verification detects coordinated file edits.
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($expected)) -ne $manifestHash) {
        throw "The TypeScript $tag upstream file set or checksums differ from the pinned release."
    }
    if ($Update) {
        [IO.Directory]::CreateDirectory($resources) | Out-Null
        foreach ($name in $upstream.Keys) {
            [IO.File]::WriteAllBytes((Join-Path $resources $name), $upstream[$name])
        }
        [IO.File]::WriteAllBytes($manifest, $expected)
    }
    Write-Host "Verified upstream TypeScript $tag ($commit), compiler version, license, notices and declarations."
}

if ((Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash -ne $manifestHash) {
    throw "SHA256SUMS differs from the TypeScript $tag release pin."
}

$names = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($line in [IO.File]::ReadAllLines($manifest)) {
    if ($line.StartsWith("#")) { continue }
    $hash, $name = $line -split '  ', 2
    $target = Join-Path $resources $name
    if (-not $names.Add($name) -or -not (Test-Path -LiteralPath $target -PathType Leaf) -or
        (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) {
        throw "Missing, duplicate or modified TypeScript $tag file '$name'."
    }
}
foreach ($file in Get-ChildItem -LiteralPath $resources -File -Force) {
    if ($file.Name -cnotin @("README.md", "SHA256SUMS") -and -not $names.Contains($file.Name)) {
        throw "Unexpected TypeScript $tag file '$($file.Name)'."
    }
}
Write-Host "Verified $($names.Count - 2) TypeScript $tag declarations, LICENSE.txt, NOTICE.txt and SHA256SUMS."
