# Integration 24 独立只读审查

## 发现

### MEDIUM：原生测试副本仅隔离了 SaveHandler，仍共享真实用户配置和其余持久化路径

- 位置：`.hunt/full-mod-audit-136-20261205/native-ui-runtime/RedirectSaves.cs:24`、`AuditIsolation.cs:23`、`launch.ps1:8`。
- 分类：已确认的测试环境隔离缺陷，置信度高；不是已确认的生产模组存档损坏。
- 触发条件：按当前 launch.ps1 在同一 Windows 用户下启动该游戏副本。辅助安装器只重写 SaveHandler 静态构造器内的两个 persistentDataPath 调用，运行检查也仅检查 SavesDirPath；没有给其他 persistentDataPath 使用者或 PlayerPrefs 建立隔离存储。副本 app.info 仍为 `JutsuGames / Infection Free Zone`。
- 实际调用：canonical 与隔离副本的 IL 均保留 `ApplicationUtility.Init -> PlayerPrefs.GetString/SetString(LastPlayedBuildId)`，退出链 `WantsToQuit -> MarkAppClosedCorrectly -> PlayerPrefsExtension.SetBool -> PlayerPrefs.Save`；源语料对应 `decompiled/Ifz/ApplicationUtility.cs:60`、`:121`、`:155`。这部分无需用户进入设置界面。初始 welcome 的 Show 也会写 welcome.showOnStart；辅助代码调用 Hide 没有偏好写入，并不能撤销原生 Show 已经发生的写入。
- 其余文件边界：`ModPackLog.InitializeOnMainThread` 仍直接从 Application.persistentDataPath 捕获 IFZ.ModPack.log（`modpack/src/ModPack.cs:846`）；`GameplayPersistence.CacheRoots` 的模组旁文件和原生快照根也仍以该值构造（`:339`）。原生 DownloadedCitiesController 的 Awake/LoadWorkshop/Save 仍将城市列表写到真实 persistentDataPath；该城市路径是否已在本次仅菜单呈现探针中执行，未作认定。
- 影响：SAVE_ISOLATION_PASS 证明原生 Saves/TempSaves 的重定向，不能证明配置、日志或后续玩法旁文件与真实用户数据隔离。当前正常退出仍能保存共享应用偏好，后续继续玩法验收还会面对旁文件路径与被重定向原生存档根不一致的问题。没有写真实用户目录来做破坏性复现，也没有认定玩家档已损坏。
- 建议：继续原生验收前，同时隔离测试进程的用户文件根和 PlayerPrefs 存储，并在启动前验证这两个边界；独立 Windows 用户/隔离环境可保留原版程序集行为。仅不点击设置按钮、关闭模组遥测或增加 SaveHandler 检查不能补齐该边界。

## 已核对内容

### 更新器

检查实际 `DownloadWorker -> WriteApplyScript -> LaunchInstaller -> cmd -> apply-update.cmd` 链，以及 FullAuditAsyncLifecycleRegressionTests。LaunchInstaller 用固定 ASCII 脚本名与 WorkingDirectory，目录不再放进命令行；成功启动交回 Process 句柄，生产 Dispose 句柄不会终止安装进程。缺失脚本会向上抛 FileNotFoundException，下载工作线程进入失败状态。成功路径的退出码、完整字节一致和暂存删除断言仍保留。

读取并复算了 updater-final 的红绿日志口径：旧启动器 9/11，两类特殊路径实际退出 1、旧目标字节不变、暂存保留、result 缺失；只杀根进程和只等待根进程的中间方案各有一个严格目录删除失败；最终常规专项 11/11，锁定后释放恢复 2/2。报告的 53/53 是该分线最终验证记录，本审查未重跑这些进程测试。当前 AutoUpdate.cs、FullAuditAsyncLifecycleRegressionTests.cs 哈希仍与分线冻结值一致，可沿用这些针对相同行为的证据。原先 !path 一次超时未复现的事实仍保留，未把新解析缺陷冒充那次超时的已知归因。

未发现本次启动器变更的新增产品缺陷。StopInstaller 的父/子句柄等待是测试清理逻辑；没有将其当成产品脚本已经增加了某种清理机制。

### 施工原生门禁

独立项目链接当前正式 ConstructionHookContracts.cs，实际对仓库 managed 与 canonical managed 各执行一次 Verify，均退出 0，输出 13 个有体目标与完整 DropResources 具体实现覆盖。实际生产 Install 选取 9 个直接目标、2 个 Execute 和 2 个材料显示目标；DropResources 的两处目标是 PlaceableStructure 与 Building，不再是抽象 Structure 方法。

门禁的精确证明范围是编译产物的静态选择线索和原生方法体：9 个直接调用按相邻 ldstr 参数识别；4 个循环目标按类型/补丁字符串存在并检查原生 DeclaredOnly 方法体。它没有执行 Install，也没有证明控制流一定到达 Harmony.Patch、四个循环映射一一正确、Harmony 包装器生成成功或 UI 行为正确。当前源码映射正确，未将这些静态门禁边界报成当前生产缺陷。主线已有的 all-install 插桩选择记录覆盖了更强的实际安装选择契约，不能把两种证据混为一项。

### RuntimeHarness 与基线夹具

未知的单 selector 在任何已识别入口均不匹配时返回 2，不再落到全量。主线 integration-24-unknown-selector.log 记录的拼错参数为 --full-audit-baseline-only；本次只读确认守卫位于完整套执行前。命令参数仍按 Array.IndexOf 识别，所以混入已知 selector 的多参数输入会先进入已知分支；现有调用约定是单 selector，没有据此新增一项生产缺陷。

