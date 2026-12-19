[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [Parameter(Mandatory)][string]$NotesPath,
    [string]$Directory = "artifacts/ubuntu/$Version"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Validate the complete handoff before adding any text to the release body.
$name = "pact-mission-control-$Version-ubuntu-x64"
$files = @("$name.deb", "$name.tar.gz", "$name.md")
$manifest = 'SHA256SUMS-ubuntu.txt'
$actual = @(Get-ChildItem -LiteralPath $Directory -Force | ForEach-Object Name)
if (Compare-Object -ReferenceObject ($files + $manifest) -DifferenceObject $actual -CaseSensitive) {
    throw 'Missing or unexpected Ubuntu release files.'
}
$checksums = foreach ($file in $files) {
    $path = Join-Path $Directory $file
    if ((Get-Item -LiteralPath $path).Length -eq 0) {
        throw "Empty Ubuntu asset: $file"
    }
    $digest = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    "$digest *$file"
}
if ([IO.File]::ReadAllText((Join-Path $Directory $manifest)) -cne ($checksums -join "`n") + "`n") {
    throw 'Ubuntu release checksums do not match the downloaded files.'
}
$notes = [IO.File]::ReadAllText((Join-Path $Directory "$name.md"))
if (-not $notes.StartsWith("## Ubuntu x64 preview $Version`n", [StringComparison]::Ordinal)) {
    throw 'Unexpected Ubuntu release notes version.'
}
$body = [IO.File]::ReadAllText($NotesPath).TrimEnd()
[IO.File]::WriteAllText($NotesPath, "$body`n`n$notes", [Text.UTF8Encoding]::new($false))
