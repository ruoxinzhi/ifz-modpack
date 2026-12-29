# IFZ.ModPack 安装器（无需 Python / 无需 BepInEx）
#
# 做的事：复制两个 DLL（模组本体 + Harmony 依赖）、注册启动钩子、铺配置、写自检报告。
# 改任何文件前都会备份，卸载时原样恢复。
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

$ModName     = "IFZ.ModPack"
$DllName     = "IFZ.ModPack.dll"
$HarmonyName = "0Harmony.dll"
$NativeNames = @("datachannel.dll", "msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll")
$LicenseNames = @(
    "libdatachannel\LICENSE", "libdatachannel\README.md", "libdatachannel\libjuice.txt",
    "libdatachannel\libsrtp.txt", "libdatachannel\OpenSSL.txt", "libdatachannel\usrsctp.txt",
    "microsoft-vc-runtime\NOTICE.txt"
)
$Here        = Split-Path -Parent $MyInvocation.MyCommand.Path
$DllSrc      = Join-Path $Here $DllName
$packaged_version = "1.3.9.2"
$HarmonySrc  = Join-Path $Here $HarmonyName
$CfgSrc      = Join-Path $Here "modpack.json"
$NativeSrc   = Join-Path $Here "native\win-x64"
$LicenseSrc  = Join-Path $Here "licenses"

function Say($t) { Write-Host $t }

function Sha256($path) {
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLower()
}

function Mod-Version($path, $fallback) {
    try {
        $name = [Reflection.AssemblyName]::GetAssemblyName($path)
        if ($null -eq $name -or $null -eq $name.Version) { return "" }
        return $name.Version.ToString()
    } catch {
        return $fallback
    }
}

function Read-JsonFile($path) {
    return (Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json)
}

function Write-Json($path, $obj) {
    $json = $obj | ConvertTo-Json -Depth 100 -Compress
    [IO.File]::WriteAllText($path, $json, (New-Object Text.UTF8Encoding($false)))
}

function Write-Text($path, $text) {
    [IO.File]::WriteAllText($path, $text, (New-Object Text.UTF8Encoding($false)))
}

