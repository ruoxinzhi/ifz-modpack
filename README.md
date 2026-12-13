# IFZ ModPack

**N 网上的英文名：`Co-op muster-ifz`。** 国内找的话直接搜 `muster-ifz`——带连字符这串
是唯一的，搜「IFZ 联机」翻出来的是别人家的多人大改。中文怎么叫随意，认这串字符就不会错。

《Infection Free Zone》的整合向模组：把原版偏单调的生存循环补上噪声、感染、士气、契约、天气、
物流、建设、派系对抗等层次，并附带一套八人联机。

> **需要正版游戏。** 本仓库不包含游戏本体文件、美术资源或反编译源码。
> 安装器只做四件事：放两个 DLL（模组本体 + Harmony 依赖）、往两个清单 JSON 里登记、
> 铺一份配置、再写一份自检报告告诉你装没装好。

## 安装

1. 从 [Releases](https://github.com/ruoxinzhi/ifz-modpack/releases) 下载 `IFZ.ModPack-v*.zip`
2. 解压，**先退出游戏**
3. 双击 `install.cmd`

没自动找到游戏目录的话，把 `Infection Free Zone` 文件夹拖进窗口回车即可。
不需要 Python，不需要 BepInEx，不需要手动改任何文件。

装完打开 `游戏目录/IFZ.ModPack/install-report.txt` 看一行「结论: OK」就说明装好了；
每一项都是可核对的，不通过会写明哪一步没过。

两个 DLL 落在 `Infection Free Zone_Data/Managed/`（`IFZ.ModPack.dll` 和原版游戏不自带的
`0Harmony.dll`），`IFZ.ModPack/` 里只有你的配置。**所以「IFZ.ModPack 文件夹里只有一个
modpack.json」是正常的**，模组本体不在那儿。

> N 网只是多开一个入口，包跟这里同一份。上不去就用 Releases，不用等搬运。

**卸载**：双击 `uninstall.cmd`，它会把改动过的清单还原、删除 DLL。
配置目录 `IFZ.ModPack/` 会保留（想彻底清掉自己删）。

## 更新

**[1.3.8 更新说明与升级方式](docs/RELEASE-1.3.8.md)** 涵盖联机选路、进房与重连、地图显示、建筑同步和多人性能。房主与客人请使用同一份正式版 DLL。装过同号测试版的玩家请手动安装正式包。

[1.3.7.1 更新说明](docs/RELEASE-1.3.7.1.md) 涵盖本机身份凭据失败、
满房时老玩家无法重连，以及城市加载失败回菜单后无法再次加入的问题。
[1.3.7 更新说明](docs/RELEASE-1.3.7.md) 涵盖存读档资源恢复、大厅搜索、联机入口与事件结算。更早版本的说明见
[1.3.6 更新说明](docs/RELEASE-1.3.6.md)，覆盖感染者显示、
高人口性能、独立殖民地与换房、存读档、外交争夺、聊天和原生 UI。
其他长期资料统一从 [文档索引](docs/README.md) 进入，不再按每轮审计分别翻找。

装好之后不用再手动下包。主菜单起来几秒后，模组自己去 GitHub 问一次最新版本，
有新的就弹窗问一句：

- 点「现在下载」→ 下完校验，**退出游戏时**把新 DLL 换进去，下次启动生效。
  正在玩的这一局完全不受影响（进程活着的时候 DLL 是锁住的，所以只能在退出时换）
- 点「这个版本先不更新」→ 这个版本不再打扰，下一版照样会问
- 只在主菜单检查。开着游戏的时候只会有一行 HUD 提示，不会弹窗打断你
- 打了一局退回来会重新查一次，不用重启游戏才会看到新版本

自动更新只换 DLL，配置和安装器脚本不动。**完全关掉**：把 `IFZ.ModPack/modpack.json` 里的

```json
"Update": { "Enabled": false, "Repo": "ruoxinzhi/ifz-modpack", "DelaySeconds": 6.0 }
```

`Enabled` 改成 `false` 即可，之后不会再发起版本查询。

> **1.3.1 之前的版本没有更新器。** 如果你之前手动装过 1.3.0 或更早的包，它不会自己升上来，
> 得再手动装一次 1.3.1；从 1.3.1 往后才是自动的。
>
> **1.3.2 及更早的包漏了 Harmony 依赖**，装完主菜单不会有「联机模式」，而且它自己修不好
> ——模组代码根本没跑起来，更新器也没机会运行。装过老版本的话，下载新版 zip 跑一次
> `install.cmd` 即可，配置会保留。

## 联机

1. 主菜单点「联机模式」
2. 房主选择「创建房间」，填好房间名后正常开局或读档，进入城市后复制邀请
3. 客人在「查找房间」搜索房间号或房间名，点击「加入」。收到中转码、Steam ID 或 IP 地址时用「直接加入」
4. 完整同步后，回归玩家恢复原殖民地；新玩家用原生界面选择并确认自己的总部

大厅服务器是公开的目录服务，不需要自己开端口。没有公网 IP 也能连——走中转隧道。
最多 8 人（含房主）。
离房玩家保留殖民地，新玩家使用独立身份补位；正式同盟需要双方确认。

也可以完全不用大厅：同一 WiFi 会被自动发现，或者手填对方 IP + 端口。

## 遥测与隐私

测试期会收集运行日志用于排查问题，启动时弹出的窗口就是告知这件事。

**收集**：错误与警告、各功能层是否挂上、联机各阶段（连接/握手/断线/重连）、
环境信息（操作系统、CPU 核数、内存、显卡、分辨率、Unity 与游戏版本）。

**不收集**：用户名、电脑名、完整 IP、Steam ID、房间名、存档内容、聊天、任何截图。

**脱敏在客户端完成**：用户目录、IP 只留前两段、Steam ID 全部替换，发出去之前就擦掉，
不依赖服务器再处理。

**关闭方式**：在 Steam 游戏库里右键《Infection Free Zone》→ 管理 → 浏览本地文件，
打开 `IFZ.ModPack/modpack.json`，把：

```json
"Telemetry": { "Enabled": false, "Endpoint": "" }
```

存盘即可，不用重启游戏。关掉后不再发起任何网络请求，主菜单也不会再弹告知窗口，
但仍会在本地写 `IFZ.Telemetry.jsonl`，方便你自己取证。

详见 [docs/TELEMETRY.md](docs/TELEMETRY.md)。

## 出问题了怎么排查

| 现象 | 先看 |
|---|---|
| 主菜单没有「联机模式」 | `IFZ.ModPack/install-report.txt` 的结论行；再看 `Managed/` 里 `0Harmony.dll` 在不在（老包漏过这个） |
| 游戏起不来 / 没生效 | `游戏目录/IFZ.ModPack.log` 有没有 `bootstrap:` 那行 |
| 某个功能没反应 | 日志里 `ready \| overrides=… net=…` 那行，对应层的数字是 0 就是没挂上 |
| 联机连不上 | 日志里找 `net.drop`，它带失败阶段（Linking / Handshaking / Active） |
| 弹窗没出现 | 日志里 `telemetry notice` 那行，`skipped: native popup unavailable` 表示弹窗接口不可用 |
| 没提示更新 | 日志里找 `update:`，`弹窗不可用`／`检查失败`／`玩家跳过` 都写在这一行 |

日志默认在游戏目录根下，文件名 `IFZ.ModPack.log`。
反馈问题时把它一起发来就够了——它已经脱敏。

## 从源码构建

```bash
python modpack/tools/compile.py          # 编译出 modpack/bin/IFZ.ModPack.dll
python modpack/tests/run_regression.py   # 全量回归（需要离线 .NET SDK）
python modpack/tools/build_release.py    # 打 dist/IFZ.ModPack-v*.zip + 裸 DLL
```

发布时两个产物都传：[Releases](https://github.com/ruoxinzhi/ifz-modpack/releases) 里的裸 `IFZ.ModPack.dll` 是游戏内更新器优先取的
（不用解包），zip 留给第一次装的人。仓库改名的话记得同步 `modpack.json` 里的 `Update.Repo`，
否则更新器会一直查一个不存在的仓库。

离线构建依赖 `modpack/tests/UnityStubs.cs` 里的 Unity 桩，因此不需要安装游戏也能跑测试。
安装器在 `modpack/install/release/`，打 zip 时会带上。

## 目录

```
modpack/src/       模组源码（C#，Harmony patch）
modpack/config/    默认配置与预设
modpack/data/      生物群系覆盖数据（由游戏配置派生，构建必需）
modpack/tools/     构建、打包、离线布局预览
modpack/tests/     离线回归与 UI 布局检查
modpack/install/   安装器（含 PowerShell 一键安装）
docs/              发布、兼容、UI、联机、遥测和维护索引
```

## 已知限制

- 联机要求双方 mod 版本与游戏版本**完全一致**，差一个补丁号也会拒绝
- 自动更新只换 DLL：安装器脚本和默认配置不会跟着变，要那些就重新下 zip 跑一遍 `install.cmd`
- 1.3.2 及更早的包缺 Harmony 依赖，装完不生效，必须手动重装一次新版
- 每条中转隧道服务一位客人，房主为最多 7 位客人预留中转隧道
- UI 只有中文
- 生物群系覆盖只对「性能优先」预设生效，完整预设用原版数据

## 授权

[GPL-3.0](LICENSE)。这意味着：你可以自由使用、修改、分发，但**分发修改版时必须同样开源**。

游戏本体、美术资源与引擎代码版权归原作者所有，不在本许可证范围内。
