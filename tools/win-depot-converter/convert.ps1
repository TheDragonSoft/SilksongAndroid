param(
    [string]$WinDir = "D:\Games\Hollow Knight - Silksong",
    [string]$LinuxDir = "D:\Projects\SilksongAndroid\Hollow Knight Silksong",
    [string]$OutDir = "D:\Games\Hollow Knight - Silksong (Android Depot)",
    [string]$UnityVersion = "6000.0.52f1",
    [string]$ContentRoot = "/data/user/0/com.jakobkhansen.silksong/files/aa",
    [string]$RoslynCsc,
    [string]$SurgeryDir
)

$ErrorActionPreference = "Stop"
$toolDir = $PSScriptRoot
$workDir = Join-Path $toolDir "bin"
New-Item -ItemType Directory -Force -Path $workDir | Out-Null

# Locate .NET 8 shared runtime
$bcl = Get-ChildItem "C:\Program Files\dotnet\shared\Microsoft.NETCore.App" | Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $bcl) { throw ".NET 8 runtime not found under C:\Program Files\dotnet\shared\Microsoft.NETCore.App" }

# Copy AssetsTools.NET, Mono.Cecil, classdata.tpk, runtimeconfig into workDir
foreach ($f in @("AssetsTools.NET.dll", "Mono.Cecil.dll", "classdata.tpk")) {
    $src = Join-Path $SurgeryDir $f
    if (-not (Test-Path $src)) { throw "Missing dependency: $src" }
    Copy-Item $src (Join-Path $workDir $f) -Force
}
Copy-Item (Join-Path $SurgeryDir "BundleSurgery.runtimeconfig.json") (Join-Path $workDir "WinDepotConverter.runtimeconfig.json") -Force

# 1. Compile SharpDX.DirectInput.dll stub against the depot's mscorlib.dll
$winMscorlib = Join-Path $WinDir "Hollow Knight Silksong_Data\Managed\mscorlib.dll"
$stubOut = Join-Path $workDir "SharpDX.DirectInput.dll"
$stubRsp = Join-Path $workDir "stub.rsp"
@(
    "-target:library",
    "-out:`"$stubOut`"",
    "-optimize+",
    "-nostdlib+",
    "-langversion:9.0",
    "-reference:`"$winMscorlib`"",
    "`"$(Join-Path $toolDir 'SharpDX.DirectInput.Stub.cs')`""
) | Set-Content -Encoding UTF8 $stubRsp

Write-Host "[build] Compiling SharpDX.DirectInput.dll stub..."
& dotnet $RoslynCsc "@$stubRsp"
if ($LASTEXITCODE -ne 0) { throw "Stub compile failed (exit $LASTEXITCODE)" }

# 2. Compile WinDepotConverter.dll
$refs = @(Get-ChildItem "$bcl\*.dll" |
    Where-Object { $_.Name -notmatch '(Native|clrgc|clrjit|coreclr|hostpolicy|mscordac|mscordbi|msquic|mscorrc|clretwrc)' } |
    ForEach-Object { "-r:`"$($_.FullName)`"" })
$refs += "-r:`"$(Join-Path $workDir 'AssetsTools.NET.dll')`""
$refs += "-r:`"$(Join-Path $workDir 'Mono.Cecil.dll')`""

$convOut = Join-Path $workDir "WinDepotConverter.dll"
$convRsp = Join-Path $workDir "converter.rsp"
@(
    "-target:exe",
    "-out:`"$convOut`"",
    "-optimize+",
    "-langversion:latest",
    "-nullable:enable"
) + $refs + "`"$(Join-Path $toolDir 'Program.cs')`"" | Set-Content -Encoding UTF8 $convRsp

Write-Host "[build] Compiling WinDepotConverter.dll..."
& dotnet $RoslynCsc "@$convRsp"
if ($LASTEXITCODE -ne 0) { throw "Converter compile failed (exit $LASTEXITCODE)" }

Write-Host "[run] Starting conversion..."
& dotnet $convOut $WinDir $LinuxDir $OutDir $stubOut $UnityVersion $ContentRoot
if ($LASTEXITCODE -ne 0) { throw "Conversion failed (exit $LASTEXITCODE)" }
