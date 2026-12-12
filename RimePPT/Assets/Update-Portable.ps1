param([Parameter(Mandatory = $true)][string]$Plan)
$ErrorActionPreference = 'Stop'
$mutex = $null
$locked = $false
$modified = [Collections.Generic.List[object]]::new()
$ready = $false
$config = Get-Content -LiteralPath $Plan -Raw -Encoding UTF8 | ConvertFrom-Json
$target = [IO.Path]::GetFullPath($config.Target).TrimEnd('\')
$payload = [IO.Path]::GetFullPath($config.Payload).TrimEnd('\')
$backup = [IO.Path]::GetFullPath($config.Backup).TrimEnd('\')
$log = [string]$config.ResultPath
function Publish-Status([string]$stage, [double]$percent, [string]$message) {
    if ($config.StatusPath) {
        try {
        $temporary = [string]$config.StatusPath + '.tmp'
        @{ Stage = $stage; Percent = $percent; Message = $message } | ConvertTo-Json | Set-Content -LiteralPath $temporary -Encoding UTF8
        Move-Item -LiteralPath $temporary -Destination $config.StatusPath -Force
        } catch { } # Diagnostics must never prevent rollback.
    }
}
function Save-History([string]$outcome, [string]$message) {
    if ($config.HistoryPath) {
        try {
        New-Item -ItemType Directory -Path (Split-Path $config.HistoryPath -Parent) -Force | Out-Null
        $historyLog = [IO.Path]::ChangeExtension([string]$config.HistoryPath, '.log')
        if (Test-Path -LiteralPath $log) { Copy-Item -LiteralPath $log -Destination $historyLog -Force }
        @{ Version = $config.NewVersion; Channel = 'GitHub portable'; Time = [DateTimeOffset]::Now.ToString('o'); Outcome = $outcome; Detail = $message; Log = $historyLog } | ConvertTo-Json | Set-Content -LiteralPath $config.HistoryPath -Encoding UTF8
        } catch { }
    }
}
function Assert-PlainPath([string]$path) {
    $current = $path
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            if ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Update path contains a junction or symbolic link.' }
        }
        $parent = Split-Path $current -Parent
        if ($parent -eq $current) { break }
        $current = $parent
    }
}
function Get-UpdaterLayout([string]$root) {
    $layout = Join-Path $root 'Updater\layout.json'
    Assert-PlainPath $layout
    if (Test-Path -LiteralPath $layout -PathType Leaf) {
        (Get-Content -LiteralPath $layout -Raw -Encoding UTF8 | ConvertFrom-Json).files
    }
}
function Get-ObsoleteUpdaterFiles {
    $incoming = @(Get-UpdaterLayout $payload)
    if ($incoming.Count -eq 0) { return }
    $previous = @(Get-UpdaterLayout $target)
    $knownLocals = @{}
    foreach ($entry in $previous) {
        if (-not $entry.shared) { $knownLocals[$entry.path] = $entry.sha256 }
    }
    $updaterRoot = Join-Path $target 'Updater'
    $candidates = @($knownLocals.Keys) + @($incoming | Where-Object shared | ForEach-Object path)
    foreach ($relative in $candidates | Sort-Object -Unique) {
        if ([IO.Path]::IsPathRooted($relative) -or $relative.Contains(':') -or ($relative -split '[\\/]') -contains '..') { throw 'Invalid updater layout path.' }
        $installed = [IO.Path]::GetFullPath((Join-Path $updaterRoot $relative))
        if (-not $installed.StartsWith($updaterRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid updater file path.' }
        $packagePath = 'Updater\' + $relative
        if ((Test-Path -LiteralPath (Join-Path $payload $packagePath)) -or -not (Test-Path -LiteralPath $installed -PathType Leaf)) { continue }
        Assert-PlainPath $installed
        $actualHash = (Get-FileHash -LiteralPath $installed).Hash
        if ($knownLocals.ContainsKey($relative) -and $actualHash -eq $knownLocals[$relative]) { $packagePath; continue }
        # Legacy installs have no layout. Only remove copies matching their installed main runtime.
        $mainFile = Join-Path $target $relative
        Assert-PlainPath $mainFile
        if ((Test-Path -LiteralPath $mainFile -PathType Leaf) -and $actualHash -eq (Get-FileHash -LiteralPath $mainFile).Hash) { $packagePath }
    }
}
try {
    if ($target -eq [IO.Path]::GetPathRoot($target).TrimEnd('\') -or -not (Test-Path -LiteralPath (Join-Path $target 'RimePPT.exe'))) { throw 'Invalid installed application directory.' }
    Assert-PlainPath $target; Assert-PlainPath $payload; Assert-PlainPath $backup
    if ($payload.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase) -or $backup.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Update staging must be outside the application directory.' }
    $files = @(Get-ChildItem -LiteralPath $payload -File -Recurse)
    if ($files.Count -eq 0) { throw 'Empty update payload.' }
    $exe = Join-Path $payload 'RimePPT.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw 'Missing updated application.' }
    $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload 'RimePPT.dll')).Version.ToString()
    if ($version -ne $config.NewVersion) { throw 'Updated program version does not match release.' }
    Publish-Status 'waiting' -1 'Waiting for application exit.'
    if ($config.AuthorizationPath) {
        $handoffSeconds = 60
        if ($config.HandoffTimeoutSeconds) { $handoffSeconds = [Math]::Max(1, [Math]::Min(60, [int]$config.HandoffTimeoutSeconds)) }
        $deadline = [DateTime]::UtcNow.AddSeconds($handoffSeconds)
        while (-not (Test-Path -LiteralPath $config.AuthorizationPath) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (-not (Test-Path -LiteralPath $config.AuthorizationPath)) { throw 'Update handoff was not confirmed; installed files were not changed.' }
    }
    $parentProcess = Get-Process -Id $config.ParentPid -ErrorAction SilentlyContinue
    if ($parentProcess -and -not $parentProcess.WaitForExit(60000)) { throw 'Application has not exited.' }
    $mutex = New-Object Threading.Mutex($false, [string]$config.MutexName)
    try { $locked = $mutex.WaitOne(60000) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'Another application instance is running.' }
    New-Item -ItemType Directory -Path $backup -Force | Out-Null
    # Back up both replacements and obsolete updater files before changing the installation.
    $removals = @(Get-ObsoleteUpdaterFiles)
    $total = [double](($files | Measure-Object -Property Length -Sum).Sum)
    $backupTotal = 0.0
    foreach ($file in $files) {
        $existing = Join-Path $target $file.FullName.Substring($payload.Length + 1)
        if (Test-Path -LiteralPath $existing) { $backupTotal += (Get-Item -LiteralPath $existing).Length }
    }
    foreach ($relative in $removals) { $backupTotal += (Get-Item -LiteralPath (Join-Path $target $relative)).Length }
    $done = 0.0
    Publish-Status 'backup' 0 'Backing up installed files.'
    foreach ($file in $files) {
        Assert-PlainPath $file.FullName
        $relative = $file.FullName.Substring($payload.Length + 1)
        $destination = [IO.Path]::GetFullPath((Join-Path $target $relative))
        if (-not $destination.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid destination path.' }
        Assert-PlainPath $destination
        $old = Join-Path $backup $relative
        $exists = Test-Path -LiteralPath $destination
        if ($exists) {
            New-Item -ItemType Directory -Path (Split-Path $old -Parent) -Force | Out-Null
            Copy-Item -LiteralPath $destination -Destination $old -Force
        }
        if ($exists) { $done += (Get-Item -LiteralPath $old).Length }
        Publish-Status 'backup' (100 * $done / [Math]::Max(1, $backupTotal)) $relative
        $modified.Add([pscustomobject]@{ Source = $file.FullName; Target = $destination; Backup = $old; Existed = $exists })
    }
    foreach ($relative in $removals) {
        $destination = Join-Path $target $relative
        $old = Join-Path $backup $relative
        Assert-PlainPath $destination; Assert-PlainPath $old
        New-Item -ItemType Directory -Path (Split-Path $old -Parent) -Force | Out-Null
        Copy-Item -LiteralPath $destination -Destination $old -Force
        $done += (Get-Item -LiteralPath $old).Length
        Publish-Status 'backup' (100 * $done / [Math]::Max(1, $backupTotal)) $relative
        $modified.Add([pscustomobject]@{ Source = $null; Target = $destination; Backup = $old; Existed = $true })
    }
    $modified | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $backup 'restore-manifest.json') -Encoding UTF8
    $ready = $true
    $done = 0.0
    Publish-Status 'install' 0 'Installing program files.'
    foreach ($file in $modified) {
        if (-not $file.Source) { Remove-Item -LiteralPath $file.Target; continue }
        New-Item -ItemType Directory -Path (Split-Path $file.Target -Parent) -Force | Out-Null
        Publish-Status 'install' (100 * $done / [Math]::Max(1, $total)) $file.Target
        Copy-Item -LiteralPath $file.Source -Destination $file.Target -Force
        Publish-Status 'verify' (100 * $done / [Math]::Max(1, $total)) $file.Target
        if ((Get-FileHash -LiteralPath $file.Source).Hash -ne (Get-FileHash -LiteralPath $file.Target).Hash) { throw 'Installed file verification failed.' }
        $done += (Get-Item -LiteralPath $file.Source).Length
    }
    $mutex.ReleaseMutex(); $locked = $false
    # Settings reads this result immediately during startup; a failed launch
    # replaces it with the rollback result before restarting the old app.
    'Update succeeded. Backup: ' + $backup | Set-Content -LiteralPath $log -Encoding UTF8
    Publish-Status 'restart' -1 'Starting updated application.'
    $newProcess = Start-Process -FilePath (Join-Path $target 'RimePPT.exe') -ArgumentList '--settings' -WorkingDirectory $target -PassThru
    Start-Sleep -Seconds 5
    if ($newProcess.HasExited) { throw 'Updated application exited immediately.' }
    Save-History 'success' ('Backup: ' + $backup)
    Publish-Status 'success' 100 ('Backup: ' + $backup)
} catch {
    $failure = $_.Exception.Message
    Publish-Status 'rollback' -1 $failure
    if ($ready) {
        try {
            if (-not $locked) {
                try { $locked = $mutex.WaitOne(60000) } catch [Threading.AbandonedMutexException] { $locked = $true }
                if (-not $locked) { throw 'Another application instance blocks rollback.' }
            }
            foreach ($file in $modified) {
                if ($file.Existed) {
                    if (-not (Test-Path -LiteralPath $file.Target) -or (Get-FileHash -LiteralPath $file.Backup).Hash -ne (Get-FileHash -LiteralPath $file.Target).Hash) {
                        Copy-Item -LiteralPath $file.Backup -Destination $file.Target -Force
                    }
                }
                elseif (Test-Path -LiteralPath $file.Target) { Remove-Item -LiteralPath $file.Target -Force }
            }
            $failure += ' Previous files restored.'
        } catch { $failure += ' Rollback incomplete: ' + $_.Exception.Message }
    }
    $failure | Set-Content -LiteralPath $log -Encoding UTF8
    if ($locked) { $mutex.ReleaseMutex(); $locked = $false }
    $original = Get-Process -Id $config.ParentPid -ErrorAction SilentlyContinue
    if ($original) { [void]$original.WaitForExit(10000) }
    if (-not (Get-Process -Id $config.ParentPid -ErrorAction SilentlyContinue)) {
        Start-Process -FilePath (Join-Path $target 'RimePPT.exe') -ArgumentList '--settings' -WorkingDirectory $target
    }
    Save-History 'error' $failure
    Publish-Status 'error' 0 $failure
    exit 1
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
}
