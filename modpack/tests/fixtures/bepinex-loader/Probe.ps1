param([string]$GamePath, [string]$PluginPath)
$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Infection Free Zone_Data/Managed'
[void][Reflection.Assembly]::LoadFrom((Join-Path $managed 'UnityEngine.CoreModule.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $managed 'UnityEngine.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $GamePath 'BepInEx/core/BepInEx.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $PluginPath 'IFZ.ModPack.dll'))
$adapter = [Reflection.Assembly]::LoadFrom((Join-Path $PluginPath 'IFZ.ModPack.BepInEx.dll'))
$plugins = @($adapter.GetTypes() | Where-Object {
    [BepInEx.BaseUnityPlugin].IsAssignableFrom($_) -and
    $_.GetCustomAttributes([BepInEx.BepInPlugin], $false).Count -eq 1
})
if ($plugins.Count -ne 1) { throw 'Expected exactly one discoverable plugin' }
$type = $plugins[0]
$meta = $type.GetCustomAttributes([BepInEx.BepInPlugin], $false)[0]
if ($meta.Version -ne '9.8.7') { throw 'Adapter version did not come from its actual plugin assembly' }
if ($meta.GUID -ne 'ifz.modpack.adapter') { throw 'Unexpected plugin identity' }
$plugin = [Activator]::CreateInstance($type)
$awake = $type.GetMethod('Awake', [Reflection.BindingFlags]'Instance,NonPublic')
if (-not $awake) { throw 'Missing Unity Awake lifecycle entry' }
[void]$awake.Invoke($plugin, $null)
if ([IFZ.ModPack.ModPackBootstrap]::Calls -ne 1) { throw 'Native bootstrap was not invoked exactly once' }
Write-Output 'BOOTSTRAP: PASS version=9.8.7 calls=1'
