Set-StrictMode -Version Latest

# Mirror the two-second cleanup budget in tests/Shared/TestDirectory.cs.
# Callers decide whether a retained directory fails the run or is diagnostic.
function Remove-TestRunDirectory {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LiteralPath,
        [Parameter(Mandatory)][string]$ExpectedParent,
        [Parameter(Mandatory)][string]$NamePattern
    )

    $absolute = [IO.Path]::GetFullPath($LiteralPath)
    $parent = [IO.Path]::GetFullPath($ExpectedParent)
    $name = [IO.Path]::GetFileName($absolute)
    $comparison = if ([IO.Path]::DirectorySeparatorChar -eq '\') {
        [StringComparison]::OrdinalIgnoreCase
    } else { [StringComparison]::Ordinal }
    if (-not $name -or $name -cnotmatch $NamePattern -or
        -not $absolute.Equals([IO.Path]::Combine($parent, $name), $comparison)) {
        throw "Refusing to remove unexpected test directory '$absolute'."
    }

    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (Test-Path -LiteralPath $absolute -ErrorAction Stop) {
        try {
            $directory = Get-Item -LiteralPath $absolute -Force -ErrorAction Stop
            if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                ($directory.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Refusing to remove a file or follow a directory link at '$absolute'."
            }
            Remove-Item -LiteralPath $absolute -Recurse -Force -ErrorAction Stop
            return
        }
        catch [IO.IOException], [UnauthorizedAccessException] {
            if ($clock.ElapsedMilliseconds -ge 2000) {
                throw "Cleanup retained '$absolute' after $($clock.ElapsedMilliseconds) ms. $($_.Exception.Message)"
            }
            Start-Sleep -Milliseconds 50
        }
    }
}

Export-ModuleMember -Function Remove-TestRunDirectory
