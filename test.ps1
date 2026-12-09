param([switch]$IncludeRecycle)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot 'dist\DiskSpaceObserver.exe'
$logs = Join-Path $PSScriptRoot 'artifacts'
New-Item -ItemType Directory -Path $logs -Force | Out-Null
$tests = @('self', 'incremental', 'rest')
if ($IncludeRecycle) { $tests += 'recycle' }
foreach ($test in $tests) {
    $logName = "$test-test.txt"
    $process = Start-Process -FilePath $exe -WorkingDirectory $logs -ArgumentList "--$test-test $logName" -WindowStyle Hidden -PassThru -Wait
    $log = Join-Path $logs $logName
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log }
    if ($process.ExitCode -ne 0) { throw "$test failed with exit code $($process.ExitCode)." }
}
Write-Output 'All requested tests passed.'
