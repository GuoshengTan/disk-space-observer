$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot 'dist'
$exe = Join-Path $output 'DiskSpaceObserver.exe'
$archive = Join-Path $output 'DiskSpaceObserver-v6.0.0-win-x64.zip'
if (!(Test-Path -LiteralPath $exe)) { throw 'Run build.ps1 first.' }
Compress-Archive -LiteralPath $exe,(Join-Path $PSScriptRoot 'README.md'),(Join-Path $PSScriptRoot 'CHANGELOG.md') -DestinationPath $archive -Force
$checksums = foreach ($path in @($exe, $archive)) {
    $hash = Get-FileHash -LiteralPath $path -Algorithm SHA256
    $hash.Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($path)
}
$checksums | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ASCII
Write-Output "Packaged: $archive"
