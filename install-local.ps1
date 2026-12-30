param(
    [Parameter(Mandatory = $true)]
    [string]$CandidatePath,
    [switch]$StartMonitoring
)

$ErrorActionPreference = 'Stop'
$applicationRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$source = [IO.Path]::GetFullPath((Resolve-Path -LiteralPath $CandidatePath).Path)
$target = Join-Path $applicationRoot 'CodexIdleHibernate.exe'
if ([IO.Path]::GetFileName($source) -ne 'CodexIdleHibernate.exe' -or $source -eq $target) {
    throw 'Pass a separate verified CodexIdleHibernate.exe candidate.'
}
$candidateHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
$candidateVersion = (Get-Item -LiteralPath $source).VersionInfo.FileVersion
if ($candidateVersion -notmatch '^\d+\.\d+\.\d+\.0$') { throw 'Candidate executable version is invalid.' }

# Stop and close only an app instance that is using this stable local path.
$running = @(Get-Process -Name CodexIdleHibernate -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -and [IO.Path]::GetFullPath($_.Path) -eq $target })
foreach ($process in $running) {
    $id = $process.Id
    $started = $process.StartTime
    $request = Start-Process -FilePath $source -ArgumentList '--stop' -WorkingDirectory (Split-Path -Parent $source) -WindowStyle Hidden -PassThru
    if (-not $request.WaitForExit(5000) -or $request.ExitCode -ne 0) { throw "Could not stop monitor PID $id." }
    $current = Get-Process -Id $id -ErrorAction Stop
    if ([IO.Path]::GetFullPath($current.Path) -ne $target -or $current.StartTime -ne $started) {
        throw "Monitor PID $id changed identity during update; it was left untouched."
    }
    Stop-Process -Id $id -Force
    $stopped = $false
    for ($attempt = 0; $attempt -lt 50; $attempt++) {
        if (-not (Get-Process -Id $id -ErrorAction SilentlyContinue)) { $stopped = $true; break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $stopped) { throw "Monitor PID $id did not exit." }
}

$temporary = Join-Path $applicationRoot 'CodexIdleHibernate.installing.exe'
if (Test-Path -LiteralPath $temporary) { throw 'A previous interrupted install needs review.' }
Copy-Item -LiteralPath $source -Destination $temporary
if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ne $candidateHash) {
    Remove-Item -LiteralPath $temporary
    throw 'Candidate copy hash mismatch.'
}
if (Test-Path -LiteralPath $target) {
    $backupRoot = Join-Path $applicationRoot 'build\local-backups'
    New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
    $previousVersion = (Get-Item -LiteralPath $target).VersionInfo.FileVersion
    $backup = Join-Path $backupRoot ('CodexIdleHibernate-' + $previousVersion + '-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss') + '.exe')
    [IO.File]::Replace($temporary, $target, $backup, $true)
} else {
    [IO.File]::Move($temporary, $target)
    $backup = $null
}
if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $candidateHash) {
    throw 'Installed executable hash mismatch.'
}

$programs = [Environment]::GetFolderPath([Environment+SpecialFolder]::Programs)
$shortcut = Join-Path $programs 'CodexIdleHibernate.lnk'
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($shortcut)
$link.TargetPath = $target
$link.Arguments = ''
$link.WorkingDirectory = $applicationRoot
$link.Description = 'Codex and T3 Code idle monitor'
$link.Save()

$result = [ordered]@{
    version = $candidateVersion
    executable = $target
    startMenuShortcut = $shortcut
    shortcutTarget = $link.TargetPath
    sha256 = $candidateHash
    previousExeBackup = $backup
}
if ($StartMonitoring) {
    $log = Join-Path $applicationRoot ('logs\' + [DateTime]::Now.ToString('yyyy-MM-dd') + '.jsonl')
    $launchAt = [DateTimeOffset]::Now
    $launch = Start-Process -FilePath $target -ArgumentList '--arm' -WorkingDirectory $applicationRoot -WindowStyle Normal -PassThru
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $ready = $false
    while ($timer.Elapsed.TotalSeconds -lt 30) {
        if (Test-Path -LiteralPath $log) {
            $events = Get-Content -LiteralPath $log -Encoding UTF8 -Tail 30 |
                ForEach-Object { try { ConvertFrom-Json $_ } catch {} } |
                Where-Object { [DateTimeOffset]::Parse($_.time) -ge $launchAt }
            $armed = $events | Where-Object { $_.eventName -eq 'armed' -and $_.detail.dryRun -eq $false } | Select-Object -First 1
            $snapshot = $events | Where-Object { $_.eventName -eq 'snapshot' } | Select-Object -Last 1
            if ($armed -and $snapshot) { $ready = $true; break }
            $failure = $events | Where-Object { $_.eventName -eq 'error' } | Select-Object -Last 1
            if ($failure) { throw ('Installed monitor failed its first check: ' + $failure.detail.message) }
        }
        Start-Sleep -Milliseconds 250
    }
    if (-not $ready) { throw 'Installed monitor did not confirm an armed snapshot within 30 seconds.' }
    $appProcess = Get-Process -Name CodexIdleHibernate -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and [IO.Path]::GetFullPath($_.Path) -eq $target -and $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1
    if (-not $appProcess -or -not $appProcess.Responding) { throw 'Installed monitor window did not respond.' }
    $result.processId = $appProcess.Id
    $result.window = $appProcess.MainWindowTitle
    $result.monitoring = $true
    $result.dryRun = $armed.detail.dryRun
    $result.firstSnapshot = $snapshot.detail.message
    $result.log = $log
}
$result | ConvertTo-Json -Depth 5
