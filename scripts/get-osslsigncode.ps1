[CmdletBinding()]
param(
    [string]$ToolRoot = $(
        if ($env:RUNNER_TEMP) { Join-Path $env:RUNNER_TEMP 'sharpts-signature-verifier' }
        else { Join-Path ([IO.Path]::GetTempPath()) 'sharpts-signature-verifier' }
    ),
    [string]$ArchivePath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne 'X64') {
    throw 'The pinned independent Authenticode verifier requires Windows x64.'
}

$version = '2.16'
$uri = 'https://github.com/mtrojnar/osslsigncode/releases/download/2.16/osslsigncode-2.16-windows-amd64.zip'
$sha256 = '125903750deb7b633c57a81fe3c6ae945a271c30e382b9413a2af4e4d6248ee3'
$installRoot = Join-Path ([IO.Path]::GetFullPath($ToolRoot)) ("osslsigncode-$version-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $installRoot | Out-Null

if ($ArchivePath) {
    $archivePath = (Resolve-Path -LiteralPath $ArchivePath).Path
}
else {
    $archivePath = Join-Path $installRoot 'osslsigncode.zip'
    Write-Host "Downloading independent signature verifier osslsigncode $version."
    # Retry transient failures only. Bound each transfer and leave time in the
    # three-minute CI step for the final transfer, checksum and extraction.
    curl.exe --disable --fail --location --proto '=https' --no-progress-meter `
        --connect-timeout 10 --max-time 40 --retry 2 --retry-max-time 100 `
        --remove-on-error --output $archivePath $uri
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to download osslsigncode $version (curl exit code $LASTEXITCODE)."
    }
}

$actualHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualHash -cne $sha256) {
    throw "osslsigncode archive checksum mismatch. Expected $sha256, got $actualHash."
}

# Extract fresh after every checksum check; never trust an existing executable cache.
$payload = Join-Path $installRoot 'payload'
Expand-Archive -LiteralPath $archivePath -DestinationPath $payload
$executablePath = "osslsigncode-$version-windows-amd64/osslsigncode.exe"
$executable = Join-Path $payload $executablePath
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "The verified osslsigncode archive did not contain $executablePath."
}
$versionOutput = & $executable --version 2>&1 | Out-String
if ($LASTEXITCODE -ne 0 -or $versionOutput -notmatch "(?m)^osslsigncode $([regex]::Escape($version))(?:,|\s|$)") {
    throw "The pinned independent signature verifier did not report osslsigncode $version."
}
Write-Host "Verified osslsigncode $version archive SHA256 $sha256."
return (Resolve-Path -LiteralPath $executable).Path