function Find-Game {
    param([string]$Hint)
    if ($Hint) {
        if (Test-Path -LiteralPath $Hint) { return (Resolve-Path -LiteralPath $Hint).Path }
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
    foreach ($p in $c) { if (Test-Path -LiteralPath $p) { return $p } }
    return $null
}

function Backup-Once($path) {
    $bak = "$path.ifz-backup"
    if ((Test-Path -LiteralPath $path) -and -not (Test-Path -LiteralPath $bak)) {
        Copy-Item -LiteralPath $path -Destination $bak -Force
        Say ("  备份 -> " + (Split-Path -Leaf $bak))
    }
}

function Read-Boot($path) {
    $value = Read-JsonFile $path
    if ($value -isnot [PSCustomObject]) { throw "启动清单不是 JSON 对象：$path" }
    if ((Split-Path -Leaf $path) -like 'ScriptingAssemblies.json*') {
        if ($value.names -isnot [Array] -or $value.types -isnot [Array] -or
            $value.names.Count -ne $value.types.Count) {
            throw "程序集 names/types 必须是长度相同的数组：$path"
        }
    } elseif ($value.root -isnot [Array] -or
              @($value.root | Where-Object { $_ -isnot [PSCustomObject] }).Count -gt 0) {
        throw "启动入口 root 必须是对象数组：$path"
    }
    return $value
}

function Restore-Plan($path) {
    $current = Read-Boot $path
    $bak = "$path.ifz-backup"
    if (Test-Path -LiteralPath $bak) {
        $original = Read-Boot $bak
        $expected = Read-Boot $bak
        if ($path -eq $saPath) {
            foreach ($name in @($DllName, $HarmonyName)) {
                if (@($expected.names) -notcontains $name) {
                    $expected.names = @($expected.names) + $name
                    $expected.types = @($expected.types) + 16
                }
            }
        } elseif (@($expected.root | Where-Object { $_.assemblyName -eq $ModName }).Count -eq 0) {
            $expected.root = @($expected.root) + [PSCustomObject]@{
                assemblyName=$ModName; nameSpace=$ModName; className='ModPackBootstrap'
                methodName='Init'; loadTypes=0; isUnityClass=$false
            }
        }
        if (($current | ConvertTo-Json -Depth 100 -Compress) -eq
            ($expected | ConvertTo-Json -Depth 100 -Compress)) {
            return @{ Bytes=[IO.File]::ReadAllBytes($bak); Value=$null }
        }
    } else { $original = $null }
    # A game update or another mod may have added entries since installation.
    # Remove only our additions, retaining registrations that existed beforehand.
    if ($path -eq $saPath) {
        $names = @(); $types = @()
        for ($i = 0; $i -lt $current.names.Count; $i++) {
            $name = $current.names[$i]
            $ours = ($name -eq $DllName -or $name -eq $HarmonyName)
            if (-not $ours -or ($original -and @($original.names) -contains $name)) {
                $names += $name; $types += $current.types[$i]
            }
        }
        $current.names = $names; $current.types = $types
    } elseif (-not $original -or
              @($original.root | Where-Object { $_.assemblyName -eq $ModName }).Count -eq 0) {
        $current.root = @($current.root | Where-Object { $_.assemblyName -ne $ModName })
    }
    return @{ Bytes=$null; Value=$current }
}

function Take-Snapshot($targets) {
    $snapshots = New-Object System.Collections.ArrayList
    $directories = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($path in @($targets | Select-Object -Unique)) {
        $bytes = $null; $modified = $null; $attributes = $null
        if (Test-Path -LiteralPath $path) {
            $bytes = [IO.File]::ReadAllBytes($path)
            $modified = [IO.File]::GetLastWriteTimeUtc($path)
            $attributes = [IO.File]::GetAttributes($path)
        }
        [void]$snapshots.Add(@{ Path=$path; Bytes=$bytes; Modified=$modified; Attributes=$attributes })
        $parent = Split-Path -Parent $path
        while ($parent -and -not (Test-Path -LiteralPath $parent)) {
            [void]$directories.Add($parent)
            $parent = Split-Path -Parent $parent
        }
    }
    return @{ Files=$snapshots; Directories=$directories }
}

function Restore-Snapshot($snapshot) {
    $errors = @()
    for ($i = $snapshot.Files.Count - 1; $i -ge 0; $i--) {
        $item = $snapshot.Files[$i]
        try {
            if ($null -eq $item.Bytes) {
                if (Test-Path -LiteralPath $item.Path) { [IO.File]::Delete($item.Path) }
            } else {
                $unchanged = (Test-Path -LiteralPath $item.Path) -and
                    [Convert]::ToBase64String([IO.File]::ReadAllBytes($item.Path)) -eq
                    [Convert]::ToBase64String($item.Bytes)
                if (-not $unchanged) { [IO.File]::WriteAllBytes($item.Path, $item.Bytes) }
                if ([IO.File]::GetLastWriteTimeUtc($item.Path) -ne $item.Modified) {
                    [IO.File]::SetLastWriteTimeUtc($item.Path, $item.Modified)
                }
                if ([IO.File]::GetAttributes($item.Path) -ne $item.Attributes) {
                    [IO.File]::SetAttributes($item.Path, $item.Attributes)
                }
            }
        } catch { $errors += "$($item.Path): $($_.Exception.Message)" }
    }
    foreach ($directory in @($snapshot.Directories | Sort-Object Length -Descending)) {
        try {
            if ([IO.Directory]::Exists($directory) -and [IO.Directory]::GetFileSystemEntries($directory).Length -eq 0) {
                [IO.Directory]::Delete($directory)
            }
        } catch { $errors += "${directory}: $($_.Exception.Message)" }
    }
    if ($errors.Count -gt 0) { throw ("回滚未完成：" + ($errors -join "`n")) }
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

if (-not (Test-Path -LiteralPath (Join-Path $data "Managed\Assembly-CSharp.dll"))) {
    throw "这个目录下没有 Infection Free Zone_Data\Managed，可能选错文件夹了。"
}

$managed      = Join-Path $data "Managed"
$saPath       = Join-Path $data "ScriptingAssemblies.json"
$initPath     = Join-Path $data "RuntimeInitializeOnLoads.json"
$modDir       = Join-Path $game "IFZ.ModPack"
$backupDir    = Join-Path $modDir "backup"
$nativeDst    = Join-Path $modDir "native\win-x64"
$licenseDst   = Join-Path $modDir "licenses"
$dllDst       = Join-Path $managed $DllName
$harmonyDst   = Join-Path $managed $HarmonyName
$manifestPath = Join-Path $modDir "install-record.json"
$reportPath   = Join-Path $modDir "install-report.txt"

# Validate every input and restoration source before changing any game file.
$null = Read-Boot $saPath
$null = Read-Boot $initPath
$existingManifest = $null
$legacy = Join-Path $modDir "install-manifest.json"
$pluginRecord = Join-Path $game "BepInEx\plugins\IFZ.ModPack\install-manifest.json"
if (Test-Path -LiteralPath $pluginRecord) { throw "请先用原安装器卸载 BepInEx 版 IFZ.ModPack。" }
if (Test-Path -LiteralPath $legacy) {
    $legacyRecord = Read-JsonFile $legacy
    if (-not $legacyRecord.harmony) { throw "检测到开发安装器记录，请先用原安装器卸载 IFZ.ModPack。" }
}
if (Test-Path -LiteralPath $manifestPath) {
    $existingManifest = Read-JsonFile $manifestPath
    if (-not $existingManifest.harmony) { throw "安装记录不完整，未更改任何文件。" }
} elseif ($legacyRecord) {
    $existingManifest = $legacyRecord
}
if ($existingManifest -and $existingManifest.harmony.replaced -eq $true -and
    -not [IO.File]::Exists((Join-Path $backupDir "0Harmony.dll.orig"))) {
    throw "缺少原 Harmony 备份，未更改任何文件。"
}
$restoreBoot = @{}
if ($Uninstall) {
    if (-not $existingManifest) { Say "  未找到此安装器的安装记录，未更改任何文件。"; exit 0 }
    foreach ($j in @($saPath, $initPath)) { $restoreBoot[$j] = Restore-Plan $j }
    if ($existingManifest -and $existingManifest.modpack.replaced -eq $true -and
        -not (Test-Path -LiteralPath (Join-Path $backupDir "IFZ.ModPack.dll.orig"))) {
        throw "无法卸载：缺少原模组备份，未更改任何文件。"
    }
    if ($existingManifest -and $existingManifest.native) {
        foreach ($record in @($existingManifest.native)) {
            if ($record.name -notin $NativeNames) { throw "无法卸载：安装记录包含未知 native 文件名，未更改任何文件。" }
            $savedNative = Join-Path $backupDir ("native\win-x64\" + $record.name + ".orig")
            if ($record.replaced -eq $true -and -not (Test-Path -LiteralPath $savedNative)) {
                throw "无法卸载：缺少 native 原文件备份，未更改任何文件。"
            }
        }
    }
    if ($DryRun) { Say "  [预演] 卸载并还原启动清单；未更改任何文件。"; exit 0 }
} else {
    $requiredSources = @($DllSrc, $HarmonySrc, $CfgSrc)
    foreach ($name in $NativeNames) { $requiredSources += (Join-Path $NativeSrc $name) }
    foreach ($name in $LicenseNames) { $requiredSources += (Join-Path $LicenseSrc $name) }
    foreach ($source in $requiredSources) {
        if (-not [IO.File]::Exists($source)) { throw "安装包不完整：缺少 $source" }
        $null = [IO.File]::ReadAllBytes($source)
    }
    if ((Read-JsonFile $CfgSrc) -isnot [PSCustomObject]) { throw "默认配置必须是 JSON 对象。" }
    if ($existingManifest -and $existingManifest.native) {
        foreach ($record in @($existingManifest.native)) {
            $savedUpgrade = Join-Path $backupDir ("native\win-x64\" + $record.name + ".orig")
            if ($record.replaced -eq $true -and -not (Test-Path -LiteralPath $savedUpgrade)) {
                throw "无法升级 native：缺少玩家原文件备份，未更改任何文件。"
            }
        }
    }
    foreach ($j in @($saPath, $initPath)) {
        if (Test-Path -LiteralPath "$j.ifz-backup") { $null = Read-Boot "$j.ifz-backup" }
    }
}
$transaction = $null
if (-not $DryRun) {
    $snapshotTargets = @($dllDst, $harmonyDst, $saPath, $initPath,
        "$saPath.ifz-backup", "$initPath.ifz-backup",
        (Join-Path $backupDir "0Harmony.dll.orig"), (Join-Path $backupDir "IFZ.ModPack.dll.orig"),
        (Join-Path $modDir "modpack.json"), $manifestPath, $legacy, $reportPath)
    foreach ($name in $NativeNames) {
        $snapshotTargets += (Join-Path $nativeDst $name)
        $snapshotTargets += (Join-Path $backupDir ("native\win-x64\" + $name + ".orig"))
    }
    foreach ($name in $LicenseNames) { $snapshotTargets += (Join-Path $licenseDst $name) }
    $transaction = Take-Snapshot $snapshotTargets
}
try {

if ($Uninstall) {
    Say "  正在卸载…"
    $modSaved = Join-Path $backupDir "IFZ.ModPack.dll.orig"
    if ($existingManifest -and $existingManifest.modpack.replaced -eq $true) {
        Copy-Item -LiteralPath $modSaved -Destination $dllDst -Force
        Remove-Item -LiteralPath $modSaved -Force
        Say "  已还原原模组文件"
    } elseif (Test-Path -LiteralPath $dllDst) { Remove-Item -LiteralPath $dllDst -Force; Say "  已删除 $DllName" }

    # Harmony 有三种来历：我们装的（可以删）、我们替换掉的别人的（要还原）、
    # 玩家自己或 BepInEx 本来就有的（绝对不许碰）。只有 manifest 记过才动它。
    $harmonyNote = "未动"
    $mf = $existingManifest
    if ($mf -and $mf.harmony) {
        if ($mf.harmony.installed -eq $true) {
            if (Test-Path -LiteralPath $harmonyDst) { Remove-Item -LiteralPath $harmonyDst -Force }
            $harmonyNote = "已删除（本安装器装的）"
        } elseif ($mf.harmony.replaced -eq $true) {
            $saved = Join-Path $backupDir "0Harmony.dll.orig"
            if (Test-Path -LiteralPath $saved) {
                Copy-Item -LiteralPath $saved -Destination $harmonyDst -Force
                Remove-Item -LiteralPath $saved -Force
                $harmonyNote = "已还原成原来的版本"
            } else {
                $harmonyNote = "缺少备份，保留原样"
            }
        }
    }
    Say ("  Harmony：" + $harmonyNote)

    $nativeNote = "未动"
    if ($mf -and $mf.native) {
        $changed = 0
        foreach ($record in @($mf.native)) {
            if ($record.name -notin $NativeNames) { continue }
            $dst = Join-Path $nativeDst $record.name
            $saved = Join-Path $backupDir ("native\win-x64\" + $record.name + ".orig")
            if ($record.replaced -eq $true -and (Test-Path -LiteralPath $saved)) {
                Copy-Item -LiteralPath $saved -Destination $dst -Force
                Remove-Item -LiteralPath $saved -Force
                $changed++
            } elseif ($record.installed -eq $true -and (Test-Path -LiteralPath $dst)) {
                Remove-Item -LiteralPath $dst -Force
                $changed++
            }
        }
        $nativeNote = "已处理 $changed 个 WebRTC 运行库文件"
    }
    Say ("   WebRTC native：" + $nativeNote)

    # 有备份就整份还原；没有备份（旧安装器装的）就主动把条目摘掉。
    # 否则：DLL 删了、启动钩子还在，Unity 会去找一个不存在的程序集。
    foreach ($j in @($saPath, $initPath)) {
        $plan = $restoreBoot[$j]
        if ($null -ne $plan.Bytes) { [IO.File]::WriteAllBytes($j, $plan.Bytes) }
        else { Write-Json $j $plan.Value }
        if (Test-Path -LiteralPath "$j.ifz-backup") { Remove-Item -LiteralPath "$j.ifz-backup" -Force }
        Say ("  已恢复 " + (Split-Path -Leaf $j))
    }
    if (Test-Path -LiteralPath $manifestPath) { Remove-Item -LiteralPath $manifestPath -Force }
    if ($legacyRecord) { Remove-Item -LiteralPath $legacy -Force }
    if (Test-Path -LiteralPath $reportPath) { Remove-Item -LiteralPath $reportPath -Force }
    Say "  配置目录保留在 $modDir（要彻底清掉请自行删除）"
    Say "  卸载完成。"
    exit 0
}

# Harmony 是硬依赖：DLL 里写着 0Harmony 2.4.3.0，缺了它 Unity 根本不会加载模组，
# 玩家看到的就是「装了跟没装一样，主菜单没有联机模式」。所以两个文件都必须有。
$missing = @()
if (-not (Test-Path -LiteralPath $DllSrc)) { $missing += $DllName }
if (-not (Test-Path -LiteralPath $HarmonySrc)) { $missing += $HarmonyName }
if ($missing.Count -gt 0) {
    throw ("安装包不完整：缺少 " + ($missing -join "、") + "。请重新下载完整压缩包，不要只解出其中一个文件。")
}

Say "  正在安装…"

# 首次接管时即使无须追加条目，也要记下原先已有的注册，卸载时才能区分归属。
if (-not $DryRun -and -not $existingManifest) {
    Backup-Once $saPath
    Backup-Once $initPath
}

$report = New-Object System.Collections.ArrayList
[void]$report.Add("IFZ.ModPack 安装报告")
[void]$report.Add("时间: " + (Get-Date -Format "yyyy-MM-dd HH:mm:ss"))
[void]$report.Add("游戏目录: " + $game)
[void]$report.Add("")

$script:failures = 0
function Report-Line($ok, $text) {
    if ($ok) {
        [void]$report.Add("[OK]   " + $text)
        Say ("  [OK] " + $text)
    } else {
        [void]$report.Add("[FAIL] " + $text)
        Say ("  [FAIL] " + $text)
        $script:failures++
    }
}

# 1) 模组本体
$modInstalled = $false
$modReplaced = $false
if ($DryRun) {
    Say "  [预演] 复制 $DllName / $HarmonyName"
} else {
    if ($existingManifest) {
        $modInstalled = -not $existingManifest.modpack -or $existingManifest.modpack.installed -eq $true
        $modReplaced = $existingManifest.modpack.replaced -eq $true
        if ($modReplaced -and -not (Test-Path -LiteralPath (Join-Path $backupDir "IFZ.ModPack.dll.orig"))) {
            throw "无法重装：缺少原模组备份。"
        }
    } elseif (Test-Path -LiteralPath $dllDst) {
        [void][IO.Directory]::CreateDirectory($backupDir)
        Copy-Item -LiteralPath $dllDst -Destination (Join-Path $backupDir "IFZ.ModPack.dll.orig") -Force
        $modReplaced = $true
    } else { $modInstalled = $true }
    Copy-Item -LiteralPath $DllSrc -Destination $dllDst -Force
    Report-Line (Test-Path -LiteralPath $dllDst) ($DllName + " -> Managed（" + (Get-Item -LiteralPath $dllDst).Length + " 字节, sha256 " + (Sha256 $dllDst).Substring(0,16) + "）")
}

# 2) Harmony 依赖：没有就装，版本不一样就备份后替换，一样就不动
$harmonyInstalled = $false
$harmonyReplaced = $false
$harmonyKept = $false
if (-not $DryRun) {
    $srcHash = Sha256 $HarmonySrc
    if (-not (Test-Path -LiteralPath $harmonyDst)) {
        Copy-Item -LiteralPath $HarmonySrc -Destination $harmonyDst -Force
        $harmonyInstalled = $true
        Report-Line (Test-Path -LiteralPath $harmonyDst) ($HarmonyName + " -> Managed（" + (Get-Item -LiteralPath $harmonyDst).Length + " 字节, sha256 " + $srcHash.Substring(0,16) + "）")
    } else {
        $dstHash = Sha256 $harmonyDst
        if ($dstHash -eq $srcHash) {
            $harmonyKept = $true
            Report-Line $true ($HarmonyName + " 已存在且版本一致，跳过")
        } else {
            if (-not (Test-Path -LiteralPath $backupDir)) { [void][IO.Directory]::CreateDirectory($backupDir) }
            $saved = Join-Path $backupDir "0Harmony.dll.orig"
            if (-not $existingManifest.harmony.installed -and -not $existingManifest.harmony.replaced) {
                Copy-Item -LiteralPath $harmonyDst -Destination $saved -Force
            }
            Copy-Item -LiteralPath $HarmonySrc -Destination $harmonyDst -Force
            $harmonyReplaced = $true
            Report-Line $true ($HarmonyName + " 版本不一致，已备份原文件并替换（卸载会还原）")
        }
    }
}

# 重装时不能把上一次的「这个 Harmony 是我们装的」记账弄丢，否则卸载会漏删/漏还原。
$prevManifest = $existingManifest
if ($prevManifest.harmony.replaced -eq $true) {
    $harmonyReplaced = $true; $harmonyInstalled = $false; $harmonyKept = $false
} elseif ($prevManifest.harmony.installed -eq $true) {
    $harmonyInstalled = $true; $harmonyReplaced = $false; $harmonyKept = $false
}

# 3) WebRTC native 运行库：隔离在 IFZ.ModPack/native，不登记进 Unity 程序集清单
$nativeRecords = @()
if ($DryRun) {
    Say ("  [预演] 安装 WebRTC native 与第三方许可证：" + ($NativeNames -join ", "))
} else {
    [void][IO.Directory]::CreateDirectory($nativeDst)
    foreach ($name in $NativeNames) {
        $src = Join-Path $NativeSrc $name
        $dst = Join-Path $nativeDst $name
        $saved = Join-Path $backupDir ("native\win-x64\" + $name + ".orig")
        $srcHash = Sha256 $src
        $installed = $false; $replaced = $false; $kept = $false
        $old = $null
        if ($prevManifest -and $prevManifest.native) {
            $old = @($prevManifest.native | Where-Object { $_.name -eq $name }) | Select-Object -First 1
        }
        $existed = Test-Path -LiteralPath $dst
        $currentHash = if ($existed) { Sha256 $dst } else { "" }
        if (-not $existed) {
            Copy-Item -LiteralPath $src -Destination $dst -Force
            if ($old -and $old.replaced -eq $true -and (Test-Path -LiteralPath $saved)) {
                $replaced = $true
            } else { $installed = $true }
        } elseif ($currentHash -eq $srcHash) {
            if ($old -and $old.installed -eq $true) { $installed = $true }
            elseif ($old -and $old.replaced -eq $true -and (Test-Path -LiteralPath $saved)) { $replaced = $true }
            else { $kept = $true }
        } else {
            $ownedByInstaller = $old -and $old.installed -eq $true
            $replacesForeign = $old -and $old.replaced -eq $true
            if ($ownedByInstaller) {
                # Previous package installed this file. A newer package may replace
                # it without pretending the old version was a player-owned original.
                if (Test-Path -LiteralPath $saved) { Remove-Item -LiteralPath $saved -Force }
                Copy-Item -LiteralPath $src -Destination $dst -Force
                $installed = $true
            } else {
                if (-not $replacesForeign -and -not (Test-Path -LiteralPath $saved)) {
                    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $saved))
                    Copy-Item -LiteralPath $dst -Destination $saved -Force
                }
                if ($replacesForeign -and -not (Test-Path -LiteralPath $saved)) {
                    throw "无法升级 native：缺少玩家原文件备份 $saved"
                }
                Copy-Item -LiteralPath $src -Destination $dst -Force
                $replaced = $true
            }
        }
        if ($old -and $old.replaced -eq $true -and (Test-Path -LiteralPath $saved)) {
            $replaced = $true; $installed = $false; $kept = $false
        } elseif ($old -and $old.installed -eq $true) {
            $installed = $true; $replaced = $false; $kept = $false
        }
        $nativeRecords += [PSCustomObject]@{
            name=$name; installed=$installed; replaced=$replaced; kept=$kept; sha256=$srcHash
        }
        Report-Line ((Test-Path -LiteralPath $dst) -and ((Sha256 $dst) -eq $srcHash)) (
            "WebRTC native $name -> IFZ.ModPack\native\win-x64")
    }
    $noticeCount = 0
    foreach ($name in $LicenseNames) {
        $src = Join-Path $LicenseSrc $name
        $dst = Join-Path $licenseDst $name
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dst))
        Copy-Item -LiteralPath $src -Destination $dst -Force
        if ((Test-Path -LiteralPath $dst) -and ((Sha256 $dst) -eq (Sha256 $src))) { $noticeCount++ }
    }
    Report-Line ($noticeCount -eq $LicenseNames.Count) (
        "第三方许可证已安装（" + $noticeCount + "/" + $LicenseNames.Count + "）")
}

# 4) ScriptingAssemblies.json —— 两个程序集都要登记，漏一个 Unity 就不认
if (Test-Path -LiteralPath $saPath) {
    $sa = Read-JsonFile $saPath
    $sa.names = @($sa.names)
    $sa.types = @($sa.types)
    $added = @()
    foreach ($name in @($DllName, $HarmonyName)) {
        if ($sa.names -notcontains $name) {
            if (-not $DryRun) {
                $sa.names += $name
                $sa.types += 16
            }
            $added += $name
        }
    }
    if ($DryRun) {
        if ($added.Count -gt 0) { Say ("  [预演] 将注册: " + ($added -join ", ")) }
    } else {
        if ($added.Count -gt 0) { Backup-Once $saPath; Write-Json $saPath $sa }
        $chk = Read-JsonFile $saPath
        $both = ($chk.names -contains $DllName) -and ($chk.names -contains $HarmonyName)
        $aligned = (@($chk.names).Count -eq @($chk.types).Count)
        Report-Line ($both -and $aligned) ("ScriptingAssemblies.json 两个程序集均已登记（" + @($chk.names).Count + " 项）")
    }
} else {
    Report-Line $false "找不到 ScriptingAssemblies.json，这个游戏目录可能不完整"
}

# 4) RuntimeInitializeOnLoads.json —— Unity 靠这条调用 ModPackBootstrap.Init
if (Test-Path -LiteralPath $initPath) {
    $init = Read-JsonFile $initPath
    $has = @($init.root | Where-Object { $_.assemblyName -eq $ModName })
    if ($has.Count -eq 0) {
        if ($DryRun) {
            Say "  [预演] 将注册启动钩子"
        } else {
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
            $chk = Read-JsonFile $initPath
            Report-Line (@($chk.root | Where-Object { $_.assemblyName -eq $ModName }).Count -gt 0) "RuntimeInitializeOnLoads.json 已注册启动钩子"
        }
    } else {
        Report-Line $true "启动钩子已注册，跳过"
    }
} else {
    Report-Line $false "找不到 RuntimeInitializeOnLoads.json，这个游戏目录可能不完整"
}

# 5) 配置：已存在就不动，别覆盖玩家的设置
if (-not $DryRun) {
    if (-not (Test-Path -LiteralPath $modDir)) { [void][IO.Directory]::CreateDirectory($modDir) }
    $cfgDst = Join-Path $modDir "modpack.json"
    if (-not (Test-Path -LiteralPath $cfgDst)) {
        Copy-Item -LiteralPath $CfgSrc -Destination $cfgDst -Force
        Report-Line (Test-Path -LiteralPath $cfgDst) "已铺默认配置（modpack.json）"
    } else {
        Report-Line $true "配置已存在，保留你的设置"
    }
}

# 6) 记账：卸载靠它判断 Harmony 该删还是该还原
if (-not $DryRun) {
    if ($script:failures -gt 0) { throw "安装校验失败，正在还原安装前状态。" }
    $installedVersion = Mod-Version $DllSrc $packaged_version
    if (-not $installedVersion) { throw "无法从 IFZ.ModPack.dll 读取安装版本；拒绝写入 install-record.json。" }
    $mf = [PSCustomObject]@{
        version   = $installedVersion
        installed = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
        game      = $game
        harmony   = [PSCustomObject]@{
            installed = $harmonyInstalled
            replaced  = $harmonyReplaced
            kept      = $harmonyKept
            sha256    = (Sha256 $HarmonySrc)
        }
        native    = @($nativeRecords)
        dll_sha256 = (Sha256 $DllSrc)
        modpack = [PSCustomObject]@{ installed=$modInstalled; replaced=$modReplaced }
    }
    Write-Json $manifestPath $mf
    if ($legacyRecord) { Remove-Item -LiteralPath $legacy -Force }

    if ($script:failures -eq 0) {
        [void]$report.Add("")
        [void]$report.Add("结论: OK —— 启动游戏后主菜单应出现「联机模式」。")
        [void]$report.Add("没出现的话，把这个文件连同游戏根目录的 IFZ.ModPack.log 一起发给作者。")
    } else {
        [void]$report.Add("")
        [void]$report.Add("结论: FAIL —— 上面有几项没通过，模组很可能不会加载。")
    }
    Write-Text $reportPath ($report -join "`r`n")
}

Say ""
if ($script:failures -eq 0) {
    Say "  完成。启动游戏即可。"
} else {
    Say "  安装有问题，详见 IFZ.ModPack\install-report.txt"
}
Say "  日志：$game\IFZ.ModPack.log"
Say "  自检报告：$reportPath"
Say "  卸载：双击 uninstall.cmd"

if ($script:failures -gt 0) { exit 2 }
} catch {
    $failure = $_
    if ($transaction) { Restore-Snapshot $transaction }
    throw $failure
}