NativeCombatPacing 已从直接注入内部旧缓存，改为 SceneContext -> SquadsController -> NativeGroup -> Characters 的原生形态来源；仍通过生产 BaselineStream 生成，断言 2001 个唯一身份、21 个不超过 96 条的伤情包、伤情值及每步最多 128 次身份读取。NativeGroupPacing 保留 2001 人全量和中途移除源成员后快照仍完整的断言。相关 finally 恢复场景来源/反射字段并清解析缓存。读取主线 integration-24-baseline-flow.log 为 27 PASS / 0 FAIL；未把这种 stub 驱动的生产路径测试记为 Unity 或真人 8 人验收。

### 原生运行材料

实际 IL 语义比较覆盖 canonical 与隔离副本的全部 29,495 个方法，方法集合数量相同；仅 `System.Void SaveHandler::.cctor()` 不同，其中两处 `Application.get_persistentDataPath` 被改为 AuditUserData 字符串。比较按方法名、指令/分支目标索引、局部变量和异常处理区核对，不是仅比较 DLL 哈希。未重复反编译已有语料。该结果支持“从 canonical 读取、仅两处根路径替换”，也直接说明其余用户数据调用仍未隔离。

审查期间辅助源码增加了测试专用 GoToMenu、原生 Hide/HideRoadmap、仅当前 label 含“集成显卡”时 ResetPopup 的清遮挡步骤。它们是测试夹具操作，不能代表鼠标交互验收。主线通知已有 6 张截图被原生 welcome/GPU 弹窗遮挡，尚未计 UI 通过；CUA 捕捉返回错误窗口的活动已由主线停止。本审查不评价 Windows 工具，也未启动游戏、操作该窗口或复用那些截图声称 UI/8 人通过。

## 本次执行与来源

- 仓库：`C:/Users/Administrator/Desktop/IFZ/ifz-mod-dev`，main，HEAD `5cae287f7bdf2e16eb388861f94137c71b94a4f4`；沿用协调中的未提交修改，版本 1.3.6 不变。
- 范围：分派的更新器、正式施工门禁、selector/基线夹具和 native-ui-runtime 隔离；未重查由另一分线负责的 NetUnits 高变动复杂度。
- 自有证据：`.hunt/full-mod-audit-136-20261205/integration24-review/`。仅写本报告及该目录；未改生产或共享测试。
- 仅构建自有 IntegrationReview.csproj，net8.0，Rebuild/UseSharedCompilation=false；0 警告、0 错误，耗时 57.56 秒。未跑共享构建、全量、发布、安装或游戏进程。
- 实际 canonical 比较运行开始：2026-12-06T20:43:46.5644073+08:00；两套门禁和比较均确认退出 0。
- `construction-repository.log`、`construction-canonical-v2.log`：两套实际门禁。`native-isolation-il-v2.log`：全部方法比较、未隔离 API 调用和城市持久化方法 IL。第一次 cmd 带空格参数引用被执行包装层错误传递，产生的 native-isolation-il.log / construction-canonical.log 保留为启动失败记录，不计行为结果；改用 PowerShell 参数后才取得有效证据。

重现：

```powershell
& tools/dotnet-sdk/dotnet.exe build .hunt/full-mod-audit-136-20261205/integration24-review/IntegrationReview.csproj -t:Rebuild -c Release -p:UseSharedCompilation=false -v:q
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/integration24-review/bin/Release/net8.0/IntegrationReview.dll compare . 'D:/SteamLibrary/steamapps/common/Infection Free Zone/Infection Free Zone_Data/Managed/Ifz.dll' 'D:/IFZ-Audit-136-20261206/Infection Free Zone_Data/Managed/Ifz.dll'
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/integration24-review/bin/Release/net8.0/IntegrationReview.dll gate . binaries/managed modpack/bin/IFZ.ModPack.dll
& tools/dotnet-sdk/dotnet.exe .hunt/full-mod-audit-136-20261205/integration24-review/bin/Release/net8.0/IntegrationReview.dll gate . 'D:/SteamLibrary/steamapps/common/Infection Free Zone/Infection Free Zone_Data/Managed' modpack/bin/IFZ.ModPack.dll
```

## 受核对哈希

| 输入 | SHA256 |
|---|---|
| AutoUpdate.cs | F7764A86FFA1EE54995957DD97C37C97763D55259615D35B54C0ACE3CE8D2F3F |
| FullAuditAsyncLifecycleRegressionTests.cs | 0E4A91D9320B58643806FAA60B9E7CC8A580BD4E386B37C122E9CA784881955C |
| NetConstructionOrders.cs | F4D9DD7319A459E1ED8EE0AD12C9345C7F7E8853BC78E194AFBDD4045A80A790 |
| FullAuditBaselineFlowRegressionTests.cs | 21729F54170D75AA5D0F33E32AE1ABDEECB7BC54DCCD9AA229175C10E51B1FBA |
| RuntimeHarness.cs | C11C08EA983355E4704699FCD80E466562280FEB9C5C71781352436794C44577 |
| 正式模组编译产物 | C5BCB96E9CFE5FD1F2D8DB4494E2AF7A4DB1EA20A59A5049823EF3D6A69562EA |
| canonical Ifz.dll | 2A8ED95F452D2E391DA975FCD08E4FF61B70A8CDB368F9CFB643EBE062626345 |
| 隔离副本 Ifz.dll | BB3E0B9456699399B3F1B5C6931D3F8878D7657C18D59C66B5771419970ACD2C |
