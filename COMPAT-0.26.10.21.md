# 游戏 0.26.10.21 兼容性修复（2026-11-21）

适用对象：游戏 `0.26.7.30 BETA` → `0.26.10.21 11 BETA`（Unity 版本不变，仍是 6000.0.26f1）。
这次 mod 版本升到 **1.1.0**：联机握手会同时比对 mod 版本和游戏版本，所以两边必须都更新。

## 一、游戏这次改了什么（只列 mod 用到的）

把新旧版本的 `Ifz.dll` 逐成员比对，再比对 mod 引用到的方法体，结果如下。

| 游戏改动 | 对 mod 的影响 | 处理 |
|---|---|---|
| `MainResourcesContainer(..)` 构造函数中间插入了 `EconomyConfig` | 联机客机钱包建不起来，客机的建造/接管/生产全部退回"钱包未就绪" | 构造参数改为**按参数含义填充**（配置从游戏配置表取，int=容量，bool=false），不再按位置 |
| `StockroomsController` 新增 `_workersConfig`，`CanStoreResource` 会读它 | 钱包外壳（未初始化对象）里这个字段是 null，生产/采集/拆解前的库容检查会抛空引用 | 外壳补齐所有配置字段（优先从房主的真实库房复制），绑定后自检一次，自检失败就拒绝启用并写明原因 |
| `AddCreationRequestAtStructure(..)` 末尾新增 `bool duringTraining` | 房主执行客机的招兵单时参数个数不对，每次都失败 | 参数按含义映射；客机把"按的是哪个按钮"作为可选尾字节发给房主；旧客机发来的单子会自动推断 |
| `ProductionWork.CanExecute` 新增"温度效率 < 0.001 就停工"；新增 `IsTooColdToFarm/IsTooHotToFarm`（冬季/干旱提示） | 节气的霜冻惩罚在极端情况下会让原本能干活的农田直接停工；还会额外触发原生提示 | 节气只减速、不会单独让农田停工；原生冬季/干旱提示保持游戏原本的判断（`SolarTerms.AffectNativeFarmAlerts` 可改） |
| 天气改用 `WeatherController.CurrentTemperature`（天气切换时逐渐过渡） | mod 读的是目标天气的温度，和游戏实际用于农业的温度在过渡期对不上 | 优先读 `CurrentTemperature`，旧版本再回退到 `CurrentWeather.temperature` |
| 建造检查新增 `IsInWater`（物理检测真实水体），和原来的"地面水域"检查共用同一个 `InWater` 原因 | 打开 `IgnoreWater` 后连湖面上也能建 | 新增 `Build.IgnoreDeepWater`（默认关）；`IgnoreWater` 保持原来的含义 |
| `GetProfitPairs` 现在每个工作 tick 都会被 `CanExecute` 调用 | 节气产量补丁调用次数大增 | 构造函数缓存、农田类型判断缓存 |

## 二、顺带发现并修掉的老问题（旧版本上同样存在）

| 问题 | 后果 | 处理 |
|---|---|---|
| 钱包用的配置类型名是猜的（`"CharactersConfig"` 等），和游戏真实全名一个都对不上 | 原生钱包**从来没建成过**，一直在用内存账本 | 不再按类型名找配置，直接从构造函数的参数类型拿 |
| `res_medicines` 不是游戏里的资源 ID（应为 `res_drugs`） | 药品走不了原生库房，悄悄退回账本；区域特产、送物资里的药品无效 | 改为 `res_drugs`；旧存档里的 `res_medicines` 读取时自动映射 |
| `NetTreasury.Unbind()` 之后类型缓存没清 | 同一进程里重载或第二次联机时钱包永远建不起来 | Unbind 会重置所有座位和类型缓存 |
| 5 处反射类型名在任何版本都不存在 | 对应功能从来没运行过 | 改成真实全名（旧名保留为备选）：`Gameplay.ObjectsSearching.IObjectsContainer`（建筑同步）、`GameInput.Interfaces.ICursor`（客机输入保护）、`Gameplay.Trading.VendorConfig`（**交易定价层，之前一直是原版价格**）、`MapTiler.TilesGridController`（选城计时日志）、`Gameplay.Vehicles.VehicleType` |
| 构造出来的容器挂在 `TimeController` 的静态事件上，丢弃后不会释放 | 内存泄漏，旧钱包还会继续跑每日结算 | 丢弃容器前先从所有静态事件上摘掉 |
| `build.ps1` 写死了旧路径，引用也比 `compile.py` 少（缺 `Ifz.dll` 等） | PowerShell 构建会失败 | 改为按脚本位置定位，引用和内嵌资源与 `compile.py` 一致 |
| 安装器默认游戏目录是 `D:\games\...` | 不带 `--game` 就装错地方 | 依次尝试 `%IFZ_GAME%` 和常见 Steam 库路径 |

