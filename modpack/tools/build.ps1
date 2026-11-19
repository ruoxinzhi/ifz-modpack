# IFZ.ModPack 构建脚本(PowerShell 版,不依赖 Python)
# 等价于 modpack/tools/compile.py:用本地化 .NET 8 SDK 的 Roslyn 离线编译
# 用法: powershell -ExecutionPolicy Bypass -File modpack\tools\build.ps1
param(
    # ifz-mod-dev 根目录(默认本机路径,可覆盖)
    [string]$DevPath = "C:\Users\Administrator\Desktop\WorkBuddy\2026-11-10-20-39-38\ifz-mod-dev"
)

$ErrorActionPreference = "Stop"

$DEV  = $DevPath
$MOD  = Join-Path $DEV "modpack"
$SDK  = Join-Path $DEV "tools\dotnet-sdk\dotnet.exe"
$CSC  = Join-Path $DEV "tools\dotnet-sdk\sdk\8.0.427\Roslyn\bincore\csc.dll"
$REF  = Join-Path $MOD  "deps\ref472\build\.NETFramework\v4.7.2"
$MANAGED = Join-Path $DEV "binaries\managed"
$HARMONY = Join-Path $MOD "deps\harmony\lib\net472\0Harmony.dll"
$OUT  = Join-Path $MOD "bin\IFZ.ModPack.dll"

if (-not (Test-Path $CSC)) {
    $CSC = (Get-ChildItem "$DEV\tools\dotnet-sdk\sdk\*\Roslyn\bincore\csc.dll" |
            Sort-Object FullName -Descending | Select-Object -First 1).FullName
}

$framework = @("mscorlib.dll","System.dll","System.Core.dll",
               "System.Runtime.Serialization.dll","System.Xml.dll",
               "System.Numerics.dll","Facades\netstandard.dll")
$refs = $framework | ForEach-Object { Join-Path $REF $_ }
$refs += $HARMONY
$refs += @((Join-Path $MANAGED "UnityEngine.CoreModule.dll"),
           (Join-Path $MANAGED "Newtonsoft.Json.dll"))

$missing = $refs + $SDK + $CSC | Where-Object { -not (Test-Path $_) }
if ($missing) { throw "缺少引用: " + ($missing -join ", ") }

$sources = Get-ChildItem "$MOD\src\*.cs" |
           Sort-Object -Property { [string]$_.FullName } |
           ForEach-Object { [string]$_.FullName }
if (-not $sources) { throw "src 下没有源文件" }

$argList = @($CSC, "/noconfig", "/nostdlib+", "/target:library",
             "/langversion:7.3", "/optimize+", "/debug-", "/deterministic+",
             "/nowarn:1701,1702,0436,0618", "/out:$OUT")
foreach ($r in $refs) { $argList += "/r:$r" }
$argList += $sources

Write-Host "编译 $($sources.Count) 个源文件 -> $OUT"
& $SDK @argList 2>&1 | Select-Object -Last 5
if ($LASTEXITCODE -ne 0) { throw "编译失败,退出码 $LASTEXITCODE" }

$md5 = (Get-FileHash $OUT -Algorithm MD5).Hash
Write-Host "OK: $OUT ($((Get-Item $OUT).Length) 字节)"
Write-Host "MD5: $md5  (与发货版一致应为 914553BEB0A161F528C8F0D538C59DC5)"
Write-Host "部署: 复制到游戏目录 Infection Free Zone_Data\Managed\ 覆盖即可"
