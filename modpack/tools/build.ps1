# IFZ.ModPack 构建脚本(PowerShell 版,不依赖 Python)
# 与 modpack/tools/compile.py 完全等价:同一组引用、同一组内嵌资源、同样的编译开关。
# 用法: powershell -ExecutionPolicy Bypass -File modpack\tools\build.ps1
#       powershell -ExecutionPolicy Bypass -File modpack\tools\build.ps1 -DevPath D:\其他位置\ifz-mod-dev
param(
    # ifz-mod-dev 根目录;默认取本脚本所在位置(modpack\tools 的上两级),不再写死某台机器的路径
    [string]$DevPath = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
)

$ErrorActionPreference = "Stop"

$DEV  = $DevPath
$MOD  = Join-Path $DEV "modpack"
$SDK  = Join-Path $DEV "tools\dotnet-sdk\dotnet.exe"
$REF  = Join-Path $MOD  "deps\ref472\build\.NETFramework\v4.7.2"
$MANAGED = Join-Path $DEV "binaries\managed"
$HARMONY = Join-Path $MOD "deps\harmony\lib\net472\0Harmony.dll"
$OUT  = Join-Path $MOD "bin\IFZ.ModPack.dll"

$CSC = Get-ChildItem "$DEV\tools\dotnet-sdk\sdk\*\Roslyn\bincore\csc.dll" -ErrorAction SilentlyContinue |
       Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $CSC) { throw "找不到 Roslyn 编译器: $DEV\tools\dotnet-sdk\sdk\*\Roslyn\bincore\csc.dll" }

$framework = @("mscorlib.dll","System.dll","System.Core.dll",
               "System.Runtime.Serialization.dll","System.Xml.dll",
               "System.Numerics.dll","Facades\netstandard.dll")
$refs = $framework | ForEach-Object { Join-Path $REF $_ }
$refs += $HARMONY
# Ifz.dll 是必需的:建造层的 Harmony postfix 要声明游戏自己的 ref BuildBlockReason 参数。
# 它必须来自当前游戏版本 —— 先运行 tools\refresh_game.py 同步 binaries\managed。
$refs += @((Join-Path $MANAGED "UnityEngine.CoreModule.dll"),
           (Join-Path $MANAGED "UnityEngine.PhysicsModule.dll"),
           (Join-Path $MANAGED "UnityEngine.InputLegacyModule.dll"),
           (Join-Path $MANAGED "System.Net.Http.dll"),
           (Join-Path $MANAGED "Newtonsoft.Json.dll"),
           (Join-Path $MANAGED "Ifz.dll"))

$missing = @($refs + $SDK) | Where-Object { -not (Test-Path $_) }
if ($missing) { throw "缺少引用: " + ($missing -join ", ") }

$sources = Get-ChildItem "$MOD\src\*.cs" |
           Sort-Object -Property { [string]$_.FullName } |
           ForEach-Object { [string]$_.FullName }
if (-not $sources) { throw "src 下没有源文件" }

New-Item -ItemType Directory -Force -Path (Split-Path $OUT) | Out-Null

$argList = @($CSC, "/noconfig", "/nostdlib+", "/target:library",
             "/langversion:7.3", "/optimize+", "/debug-", "/deterministic+",
             "/nowarn:1701,1702,0436,0618", "/out:$OUT")
foreach ($r in $refs) { $argList += "/r:$r" }

# 内嵌资源:配置 + HUD 图标,逻辑名与 compile.py 一致(IFZ.ModPack.Resources.<相对路径用点连接>)
$resources = @(Join-Path $MOD "config\modpack.json")
$resources += Get-ChildItem "$MOD\assets\*.png" -ErrorAction SilentlyContinue | Sort-Object Name |
              ForEach-Object { $_.FullName }
foreach ($res in $resources) {
    $rel = $res.Substring($MOD.Length + 1).Replace("\", ".")
    $argList += "/resource:$res,IFZ.ModPack.Resources.$rel"
}
$argList += $sources

Write-Host "编译 $($sources.Count) 个源文件 -> $OUT"
& $SDK @argList 2>&1 | Select-Object -Last 20
if ($LASTEXITCODE -ne 0) { throw "编译失败,退出码 $LASTEXITCODE" }

$sha = (Get-FileHash $OUT -Algorithm SHA256).Hash
Write-Host "OK: $OUT ($((Get-Item $OUT).Length) 字节)"
Write-Host "SHA256: $sha"
Write-Host "部署: python modpack\install\install.py --force   (自动找 Steam 库里的游戏)"
