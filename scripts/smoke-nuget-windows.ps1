param([Parameter(Mandatory=$true)][string]$Packages,
      [Parameter(Mandatory=$true)][string]$Version)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$packagesPath = (Resolve-Path $Packages).Path
python "$root/scripts/verify-nuget-package.py" $packagesPath $Version --release
foreach ($name in @('PGINLINE_NATIVE_PATH','PGINLINE_RUNTIME_PATH','PGINLINE_EXPERIMENTAL_WINDOWS')) {
    Remove-Item "Env:$name" -ErrorAction SilentlyContinue
}
$env:PGINLINE_EXPECT_PACKAGED = '1'
$fixture = Join-Path $env:RUNNER_TEMP ('pginline-win-consumer-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
$project = Join-Path $fixture 'consumer'
New-Item -ItemType Directory -Path $project | Out-Null
$env:NUGET_PACKAGES = Join-Path $fixture 'nuget-cache'
$env:DOTNET_CLI_HOME = Join-Path $fixture 'dotnet-home'
$env:DOTNET_NOLOGO = 'true'
$escaped = [System.Security.SecurityElement]::Escape($packagesPath)
@"
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="$escaped" />
    <add key="sdk" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="PgInline" /></packageSource>
    <packageSource key="sdk">
      <package pattern="Microsoft.NETCore.App.Runtime.*" />
      <package pattern="Microsoft.AspNetCore.App.Runtime.*" />
      <package pattern="Microsoft.NETCore.App.Host.*" />
      <package pattern="Microsoft.NETCore.App.Ref" />
      <package pattern="Microsoft.AspNetCore.App.Ref" />
      <package pattern="Microsoft.WindowsDesktop.App.Ref" />
      <package pattern="Microsoft.WindowsDesktop.App.Runtime.win-x64" />
      <package pattern="Microsoft.DotNet.ILCompiler" />
      <package pattern="runtime.win-x64.Microsoft.DotNet.ILCompiler" />
      <package pattern="Microsoft.NET.ILLink.Tasks" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -Encoding utf8 (Join-Path $fixture 'NuGet.Config')
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NuGetAudit>false</NuGetAudit>
    <IsAotCompatible>true</IsAotCompatible>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="PgInline" Version="[$Version]" /></ItemGroup>
</Project>
"@ | Set-Content -Encoding utf8 (Join-Path $project 'Consumer.csproj')
Copy-Item "$root/tests/PgInline.WindowsSmoke/Program.cs" $project
foreach ($file in @('ParameterSmoke.cs','BatchAndTypeSmoke.cs','LifecycleSmoke.cs','CopyVectorSmoke.cs','RegressionSmoke.cs')) {
    Copy-Item "$root/tests/PgInline.Smoke/$file" $project
}
Push-Location $project
try {
    dotnet --info | Tee-Object "$fixture/sdk.log"
    dotnet restore --configfile "$fixture/NuGet.Config" --packages $env:NUGET_PACKAGES -p:UseAppHost=false 2>&1 | Tee-Object "$fixture/restore-portable.log"
    dotnet build --no-restore -c Release -p:UseAppHost=false -o "$fixture/build"
    dotnet publish --no-restore -c Release -p:UseAppHost=false -o "$fixture/portable"
    dotnet restore --configfile "$fixture/NuGet.Config" --packages $env:NUGET_PACKAGES -r win-x64 -p:SelfContained=false -p:UseAppHost=false 2>&1 | Tee-Object "$fixture/restore-rid.log"
    dotnet publish --no-restore -c Release -r win-x64 --self-contained false -p:UseAppHost=false -o "$fixture/rid"
    dotnet restore --configfile "$fixture/NuGet.Config" --packages $env:NUGET_PACKAGES -r win-x64 -p:PublishAot=true -p:SelfContained=true 2>&1 | Tee-Object "$fixture/restore-aot.log"
    dotnet publish --no-restore -c Release -r win-x64 -p:PublishAot=true -p:SelfContained=true -p:ILLinkTreatWarningsAsErrors=true -p:IlcTreatWarningsAsErrors=true -p:TrimmerSingleWarn=false -o "$fixture/aot" 2>&1 | Tee-Object "$fixture/aot-publish.log"
    if (Select-String "$fixture/aot-publish.log" -Pattern 'warning\s+IL\d+' -Quiet) { throw 'Unexpected AOT warning' }
} finally { Pop-Location }
function Need([string]$Path) { if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing payload: $Path" } }
foreach ($kind in @('build','portable')) {
    foreach ($rid in @('linux-x64','linux-arm64','win-x64','osx-x64','osx-arm64')) {
        $native = if ($rid -eq 'win-x64') { 'pginline_native.dll' } elseif ($rid -like 'osx-*') { 'libpginline.dylib' } else { 'libpginline.so' }
        Need "$fixture/$kind/runtimes/$rid/native/$native"
        Need "$fixture/$kind/pginline-runtime/$rid/pginline-manifest.json"
    }
}
foreach ($kind in @('rid','aot')) {
    Need "$fixture/$kind/pginline_native.dll"
    Need "$fixture/$kind/pginline-runtime/win-x64/pginline-manifest.json"
    foreach ($rid in @('linux-x64','linux-arm64','osx-x64','osx-arm64')) {
        if (Test-Path "$fixture/$kind/pginline-runtime/$rid") { throw "Unrelated RID in $kind" }
    }
}
if (Test-Path "$fixture/aot/coreclr.dll") { throw 'Native AOT output contains CoreCLR' }
foreach ($kind in @('build','portable','rid','aot')) {
    if (Get-ChildItem "$fixture/$kind" -File -Recurse | Where-Object Name -in @('postgres.exe','initdb.exe','pg_ctl.exe','postgres','initdb','pg_ctl')) {
        throw 'External database executable found'
    }
}
$work = Join-Path $fixture 'unrelated working directory'
New-Item -ItemType Directory -Path $work | Out-Null
function Run-Host([string]$Kind,[string]$Mode,[string]$Data,[string]$Label) {
    $env:PGINLINE_EXPECT_AOT = if ($Kind -eq 'aot') { '1' } else { '0' }
    $log = "$fixture/$Label.log"
    Push-Location $work
    try {
        if ($Kind -eq 'aot') {
            & "$fixture/aot/Consumer.exe" $Mode $Data 2>&1 | Tee-Object $log | Out-Host
        } else {
            dotnet "$fixture/$Kind/Consumer.dll" $Mode $Data 2>&1 | Tee-Object $log | Out-Host
        }
    } finally { Pop-Location }
    $lines = @(Get-Content $log)
    foreach ($marker in @('windows-dll-managed-regressions','windows-dll-managed-host-isolation',
        'windows-dll-shutdown','windows-dll-static-pgvector','extended-bind','active-cancel-timeout',
        'ordered-batch','binary-copy-scalar','vector-codecs-distance','vector-hnsw-ivfflat-persistence')) {
        if ($lines -notcontains "PASS: $marker") { throw "Missing $marker in $Label" }
    }
    $expected = if ($Mode -eq 'read') { 'windows-dll-persisted-reopen' } else { 'windows-dll-in-process-bootstrap' }
    if ($lines -notcontains "PASS: $expected") { throw "Missing $expected" }
    $ids = @($lines | Where-Object { $_ -match '^SYSTEM_ID=\d+$' })
    if ($ids.Count -ne 1) { throw "Missing unique system identity in $Label" }
    return $ids[0]
}
# Tee outputs must go to the host (not contaminate returned identity).
# Send SQL logs to host through Out-Host in Run-Host.
$first = Join-Path $fixture 'данные-東京'
$second = Join-Path $fixture 'second cluster'
$a = Run-Host 'build' 'write' $first 'jit-write'
$b = Run-Host 'aot' 'read' $first 'aot-reopen'
New-Item -ItemType Directory -Path $second | Out-Null
$c = Run-Host 'aot' 'write-empty' $second 'aot-write'
$d = Run-Host 'rid' 'read' $second 'rid-reopen'
$e = Run-Host 'portable' 'read' $first 'portable-reopen'
if ($a -ne $b -or $c -ne $d -or $e -ne $a -or $a -eq $c) {
    throw 'Installed package cluster identities or persistence mismatch'
}
python "$root/scripts/smoke-installed-parity.py" $fixture win-x64 jit -- dotnet "$fixture/rid/Consumer.dll"
python "$root/scripts/smoke-installed-parity.py" $fixture win-x64 native-aot -- "$fixture/aot/Consumer.exe"
Write-Host 'PASS: installed-win-x64-jit-aot'
