# 运行时遥测

用来回答一个问题：**玩家那边到底发生了什么。**

没有它，一条「装了没用」「连不上」「掉线了」的反馈，只能靠猜。有了它，同一句话会变成
「`net.drop` phase=Handshaking reason=version mismatch，mod 版本 1.3.0 vs 1.3.0+game 0.26.9」——
可以直接修。

## 一、收什么

只收**能判定问题**的字段：数字、枚举名、布尔。

| 类别 | 事件 | 关键字段 |
|---|---|---|
| `boot` | `start` / `stop` | 端点数量、是否启用、退出时队列剩余 |
| `layer` | `applied` | **每一层的钩子数**（0 = 装了但没生效）、profile、frameHooks |
| `lobby` | `register.ok` / `register.none` | 几台大厅收下、房间号长度（不上报房间号） |
| `net` | `host.listening` | 端口、座位数、Steam 可用、大厅开关 |
| `net` | `host.listen-failed` | 端口、失败原因（端口被占最常见） |
| `net` | `join.direct` / `join.relay` / `join.steam` | 地址前两段、端口、尝试次数 |
| `net` | `join.relay-failed` | 试了几台、每台的原因 |
| `net` | `link.up` / `drop` | 角色、**失败阶段**、原因、是否已经 Active |
| `net` | `reconnect.ok` | 用了几次重连 |
| `log` | `warn` / `error` | 消息前 320 字（已脱敏）、异常链的类型与消息 |

环境快照只在启动时发一次：

```
os / os_family / cpu / cores / mem_mb / gpu / gpu_mb
unity / game / lang / platform / screen / screen_dpi / fullscreen
mod / proto / net{direct,relay,steam,fail,drops}
```

## 二、不收什么

写死在代码里，不是靠配置：

- 用户名、电脑名、Windows/macOS/Linux 的家目录
- 完整 IP（只留前两段：`203.0.x.x`，够定位运营商和地区，定位不到机器）
- Steam64 ID
- 房间号、房间名、token
- 键名以 token / secret / pass(word|wd) / pwd / api_key / auth(orization|orized) / code 结尾的 `键=值`（`access_token=`、`password=`、`api_key=`、`error_code=` 等）
- `Authorization:` 头、`Bearer` / `Basic` 凭据，以及 JWT（`eyJ…` 三段式）
- 存档内容、聊天、玩家起的小队名、城市名
- 任何截图或文件

`Telemetry.Scrub()` 在**入队之前**执行——日志一旦发出去就收不回来，不能指望服务器再擦一遍。
脱敏只认 `=` 作分隔符，并且要求键名以敏感词结尾，所以 `author=bob`、`exit code: 1`、`basic authentication failed` 这类普通诊断文本保持原样。
服务端收到后会再擦一次 IP，因为不能假设客户端可信。

## 三、怎么关

`modpack.json`：

```json
"Telemetry": { "Enabled": false, "Endpoint": "" }
```

关掉后：

- 不再发起任何网络请求
- **仍然**写本地 `IFZ.Telemetry.jsonl`，方便你自己取证或手动发给我

想完全不留文件，把 `Enabled` 关掉之后再删掉 `%USERPROFILE%\AppData\LocalLow\<公司>\<游戏>\IFZ.Telemetry.jsonl`。

## 四、数据去哪了

客户端把事件攒成一批（约 60 秒或攒够 8 条），**在后台线程** POST 到联机大厅：

```
POST /api/telemetry
{"v":1,"session":"8f3a...","env":{...},"events":[...]}
```

多台大厅逐个尝试，任意一台收下就算成功。全部失败就留在队列里等下一轮，
队列满了丢最旧的（上限 400 条）。

服务器按 `天/会话` 存成 jsonl：

```
telemetry/2026-11-28/8f3a1c2d9e4b7f60.jsonl
```

保留 14 天，到期自动清理。单 IP 每分钟最多 20 次，单包最多 160KB。

## 五、怎么看

```bash
# 最近 7 天的分布：版本、系统、语言、事件、错误、断线原因、0 钩子的层
curl http://<大厅>/api/telemetry/summary?days=7

# 某个会话的完整事件流（复现一整局）
curl http://<大厅>/api/telemetry/<session>

# 接收计数与拒绝原因
curl http://<大厅>/api/telemetry/stats
```

`summary` 里最该看的四块：

| 字段 | 说明 |
|---|---|
| `layer_zero` | 哪些层的钩子数是 0——直接等于「这个功能没生效」 |
| `drop` | 断线集中在哪个阶段、什么原因 |
| `error` | 错误按 `类别.事件` 聚合，一次改动引入的新错误会立刻冒头 |
| `mod` / `game` | 版本分布，用来判断「是不是版本不一致」 |

## 六、噪音是怎么压掉的

三个上限，破一个这套系统就会变成负担：

1. **同名事件 60 秒最多 3 条**（`MaxPerEvent`）
2. **日志转发按消息形状去重**：`port 7777` 和 `port 7788` 算同一个 key
3. **队列 400 条上限**，超了丢最旧

`error` 级别**不走**上面三条：它当场触发一次上传。崩溃之后等不到下一个周期。

## 六点五、运维面板

服务器上开一个网页就能看全部状态，不用 SSH、不用记端点：

```
http://<大厅>/admin
```

第一次打开会问令牌。令牌来自服务器的 `IFZ_ADMIN_TOKEN` 环境变量，
或者 `rooms.json` 同目录下的 `admin.token` 文件（写文件即可生效，不用重启）。
令牌存在浏览器本地，之后不再问。

**面板里能干什么**

| 页 | 内容 |
|---|---|
| 概览 | 房间/中转/带宽/线程/拒绝数；链路分布（直连·中转·Steam）；**哪一层的钩子数是 0**；断线原因排行 |
| 房间 | 实时房间表，按名字或房间号过滤；显示真实 IP 和端口（运维要看这个） |
| 遥测 | 版本分布、系统分布、错误 Top、会话表；点「详情」看某个玩家的完整事件流，可按级别筛；一键下载整天或单个会话 |
| 日志 | `supervisor.log` / `lobby.log` 尾部，可选行数，可下载 |

面板是**内联在 `lobby_server.py` 里**的单文件页面：没有构建步骤、没有第二个文件要同步、
守护自更新时会一起带走。

**安全**：没配令牌时 `/admin` 直接 403；所有 `/admin/api/*` 与下载端点都要令牌；
日志读取只认四个白名单文件名（`supervisor.log` / `lobby.log` 及其 `.1`），
不会变成任意文件读取。

## 六点六、断网也不丢数据

上传失败时，这一批事件会写进 `IFZ.Telemetry.pending.jsonl`：

- 下一次启动会**先补传**这些积压，再发新事件
- 失败按 5 → 15 → 60 → 300 秒退避，不会每帧重打
- 成功一次就删掉 pending，并从退避表第一步重新开始
- pending 最多 512KB，超了丢最旧的一半

所以玩家在没网的地方玩了两小时、之后联网，那两小时的数据仍会到。

## 七、当前覆盖不到的

诚实写在这里，免得以为日志里有就等于查过了：

- **渲染与美术**：粒子、贴图、字体回退是否出方块，只能靠截图
- **输入与焦点**：按钮点不动、输入框不吃键，日志看不出来
- **帧率曲线**：只有 `frameHooks` 的数量，没有实际帧时间序列
- **服务端视角**：玩家掉线在服务器那边长什么样，目前只有 `/metrics` 的聚合数

这几项如果要补，下一步是加一个「帧时间直方图」事件和一个「UI 交互失败」事件，
它们都需要先确定采样成本。
