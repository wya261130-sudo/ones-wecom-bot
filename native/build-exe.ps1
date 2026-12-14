# native/build-exe.ps1 — 编译单文件原生 Windows EXE（无需 Node.js / 零外部依赖）
$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$SourceFile = Join-Path $PSScriptRoot "Program.cs"
$DistDir = Join-Path $ProjectRoot "dist"
$OutExe = Join-Path $DistDir "ONES企微推送助手.exe"
$IconFile = Join-Path $PSScriptRoot "app.ico"
$Csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path $Csc)) {
    throw "未找到 .NET Framework 编译器: $Csc"
}

New-Item -ItemType Directory -Path $DistDir -Force | Out-Null

$cscArgs = @(
    "/nologo",
    "/target:winexe",
    "/optimize+",
    "/utf8output",
    "/out:$OutExe",
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.Net.Http.dll",
    "/r:System.Web.Extensions.dll"
)
if (Test-Path $IconFile) {
    $cscArgs += "/win32icon:$IconFile"
}
$cscArgs += $SourceFile

& $Csc @cscArgs

if ($LASTEXITCODE -ne 0) {
    throw "编译失败，退出码: $LASTEXITCODE"
}

$sizeKB = [Math]::Round((Get-Item $OutExe).Length / 1KB, 1)
Write-Host "BUILD_OK=$OutExe (${sizeKB} KB)"
