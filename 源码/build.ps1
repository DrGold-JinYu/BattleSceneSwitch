param(
    [string]$Python = "",
    [string]$Csc = ""
)

$ErrorActionPreference = "Stop"
$srcDir = $PSScriptRoot
$projectDir = Split-Path $srcDir -Parent

if (-not $Python) {
    $candidate = Join-Path $projectDir "..\工具\.venv\Scripts\python.exe"
    if (Test-Path -LiteralPath $candidate) { $Python = (Resolve-Path -LiteralPath $candidate).Path }
    else { $Python = "python" }
}
if (-not $Csc) {
    $Csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
}
if (-not (Test-Path -LiteralPath $Csc)) { throw "找不到 csc.exe: $Csc" }

$minhook = Join-Path $srcDir "src\third_party\minhook"
$nativeSources = @(
    (Join-Path $srcDir "src\battlesceneswitch.c"),
    (Join-Path $minhook "src\hook.c"),
    (Join-Path $minhook "src\buffer.c"),
    (Join-Path $minhook "src\trampoline.c"),
    (Join-Path $minhook "src\hde\hde64.c")
)
$nativeOut = Join-Path $projectDir "battlesceneswitch.dll"
& $Python -m ziglang cc -target x86_64-windows-gnu -shared -O2 -s `
    -Wall -Wextra -Wno-unused-parameter -Wno-unused-function `
    -I (Join-Path $minhook "include") -I (Join-Path $minhook "src\hde") `
    @nativeSources -o $nativeOut
if ($LASTEXITCODE -ne 0) { throw "原生 DLL 编译失败，退出码 $LASTEXITCODE" }
Remove-Item -LiteralPath (Join-Path $projectDir "battlesceneswitch.lib") -ErrorAction SilentlyContinue
Write-Host "已生成 $nativeOut ($((Get-Item -LiteralPath $nativeOut).Length) 字节)"

$hostOut = Join-Path $projectDir "BattleSceneSwitch.exe"
$hostSources = Get-ChildItem -LiteralPath (Join-Path $srcDir "src") -Filter "*.cs" | ForEach-Object { $_.FullName }
& $Csc /nologo /codepage:65001 /platform:x64 /target:winexe /optimize+ /warn:4 `
    "/out:$hostOut" /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    @hostSources
if ($LASTEXITCODE -ne 0) { throw "加载器编译失败，退出码 $LASTEXITCODE" }
Write-Host "已生成 $hostOut ($((Get-Item -LiteralPath $hostOut).Length) 字节)"