> 注意：交易定价层和建筑同步这次是**第一次真正生效**。如果觉得交易价格变化太大，可以在 `modpack.json` 的 `Trade` 段调整 `SaturationPenalty` / `UnstockedPremium`，或者设 `Enabled=false`。

## 三、以后游戏更新时怎么防

1. **`VersionGuard` 更严格**：除了检查类型名，还会检查钱包构造函数、招兵入口、农业和天气接口能不能用。接口有变化时**每次启动**都会在日志和 HUD 上提示，不再只提示一次就消失。
2. **`modpack/tools/compat_check.py`**：纯 Python，不需要 .NET。它直接读游戏程序集，检查：
   - `modpack.json` 里的所有反射目标是否还在；
   - 源码引用的 319 个游戏成员，签名和 `compat-baseline.json`（0.26.10.21）相比有没有变化；
   - 哪些 `FindType("...")` 在当前版本里找不到。
   这个检查也接进了 `run_regression.py`。
3. **`tools/refresh_game.py`**：游戏更新后运行一次。它会把旧的 `binaries/managed`、`decompiled` 重命名保留，复制新 DLL、重新反编译、重建索引，然后输出新旧 API 差异并跑兼容检查。

## 四、操作步骤

```
python tools\refresh_game.py                 # 同步新版 DLL + 反编译（ILSpy 那步较慢，可加 --no-decompile）
python modpack\tools\compile.py              # 编译 IFZ.ModPack.dll
python modpack\tests\run_regression.py       # 回归测试（含 C# 运行时测试和兼容检查）
python modpack\install\install.py --force    # 安装（自动找到 Steam 库里的游戏）
```

进游戏后检查 `%USERPROFILE%\AppData\LocalLow\JutsuGames\Infection Free Zone\IFZ.ModPack.log`：
- `game build 0.26.10.21 11 BETA (verified)`
- 没有 `game update check: ... 接口已变化`
- 联机时有 `treasury: native purse ready for ...`（没有 `purse self-test failed`）

## 五、还需要实际进游戏确认的

所有改动都是基于程序集的静态分析，加上离线测试桩验证的，还没在真实游戏里跑过。以下几项最需要实测：
- 联机客机建造一次、生产一次，确认扣的是客机自己的钱包；
- 客机在自己的兵营分别按"创建小队"和"技能训练确认"，房主那边都能排上训练；
- 冬天/霜冻时农田不会因为 mod 停工，原生的"太冷无法耕种"提示和不装 mod 时一致；
- 交易界面的报价（交易定价层第一次生效）。

## 六、升级复核发现的既有缺陷（1.2.1 修）

升级复核用的是新版 DLL 元数据 + 重新反编译的语料（`decompiled/` 之前误留旧快照，
本次已归档为 `decompiled-stale-0.26.7/` 并重跑 `tools/decompile_all.py`，6342 个 .cs）。
下面四条都不是 0.26.10.21 引入的回归，而是复核时顺带坐实的既有缺陷：

1. **失血 tick 走原生 `Health.SubtractHp`** → 每帧触发 `OnHealthSubtracted`，
   `MedkitConsumer.HandleHpSubtracted` 没有冷却，持续流血时几秒内抽干小队 `res_drugs`，
   同时把 `LastDeathReason` / `LastDamageDealingWeapon` 覆写成 Enemy/null，
   污染成就、埋点、事件目标计数与随身掉落判定。
   改为 `Health.SetHp` 写血量，归零时 `Health.Kill(reason)`，两者都不触发上述副作用。
2. **`Structure.StateMachine` 是字段**（`Structure.cs:100`），代码用 `GetProperty` 取 → 恒为 null，
   客机建好的建筑永远停在 Constructing。改为 `GetField`。
3. **`AdjustToTerrain` 只声明在 `PlaceableProductionObject`**（`:109`），
   在基类 `Structure` 上 `GetMethod` 恒为 null → 客机建的农田/矿场/塔楼不贴地形。
   改为按工厂返回实例的真实类型解析。
4. **状态枚举里没有 `Constructed`**，真实成员是 `Completed`；且
   `ChangeTo(StructureStateType, bool silently = false)` 有两个参数，反射不吃默认值。
   旧代码按「参数个数 == 1」匹配 → 永远绑定不到，即使绑定也会在 `Enum.Parse` 抛异常
   被 catch 成 `build failed` 提示。改为按首参类型匹配、传 `silently: true`、用 `Completed`。

另外：`NetLabor` 用旧名字 `Gameplay.Units.Character`（新版是复数
`Gameplay.Units.Characters.Character`）且无回退，`Bind()` 直接失败，
工人查找恒为空 → 工地永远没有进度。`compat_check.py` 过去把「首选 FindType 名解析不到」
只当 warn，且 fallback 按名字全局豁免，正好把这个裸用一起放过；现在两条都改成计入错误。

回归 Stage 86（宿主 3 条，直接驱动一次失血 tick）+ Stage 87（源码契约 2 条），
全量 384/384。
