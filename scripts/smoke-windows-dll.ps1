param([Parameter(Mandatory=$true)][string]$Build)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$build = (Resolve-Path $Build).Path
$env:PGINLINE_EXPERIMENTAL_WINDOWS = '1'
$env:PGINLINE_NATIVE_PATH = Join-Path $build 'development/native/pginline_native.dll'
$env:PGINLINE_RUNTIME_PATH = Join-Path $build 'development/runtime'
$project = Join-Path $root 'tests/PgInline.WindowsSmoke/PgInline.WindowsSmoke.csproj'
$fixture = Join-Path $build 'managed'
New-Item -ItemType Directory -Path $fixture | Out-Null
# Ordinary SDK build and a native executable both reference the exact DLL.
dotnet build $project -c Release -p:PgInlineExperimentalWindows=true -o "$fixture/jit"
dotnet publish $project -c Release -r win-x64 -p:PgInlineExperimentalWindows=true -p:PublishAot=true `
    -p:ILLinkTreatWarningsAsErrors=true -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false `
    -o "$fixture/aot" 2>&1 | Tee-Object -FilePath "$build/managed-aot-publish.log"
if (Select-String -Path "$build/managed-aot-publish.log" -Pattern 'warning\s+IL\d+' -Quiet) {
    throw 'AOT/trimming warning is not permitted'
}
if (Test-Path "$fixture/aot/coreclr.dll") { throw 'Unexpected CoreCLR in Native AOT output' }
function Run-Host([string]$Mode,[string]$Kind,[string]$Data,[string]$Label) {
    $env:PGINLINE_EXPECT_AOT = if ($Kind -eq 'aot') { '1' } else { '0' }
    $hostDir = Join-Path $fixture "host-$Label"
    New-Item -ItemType Directory -Path $hostDir | Out-Null
    Push-Location $hostDir
    try {
        if ($Kind -eq 'aot') {
            & "$fixture/aot/PgInline.WindowsSmoke.exe" $Mode $Data 2>&1 | Tee-Object -FilePath "$build/managed-$Label.log"
        } else {
            dotnet "$fixture/jit/PgInline.WindowsSmoke.dll" $Mode $Data 2>&1 | Tee-Object -FilePath "$build/managed-$Label.log"
        }
    } catch {
        # Do not turn a native crash into a passing smoke test. Preserve
        # Windows' faulting module and offset, if WER already recorded it,
        # alongside the link map and vector phase markers.
        try {
            Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000; StartTime=(Get-Date).AddMinutes(-5)} -MaxEvents 10 |
                Format-List TimeCreated, Message | Out-String |
                Tee-Object -FilePath "$build/managed-$Label-faults.log" | Write-Host
        } catch { Write-Host "No Windows Application Error entry available: $_" }
        throw
    } finally { Pop-Location }
    $lines = Get-Content "$build/managed-$Label.log"
    if ($Mode -eq 'bad-startup') {
        if ($lines -notcontains 'PASS: windows-dll-startup-error-contained') { throw 'Missing startup failure evidence' }
    } else {
        foreach ($marker in @('windows-dll-managed-regressions','windows-dll-managed-host-isolation',
            'windows-dll-shutdown','extended-bind','active-cancel-timeout','ordered-batch','binary-copy-scalar',
            'windows-dll-static-pgvector','vector-codecs-distance','vector-hnsw-ivfflat-persistence','extension-discovery')) {
            if ($lines -notcontains "PASS: $marker") { throw "Missing $marker evidence" }
        }
        $expected = if ($Mode -eq 'read') { 'windows-dll-persisted-reopen' } else { 'windows-dll-in-process-bootstrap' }
        if ($lines -notcontains "PASS: $expected") { throw "Missing $expected evidence" }
    }
}
$first = Join-Path $fixture 'data A'
$second = Join-Path $fixture 'data B'
Run-Host 'write' 'jit' $first 'jit-write'
Run-Host 'read' 'aot' $first 'aot-reopen'
New-Item -ItemType Directory -Path $second | Out-Null
Run-Host 'write-empty' 'aot' $second 'aot-write'
Run-Host 'read' 'jit' $second 'jit-reopen'
function System-Id([string]$Label) {
    $ids = @(Get-Content "$build/managed-$Label.log" | Where-Object { $_ -match '^SYSTEM_ID=\d+$' })
    if ($ids.Count -ne 1) { throw "Missing system identity for $Label" }
    return $ids[0]
}
if ((System-Id 'jit-write') -ne (System-Id 'aot-reopen') -or
    (System-Id 'aot-write') -ne (System-Id 'jit-reopen') -or
    (System-Id 'jit-write') -eq (System-Id 'aot-write')) {
    throw 'Windows cluster identity/persistence mismatch'
}
# Copy the exact manifest-bound runtime and DLL to Unicode paths that
# exceed legacy MAX_PATH. Use .NET filesystem APIs for setup and cleanup,
# not codepage-dependent shell copying. Keep the original ASCII cases.
$originalNative = $env:PGINLINE_NATIVE_PATH
$originalRuntime = $env:PGINLINE_RUNTIME_PATH
$longRoot = $fixture
for ($i=0; $longRoot.Length -lt 285; $i++) {
    $longRoot = Join-Path $longRoot ("каталог-東京-$i-" + ('x' * 28))
}
[System.IO.Directory]::CreateDirectory($longRoot) | Out-Null
function Copy-Tree([string]$Source,[string]$Destination) {
    [System.IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($dir in [System.IO.Directory]::EnumerateDirectories($Source,'*',[System.IO.SearchOption]::AllDirectories)) {
        [System.IO.Directory]::CreateDirectory([System.IO.Path]::Combine($Destination,[System.IO.Path]::GetRelativePath($Source,$dir))) | Out-Null
    }
    foreach ($file in [System.IO.Directory]::EnumerateFiles($Source,'*',[System.IO.SearchOption]::AllDirectories)) {
        [System.IO.File]::Copy($file,[System.IO.Path]::Combine($Destination,[System.IO.Path]::GetRelativePath($Source,$file)))
    }
}
$unicodeRuntime = Join-Path $longRoot 'ресурсы-日本語'
$unicodeNative = Join-Path $longRoot 'движок-東京'
$unicodeData = Join-Path $longRoot 'база-данных-東京'
Copy-Tree $originalRuntime $unicodeRuntime
[System.IO.Directory]::CreateDirectory($unicodeNative) | Out-Null
[System.IO.File]::Copy($originalNative,(Join-Path $unicodeNative 'pginline_native.dll'))
$env:PGINLINE_NATIVE_PATH = Join-Path $unicodeNative 'pginline_native.dll'
$env:PGINLINE_RUNTIME_PATH = $unicodeRuntime
try {
    Run-Host 'write' 'jit' $unicodeData 'unicode-long-jit'
    Run-Host 'read' 'aot' $unicodeData 'unicode-long-aot'
    foreach ($label in @('unicode-long-jit','unicode-long-aot')) {
        $lines = Get-Content "$build/managed-$label.log"
        foreach ($marker in @('windows-dll-unicode-paths','windows-dll-long-paths')) {
            if ($lines -notcontains "PASS: $marker") { throw "Missing $marker in $label" }
        }
    }
    if ((System-Id 'unicode-long-jit') -ne (System-Id 'unicode-long-aot')) {
        throw 'Unicode long-path cluster identity mismatch'
    }
} finally {
    $env:PGINLINE_NATIVE_PATH = $originalNative
    $env:PGINLINE_RUNTIME_PATH = $originalRuntime
}
$bad = Join-Path $fixture 'bad-startup'
Copy-Item $first $bad -Recurse
Add-Content (Join-Path $bad 'postgresql.conf') 'pginline_invalid_config_setting = 1'
Run-Host 'bad-startup' 'jit' $bad 'bad-startup'
# Abrupt process loss: wait for a durable committed transaction and an
# uncommitted row, then terminate the exact Process object launched here.
# No external PostgreSQL server, no removal of stale postmaster.pid.
function Crash-Recovery([string]$WriterKind,[string]$ReaderKind,[string]$Label) {
    $data = Join-Path $fixture "crash-$Label"
    $hostDir = Join-Path $fixture "host-crash-$Label"
    [System.IO.Directory]::CreateDirectory($hostDir) | Out-Null
    $stdout = Join-Path $build "managed-crash-$Label-write.log"
    $stderr = Join-Path $build "managed-crash-$Label-stderr.log"
    $env:PGINLINE_EXPECT_AOT = if ($WriterKind -eq 'aot') { '1' } else { '0' }
    $info = [System.Diagnostics.ProcessStartInfo]::new()
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $hostDir
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    if ($WriterKind -eq 'aot') {
        $info.FileName = Join-Path $fixture 'aot/PgInline.WindowsSmoke.exe'
    } else {
        $info.FileName = (Get-Command dotnet -CommandType Application).Source
        $info.ArgumentList.Add((Join-Path $fixture 'jit/PgInline.WindowsSmoke.dll'))
    }
    $info.ArgumentList.Add('crash-write')
    $info.ArgumentList.Add($data)
    $child = [System.Diagnostics.Process]::Start($info)
    if ($null -eq $child) { throw 'Cannot start disposable crash host' }
    $errTask = $child.StandardError.ReadToEndAsync()
    $lines = [System.Collections.Generic.List[string]]::new()
    $identity = $null
    $announcedPid = $null
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(60)
        while ($true) {
            $read = $child.StandardOutput.ReadLineAsync()
            $left = [int][Math]::Max(1,($deadline-[DateTime]::UtcNow).TotalMilliseconds)
            if (!$read.Wait($left)) { throw 'Crash host did not reach commit marker' }
            $line = $read.GetAwaiter().GetResult()
            if ($null -eq $line) { throw 'Crash host exited before its commit marker' }
            $lines.Add($line); Write-Host $line
            if ($line -match '^CRASH_SYSTEM_ID=(\d+)$') { $identity = $Matches[1] }
            if ($line -match '^CRASH_HOST_PID=(\d+)$') { $announcedPid = [int]$Matches[1] }
            if ($line -eq 'CRASH_READY=committed-and-uncommitted') { break }
            if ([DateTime]::UtcNow -ge $deadline) { throw 'Crash host timed out' }
        }
        if ($announcedPid -ne $child.Id -or !$identity -or $child.HasExited) {
            throw 'Wrong crash host identity or missing durability marker'
        }
        $child.Kill()
        if (!$child.WaitForExit(15000)) { throw 'Crash host did not terminate' }
        if ($child.ExitCode -eq 0) { throw 'Crash host exited normally; no abrupt failure exercised' }
    } finally {
        if (!$child.HasExited) { $child.Kill(); $child.WaitForExit() }
        $lines | Set-Content -LiteralPath $stdout
        $errTask.GetAwaiter().GetResult() | Set-Content -LiteralPath $stderr
        $child.Dispose()
    }
    # Confirm the backend really left a running/unclean cluster behind,
    # not a normal close. No mutation or manual recovery of the database.
    $control = Join-Path $build "pglite-rs/native/out/install/bin/pg_controldata.exe"
    $controlLines = @(& $control $data 2>&1)
    $controlLines | Set-Content "$build/managed-crash-$Label-control.log"
    if (!($controlLines -match '^Database cluster state:\s+in production\s*$')) {
        throw 'Expected unclean PostgreSQL control state before WAL recovery'
    }
    $env:PGINLINE_EXPECT_AOT = if ($ReaderKind -eq 'aot') { '1' } else { '0' }
    $recoveryLog = Join-Path $build "managed-crash-$Label-recovery.log"
    Push-Location $hostDir
    try {
        if ($ReaderKind -eq 'aot') {
            & "$fixture/aot/PgInline.WindowsSmoke.exe" 'crash-reopen' $data 2>&1 | Tee-Object -FilePath $recoveryLog
        } else {
            dotnet "$fixture/jit/PgInline.WindowsSmoke.dll" 'crash-reopen' $data 2>&1 | Tee-Object -FilePath $recoveryLog
        }
    } finally { Pop-Location }
    $evidence = Get-Content $recoveryLog
    if ($evidence -notcontains "CRASH_SYSTEM_ID=$identity" -or
        $evidence -notcontains 'PASS: windows-dll-crash-wal-recovery') {
        throw 'WAL recovery or original cluster identity not established'
    }
}
Crash-Recovery 'jit' 'aot' 'jit-to-aot'
Crash-Recovery 'aot' 'jit' 'aot-to-jit'
Write-Output 'PASS: windows-dll-cross-runtime-crash-recovery'
Write-Output 'PASS: windows-dll-jit-aot-consumer'
