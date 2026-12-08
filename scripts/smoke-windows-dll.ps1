param([Parameter(Mandatory=$true)][string]$Build)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$build = (Resolve-Path $Build).Path
$env:PGINLINE_EXPERIMENTAL_WINDOWS = '1'
$env:PGINLINE_NATIVE_PATH = Join-Path $build 'development/native/pginline.dll'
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
$bad = Join-Path $fixture 'bad-startup'
Copy-Item $first $bad -Recurse
Add-Content (Join-Path $bad 'postgresql.conf') 'pginline_invalid_config_setting = 1'
Run-Host 'bad-startup' 'jit' $bad 'bad-startup'
Write-Output 'PASS: windows-dll-jit-aot-consumer'
