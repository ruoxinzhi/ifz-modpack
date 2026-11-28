# IFZ.ModPack 安装器（无需 Python / 无需 BepInEx）
#
# 做的事：复制 DLL、注册启动钩子、铺配置。
# 改任何文件前都会备份成 .ifz-backup，卸载时原样恢复。
#
# 用法：双击 install.cmd，或
#       powershell -ExecutionPolicy Bypass -File install.ps1 -GamePath "D:\...\Infection Free Zone"
param(
    [string]$GamePath = "",
    [switch]$Uninstall,
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$ModName = "IFZ.ModPack"
$DllName = "IFZ.ModPack.dll"
$Here    = Split-Path -Parent $MyInvocation.MyCommand.Path
$DllSrc  = Join-Path $Here $DllName
$CfgSrc  = Join-Path $Here "modpack.json"

function Say($t) { Write-Host $t }

function Find-Game {
    param([string]$Hint)
    if ($Hint) {
        if (Test-Path $Hint) { return (Resolve-Path $Hint).Path }
        throw "指定的游戏目录不存在：$Hint"
    }
    $c = @()
    $steam = (Get-ItemProperty "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
    if ($steam) { $c += (Join-Path $steam "steamapps\common\Infection Free Zone") }
    $c += "C:\Program Files (x86)\Steam\steamapps\common\Infection Free Zone"
    foreach ($d in (Get-PSDrive -PSProvider FileSystem -ErrorAction SilentlyContinue).Name) {
        $c += "${d}:\SteamLibrary\steamapps\common\Infection Free Zone"
        $c += "${d}:\Steam\steamapps\common\Infection Free Zone"
        $c += "${d}:\Games\Steam\steamapps\common\Infection Free Zone"
        $c += "${d}:\Games\Infection Free Zone"
    }
    foreach ($p in $c) { if (Test-Path $p) { return $p } }
    return $null
}

function Backup-Once($path) {
    $bak = "$path.ifz-backup"
    if ((Test-Path $path) -and -not (Test-Path $bak)) {
        Copy-Item $path $bak -Force
        Say ("  备份 -> " + (Split-Path -Leaf $bak))
    }
}

function Write-Json($path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 100 -Compress
    [IO.File]::WriteAllText($path, $json, (New-Object Text.UTF8Encoding($false)))
}

$game = Find-Game $GamePath
if (-not $game) {
    Say ""
    Say "  没找到游戏目录。"
    Say "  请把 Infection Free Zone 的安装文件夹拖进这个窗口，然后回车："
    $manual = Read-Host "  路径"
    $manual = $manual.Trim('"').Trim()
    if (-not $manual) { Say "  已取消。"; exit 1 }
    $game = Find-Game $manual
}

$data = Join-Path $game "Infection Free Zone_Data"
Say ""
Say "  游戏目录：$game"

if (-not (Test-Path (Join-Path $data "Managed\Assembly-CSharp.dll"))) {
    throw "这个目录下没有 Infection Free Zone_Data\Managed，可能选错文件夹了。"
}

$managed  = Join-Path $data "Managed"
$saPath   = Join-Path $data "ScriptingAssemblies.json"
$initPath = Join-Path $data "RuntimeInitializeOnLoads.json"
$modDir   = Join-Path $game "IFZ.ModPack"
$dllDst   = Join-Path $managed $DllName

if ($Uninstall) {
    Say "  正在卸载…"
    if (Test-Path $dllDst) { Remove-Item $dllDst -Force; Say "  已删除 $DllName" }

    # 有备份就整份还原；没有备份（用旧安装器装的）就主动把条目摘掉。
    # 否则：DLL 删了、启动钩子还在，Unity 会去找一个不存在的程序集。
    foreach ($j in @($saPath, $initPath)) {
        if (Test-Path "$j.ifz-backup") {
            Copy-Item "$j.ifz-backup" $j -Force
            Say ("  已恢复 " + (Split-Path -Leaf $j))
            continue
        }
        if (-not (Test-Path $j)) { continue }
        if ($j -eq $saPath) {
            $sa = Get-Content $j -Raw | ConvertFrom-Json
            $kn = @(); $kt = @()
            for ($i = 0; $i -lt $sa.names.Count; $i++) {
                if ($sa.names[$i] -ne $DllName) {
                    $kn += $sa.names[$i]
                    $kt += $sa.types[$i]
                }
            }
            if ($kn.Count -ne $sa.names.Count) {
                $sa.names = $kn
                $sa.types = $kt
                Write-Json $j $sa
                Say "  已注销程序集"
            }
        } else {
            $init = Get-Content $j -Raw | ConvertFrom-Json
            $kept = @($init.root | Where-Object { $_.assemblyName -ne $ModName })
            if ($kept.Count -ne @($init.root).Count) {
                $init.root = $kept
                Write-Json $j $init
                Say "  已注销启动钩子"
            }
        }
    }
    Say "  配置目录保留在 $modDir（要彻底清掉请自行删除）"
    Say "  卸载完成。"
    exit 0
}

if (-not (Test-Path $DllSrc)) { throw "安装包不完整：找不到 $DllName" }

Say "  正在安装…"

# 1) DLL
if ($DryRun) {
    Say "  [预演] 复制 $DllName"
} else {
    Copy-Item $DllSrc $dllDst -Force
    Say ("  已复制 " + $DllName + "（" + (Get-Item $dllDst).Length + " 字节）")
}

# 2) ScriptingAssemblies.json
if (Test-Path $saPath) {
    $sa = Get-Content $saPath -Raw | ConvertFrom-Json
    if ($sa.names -notcontains $DllName) {
        if (-not $DryRun) {
            Backup-Once $saPath
            $sa.names += $DllName
            $sa.types += 16
            Write-Json $saPath $sa
        }
        Say "  已注册程序集"
    } else {
        Say "  程序集已注册，跳过"
    }
}

# 3) RuntimeInitializeOnLoads.json —— Unity 靠这条调用 ModPackBootstrap.Init
if (Test-Path $initPath) {
    $init = Get-Content $initPath -Raw | ConvertFrom-Json
    $has = @($init.root | Where-Object { $_.assemblyName -eq $ModName })
    if ($has.Count -eq 0) {
        if (-not $DryRun) {
            Backup-Once $initPath
            $entry = [PSCustomObject]@{
                assemblyName = $ModName
                nameSpace    = $ModName
                className    = "ModPackBootstrap"
                methodName   = "Init"
                loadTypes    = 0
                isUnityClass = $false
            }
            $init.root += $entry
            Write-Json $initPath $init
        }
        Say "  已注册启动钩子"
    } else {
        Say "  启动钩子已注册，跳过"
    }
}

# 4) 配置：已存在就不动，别覆盖玩家的设置
if (-not $DryRun) {
    if (-not (Test-Path $modDir)) { New-Item -ItemType Directory $modDir | Out-Null }
    $cfgDst = Join-Path $modDir "modpack.json"
    if (-not (Test-Path $cfgDst)) {
        Copy-Item $CfgSrc $cfgDst -Force
        Say "  已铺默认配置（modpack.json）"
    } else {
        Say "  配置已存在，保留你的设置"
    }
}

Say ""
Say "  完成。启动游戏即可。"
Say "  日志：$game\IFZ.ModPack.log"
Say "  卸载：双击 uninstall.cmd"
