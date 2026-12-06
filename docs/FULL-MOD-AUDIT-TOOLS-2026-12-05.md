# 全模组审计：配置、安装与交付工具

## 范围与操作边界

对应总范围 A02、A19、A20、A21、A22。审查完整工具入口、真实消费方、失败前副作用、重装/卸载、版本来源、预设再生成、服务端消息边界与持久化。只在临时合成游戏树执行安装测试；不发布、不部署、不操作真实游戏目录，不读取凭据或访问远端。测试通过只覆盖实际断言，不代替游戏验证。

## 跟踪文件清单

| 文件 | 职责 | 当前状态 |
|---|---|---|
| NET-SETUP.bat | 网络设置启动入口 | 已读；退出码与参数继续 |
| modpack/deps/extract.py | Harmony 依赖解包 | 完整已读；只处理本地 nupkg，未执行解包 |
| modpack/install/install.cmd | 开发安装入口 | 已读；与 Python 联查 |
| modpack/install/install.py | 开发安装/卸载/校验/事务 | 完整已读；卸载修复3项专项与既有46项通过；BepInEx入口缺陷待修 |
| modpack/install/release/install.cmd | 发行安装入口 | 已读；与 PowerShell 联查 |
| modpack/install/release/install.ps1 | 发行安装/卸载/备份台账 | 完整已读；9项新增失败/恢复专项与既有24项通过 |
| modpack/install/release/uninstall.cmd | 发行卸载入口 | 已读；与 PowerShell 联查 |
| modpack/install/selftest.py | 合成游戏开发安装回归 | 完整已读、46/46实跑；不能检测BepInEx实际加载 |
| modpack/install/selftest_release.py | 合成游戏发行安装回归 | 完整已读、24/24实跑；本批另补9项失败/恢复 |
| modpack/tests/run_regression.py | 项目完整回归门禁 | 已追入口、安装/编译/清单/发行/服务器调用；全3719行断言有效性未逐条完审 |
| modpack/tests/test_compat_check.py | 兼容门禁测试 | 完整已读、3/3实跑 |
| modpack/tests/test_live_log.py | 日志验收工具测试 | 完整已读、6/7实跑；候选DLL与旧清单哈希不一致由最终清单刷新解决 |
| modpack/tests/test_lobby_room_identity.py | 大厅身份测试 | 完整已读、真实HTTP3/3实跑 |
| modpack/tests/test_native_contract_gate.py | 原生合同门禁测试 | 完整已读、2/2实跑 |
| modpack/tests/test_net_setup.py | 联机设置工具测试 | 完整已读；本批未重跑，缺少I/O拒绝/恢复测试 |
| modpack/tools/build.ps1 | 构建包装 | 完整已读并与compile引用/参数/资源核对；本分线不并发编译 |
| modpack/tools/build_manifest.py | 发布清单及证据摘要 | 完整已读；旧报告冒充新候选、编译/预设证明失真已修验，最终报告由主会话生成 |
| modpack/tools/build_presets.py | 配置/数据/预设生成 | 已读声明与生成/验证/biome边界；4/4输出结构一致、validate零错误；玩法数值中段未逐项深审 |
| modpack/tools/build_release.py | 依赖校验与发行包 | 完整已读；依赖读取失败退化/打包原子性尚待边界测试 |
| modpack/tools/check_live_log.py | 真实日志验收 | 完整已读；修复host缺监听却返回成功；新专项通过 |
| modpack/tools/compat_check.py | 原生类型/字段/IL契约门禁 | 主要解析/签名/比较与main已读；复杂元数据/异常输入边界未全覆盖 |
| modpack/tools/compile.py | 真实插件编译 | 完整已读；错误码传递/资源/引用与PS包装一致，最终编译由主会话串行 |
| modpack/tools/extract_fields.py | 原生配置索引生成 | 完整已读；跨语料同名配置选择仍需专项核对 |
| modpack/tools/lobby_server.py | 大厅/遥测/运维/中转 | 函数/路由已读；中转并发/容量、来源IP、遥测结构边界已修验；HTML交互及所有持久化故障未全验 |
| modpack/tools/net_setup.py | 本地联机配置 | 完整已读；备份/写盘/启动失败链尚待失败测试 |
| modpack/tools/ui_game_preview.py | 游戏预览辅助 | 部分解析/输出已读；全部表达式与布局假设尚待核对；未生成预览 |
| modpack/tools/ui_preview.py | 预览启动包装 | 完整已读；指向生产C# UI检查，本分线不运行构建 |
| modpack/config/modpack.json | 默认全功能配置 | 结构与make_config完整比较一致、字段验证通过；所有玩法数值含义未全验 |
| modpack/config/profiles/hardcore.json | 硬核预设 | 同上 |
| modpack/config/profiles/performance-first.json | 性能预设 | 同上 |
| modpack/config/profiles/vanilla-plus.json | 原版增强预设 | 同上 |

## 发现与验证

### T01 发行安装失败留下半安装状态

- 路径：安装输入 → DLL复制 → Harmony → 两份启动JSON → 配置 → 台账/报告。旧脚本只预检两份DLL；缺配置、names/types错位与后段Windows共享锁都在修改前面文件后失败，没有事务。玩家得到可加载却无可靠卸载账本的混合版本。
- 先验证所有输入、启动清单数组及恢复备份，再对本次负责的有限文件拍快照；任何后段异常恢复原内容和元数据、删除本次新增文件及空目录。没有复制整个游戏目录；快照只涉及插件/依赖与小JSON，单次副本量随包体大小（当前远小于32MiB）变化。
- 真实临时游戏树红测：缺配置、错位数组、持有原生启动JSON只读共享锁，均出现残留。修复后各项拒绝/恢复通过。

### T02 卸载预演实际执行删除

- 两套安装器都接受DryRun参数，卸载分支没有消费此参数。发行脚本和开发Python路径均实际删DLL和台账。
- 两条卸载路径现在完成只读预检后报告计划并返回。真实合成树对比覆盖整个已安装文件集合，前后哈希相同。

### T03 卸载越过安装器拥有的文件

- 发行脚本总是覆盖/删除预先存在的IFZ.ModPack.dll，没有像Harmony一样记录来历。新台账补充installed/replaced及独立原件备份，重装保留第一份原件，卸载恢复。
- 开发BepInEx卸载对plugins与整个运行配置目录递归删除；用户配置和未记账的用户文件一并丢失。现在复用账本准备/恢复路径，只处理记录的文件，保留运行目录、配置及未记录文件。
- 真实旧DLL→安装→重装→卸载原字节恢复；BepInEx配置/用户文件保留专项通过。

### T04 启动清单恢复抹掉后来安装的mod与新游戏模块

- 发行卸载总把.ifz-backup整份覆盖回去；备份还永久保留并被后续安装继续复用。第三方新增启动项被清掉，游戏更新后第二轮卸载还会回退旧清单。
- 现在比较当前结构与本轮预期安装结构：没有外部变化时字节级恢复原件；存在其他变更时只移除本安装器新增的程序集/启动项。成功卸载后移除已经完成恢复职责的本轮启动备份，下一次安装取新的原生基线。损坏备份在任何删除前拒绝。
- 后加ThirdParty.dll/初始化项及“卸载→原生清单更新→再安装卸载”均先红后绿。

### T05 复制游戏后的绝对台账仍能删除原安装

- 开发安装台账持有绝对dst/backup路径。把游戏目录移到另一位置后按新目录卸载，旧实现仍对旧路径unlink。
- 现在在任何副作用前解析每个目标，要求目标归属当前游戏根、备份归属当前安装备份根；越界/旧目录台账整批拒绝，保留台账供明确恢复。开发卸载同时纳入既有安装事务，I/O失败由同一恢复机制处理。
- 临时“新游戏目录持有旧目录台账”红测曾删旧DLL；新路径拒绝且旧DLL/台账保留。

### T06 安装路径中的方括号被当作通配符

- Find-Game、检测、复制/删除等使用PowerShell默认Path语义。真实存在的player [1] ! path被判不存在。
- 文件链路统一LiteralPath，目录创建使用IO.Directory。实际带空格、方括号、感叹号的包路径与游戏路径完成安装→卸载并恢复原JSON。

### T07 两位客人同时加入会复用同一条中转房主隧道

- 旧路由锁内寻找未paired房主，出锁之后才设置paired；第二个CONNECT在窗口内选中同一对象。真实HTTP并发红测返回200/200且两次配对slot0。
- 预留房主槽位/客人配对在同一个锁内提交后才返回CONNECT成功；房主端先完成HTTP前缀才标记accepted可供客人配对，客人响应flush后才唤醒房主，防止原始游戏字节越过HTTP前缀。CONNECT结束关闭HTTP复用，避免已关闭socket再读请求产生日志异常。
- 同一生产配对边界暂停首位客人，第二位并发加入，验证只能200/404、配对函数只执行一次。

### T08 中转房间没有总量边界

- MAX_ROOMS只约束房间目录；CONNECT host可用不同代码无限建立待配对房间、socket及等待线程。
- 新房间预留在同一个relay锁内服从现有MAX_ROOMS上限；已存在房间正常补位。真实HTTP在容量=1时第二个房间原返回200，修复后503且房间数仍为1。

### T09 任意公网来源能伪造房主地址及绕过IP限额

- _origin_ip无条件相信CF-Connecting-IP/X-Forwarded-For，房间地址、每IP房间限额和遥测频率都消费该值；而Cloudflare Tunnel实际从本机回环连接。
- 现在只接受本地回环代理提供的转发地址，其他连接用真实socket来源；使用ipaddress解析IPv4/IPv6，修复回环代理透传IPv6被丢掉的问题。
- 生产来源解析边界覆盖公网伪造拒绝及本机代理IPv6保留，均先红后绿。未扩展信任到未经配置的远程代理。

### T10 非对象遥测可以污染归档并令汇总持续抛错

- POST只验证events是list，未验证env/net及每个event/f；env=[1]、events=[7]等合法JSON会被200接受并落盘，后续.get调用崩溃。
- 写入边界验证实际读取的对象形状；三个归档读取入口同样跳过历史结构错误记录，保留同文件的正常记录。四类错误载荷通过真实HTTP验证400且不落盘；旧坏行夹正常行的summary/session/listing补充验证均保留1条正常事件。

### T11 房主监听完全未启动，日志验收仍以成功退出

- check_live_log.py打印hosting/beacon缺失，但host_bad分支不返回失败，落到最后return0。自动验收得到假绿。
- 缺少必需房主监听/发现信号返回1；最小仅bootstrap+AI日志的真实CLI先红后绿。

## 第二轮：入口、打包与向导边界闭环

### T12 BepInEx安装成功但无法发现插件

- 链路：`--bepinex` → 检查框架 → 复制程序集 → Chainloader按`BepInPlugin`和`BaseUnityPlugin`发现插件 → Unity `Awake` → `ModPackBootstrap.Init`。旧路径错误检查`BepInEx/BepInEx.dll`，且主DLL根本没有Chainloader插件类型，唯一入口只有未编译example。安装器还忽略所选profile，并在force时以已安装DLL覆盖原始备份。
- 新路径检查`BepInEx/core/BepInEx.dll`，在临时目录用仓库现有SDK、实际游戏Unity引用和实际本机框架编译`optional/BepInExEntry.cs`；只在成功后开启安装事务，三份程序集一起安装/记账。适配器版本直接引用主DLL的`ModPackInfo.Version`，不新增版本来源。所选配置现在实际安装；force先沿账本恢复原件，再完整重装。
- 先红：标准core目录被拒绝；安装后无适配器；模拟编译失败却继续写游戏目录。修复后这些边界通过。附加真实Roslyn编译和PowerShell反射探针，枚举已安装适配器中的插件类型、检查版本`9.8.7`来自测试主程序集，并调用真实适配器的`Awake`，最终bootstrap调用计数为1。该探针使用明确的框架API夹具，没有把夹具当成真实BepInEx运行证明。
- 原来回滚专项的假框架不再冒充真实编译环境：只有编译进程边界被替换，文件复制、台账、事务与卸载保持真实；另一个探针完整执行编译。开发安装器`46/46`再次通过。

### T13 打包元数据校验在失败时放行，且不接受单引号路径

- 原因：PowerShell加载DLL的脚本直接把绝对路径拼进单引号；路径含单引号时语法失败。更根本地，任何元数据读取失败都返回None，而消费方将其当成跳过校验后成功。
- 修复：字面路径中的单引号按PowerShell语义转义；无法读取程序集引用时明确拒绝打包。缺失DLL与真实Harmony复制到`player's [1] files`的路径先红后绿。版本解析也明确拒绝缺少唯一版本源，不再默默发布`0.0.0`；开发安装台账不再硬编码旧的`1.3.5`。

### T14 打包失败删除旧产物或其他进程的stage

- 原因：打包开始先递归删除固定`dist/stage`，生成ZIP前先unlink旧ZIP，后续才复制裸DLL。ZIP创建失败导致上一份可用包消失；第二份产物失败还会留下新ZIP配旧DLL。
- 修复：唯一临时工作目录承载完整内容，依赖校验和ZIP封口都成功后才逐一原子替换ZIP/裸DLL；任一替换失败恢复此前的产物。若恢复也被I/O阻止，保留该工作目录及原件副本并报告确切恢复路径，不能被临时目录清理吞掉。只清理本次创建、且已无恢复职责的目录，不触碰既有`dist/stage`。
- 红绿覆盖：ZIP写入失败时旧包原字节保留；第二产物替换失败恢复旧配对；模拟回滚再次被锁时`previous-0`仍含原ZIP。前两项原实现先删除了旧ZIP与固定stage，后一项检测并纠正了初版事务的清理缺口。实验只在临时树；副本规模为两份候选与既有ZIP/DLL的必要恢复副本，没有扫描或复制真实游戏。

### T15 联机向导对有效BOM、异常配置、备份/写入失败处理不完整

- 原因：UTF-8 BOM被当作坏JSON；合法JSON数组在try之外调用.get而崩溃；备份发生在异常处理之外；写入借用固定`modpack.json.tmp`，失败后会覆盖其他编辑器的待写文件，再通过非原子复制回滚。
- 修复：读取支持utf-8-sig且验证根对象；备份失败直接报告并不写原件；写入使用同目录独占临时文件、校验后原子替换、只清理自己拥有的文件。原子替换失败时原件本就不变，无需危险的二次覆盖。
- 四类行为先红后绿；新测试核对保留其他Gameplay字段、原始配置字节、独立`.tmp`字节和临时文件清理。既有向导`17/17`再次通过。

### T16 联机向导请求启动失败仍返回成功或直接崩溃

- 缺游戏EXE只打印找不到，却以0退出；Popen被拒绝时异常直接穿出CLI。现在启动函数明确返回成功/失败与文案，交互和非交互消费方都检查结果，`--launch`失败返回非0。缺EXE和拒绝进程创建均先红后绿，没有实际启动进程。

### T17 回归门禁绑定旧实现字串，反而要求保留缺陷

- Stage121曾要求无LiteralPath的`Copy-Item`源码；Stage49曾要求写盘失败后`shutil.copy2(bak,path)`。这些字串会拒绝正确的新实现，但不会检测复制/注册是否真正发生。
- 现消费真实发行自检的Harmony字节、注册、数组对齐、卸载原件和实际报告断言；向导消费实际坏IP、每次备份及新的I/O失败测试结果。`test_full_audit_tools`整体纳入完整门禁；不靠更换源码拼写取绿。

### T18 旧报告、磁盘上的DLL和旧预设索引被当作当前验证通过

- 已证实链路：`run_regression.py`/`selftest.py`只输出通过数，没有受测内容；`build_manifest.py`原样读取旧通过数，甚至只凭DLL存在便写`compiled=true`。源码、配置或DLL更新后仍展示旧绿灯；回归报告写到一半损坏时，连当前产物清单都生成不了。
- 先红证据：临时树放入任意新DLL与没有绑定的旧成功报告，旧实现仍声明当前回归/运行测试通过；损坏JSON导致生成器抛错。补充红测证明“只有DLL存在”和“旧预设报告有9条规则”也分别被误称为编译、验证已通过。
- 新增`verification_inputs.py`：以文件路径和内容SHA256绑定源码、配置、运行素材、测试/夹具、安装与构建工具、实际原生/框架引用。编译输出单独绑定主DLL与harness DLL，预设生成报告单独记录哈希；时间戳和文件大小均不作为通过证据。当前托管引用233份共56,403,576字节、框架根引用133份共41,553,672字节，按64KiB分块哈希，不复制这些引用。
- 回归生产者在实际harness构建后记录其哈希，在插件真实编译后才运行安装/工具测试，并记录受测DLL。结束时比对起止源码及受测二进制/预设证据；中途变更导致新增稳定性门禁失败。开发安装自检同样绑定起止候选，新增一项稳定性断言，原46项之外现在总计47项。
- 清单保留旧报告的历史数字及明确的新鲜度原因，但只有当前内容完全匹配且验证期间稳定时才赋予当前通过状态。编译及预设必须各有对应的、已执行且绑定当前候选的通过项。坏/缺失报告返回未验证状态，仍能生成当前文件哈希清单；不改写旧报告、不伪造新时间。
- 正式完整回归最后写绑定报告，再刷新清单，避免最终清单仍指向上一轮结果；最终刷新失败会写失败项并非0退出。中间生成清单仍可供日志验收读取当前DLL哈希，不会把未结束的本轮测试冒充通过。
- 独立专项`test_verification_evidence`共18项通过：相同大小/时间戳源码变更、增删文件、DLL替换、harness替换、配置/素材/原生引用/夹具变化、预设报告替换、验证中途变化、损坏和旧报告、计数自相矛盾，以及正确匹配时的正向接受。所有manifest/report写入均在临时树，未生成共享manifest。

### T19 双击向导的失败码被pause吞掉

- 实际CMD实验：临时复制`NET-SETUP.bat`，让同目录向导正常以7退出；旧launcher经末尾pause后返回0。现立即保存向导退出码，pause后显式`exit /b`返回该码。测试执行真实CMD、提供pause输入，不启动游戏，不只匹配批处理源码。

### T20 字段索引混淆外层/嵌套对象，漏掉初始化字段并被旧语料覆盖

- 独立重提取只写临时树后发现现有EconomyConfig索引漏了原生`lowStockOverflowThreshold`；进一步对照真实源码/元数据，确认旧提取器扫描同文件所有字段行，把`WorkersBehaviourConfig`的3个成员错误塞进EconomyConfig，还把任何带`(`的字段初始化行整体跳过。相同完整类型名又会被后遍历的语料静默覆盖，完全不检查对应程序集是否属于当前游戏。
- 真实临时CLR程序集红测：外层结果混入NestedOnly/Hidden，漏掉`Math.Abs`初始化的真实Calculated；不存在于当前managed的OldGame覆盖Game；损坏程序集也仍覆盖旧索引。
- 修复复用项目现有`compat_check.Assembly`元数据读取器，以程序集中的实际字段所有权、类型、静态性和访问标志为准，语料只提供定位及无歧义的默认值提示；每份程序集只解析一次。没有当前程序集的旧语料不参与，当前程序集损坏或无法匹配任何配置时拒绝写索引；相同当前类型的歧义明确失败。没有重新反编译。
- 集合成员独立存入`collection_fields`，按实际数组/List元素类型及继承链列出，避免为了让研究/尸潮预设通过而继续伪造外层字段。`build_presets.validate`只改字段路径判定：外层字段与集合元素分别核验，普通结构不能冒充集合；未修改性能参数/预设。
- 已用当前游戏原生DLL提取并刷新派生的`index/config-fields.json`：111类、923个直接字段；研究`researchBonuses`与尸潮`Swarms`元素各自归属正确，现有预设验证返回空错误列表。额外临时原生程序集检查覆盖空语料、失败前旧索引保留、正向集合成员及非集合拒绝。

## 尚未关闭的确认缺陷与审查缺口

1. **BepInEx真实框架运行**：安装入口/编译/插件发现链已补齐并有行为探针；当前探针的框架是API夹具，未把它登记成真实BepInEx Chainloader/Mono实机证据。
2. **net_setup失败链**：根类型/BOM、备份拒绝、原子替换失败、临时文件隔离与启动失败已修验；双进程同时编辑同一配置的语义仍未做协调测试。
3. **发布与清单**：打包依赖拒绝、产物失败恢复和报告新鲜度已修验；最终绑定的47项安装自检、完整回归报告与清单仍须主会话在停止代码写入后的候选上运行，不能手动补绑旧结果。
4. **元数据/生成器/布局工具**：字段索引的嵌套所有权、初始化漏项、旧语料覆盖、当前坏程序集拒绝与真实预设链已闭环；复杂ECMA签名的所有异常输入、全部预设数值语义、预览表达式/布局假设尚未逐项闭环。
5. **服务器剩余路径**：HTML交互、所有磁盘写失败、服务重启/交接、慢速请求与长期规模仍未完成运行验证；当前中转并发测试不代替8人跨网测量。
6. **完整门禁自身**：run_regression.py全部断言尚未逐项审完；Stage121/49的已确认失真门禁已改为执行证据消费。完整最终候选门禁仍由主会话串行运行。

## 实际验证与交还

第二轮最终候选证据，观察时间`2026-12-06T09:21:56+08:00`（各命令起止未额外采样）：

- `python -m unittest modpack.tests.test_full_audit_tools -v`：**34/34通过**，54.576秒，exit0；`.hunt/full-mod-audit-136-20261205/tools-closeout-green-34.log`。其中包含真实临时程序集的适配器编译/发现/bootstrap调用、安装事务、预设、来源/中转/遥测边界、向导故障和交付恢复，不访问公网。
- `python modpack/install/selftest.py`：**46/46通过**，exit0；本轮终端执行记录。
- `python modpack/install/selftest_release.py`：**24/24通过**，exit0；`.hunt/full-mod-audit-136-20261205/release-install-closeout-24.log`。
- `python modpack/tests/test_net_setup.py`：**17/17通过**，exit0；本轮终端执行记录。
- `python -B -m py_compile`覆盖本轮7份Python文件通过；本分线`git diff --check`通过，仅已有CRLF转换提示。
- 本轮没有运行共享插件编译、生成manifest、修改公共C# harness入口、构建正式发行包、触碰真实游戏或部署。可选BepInEx入口位于`modpack/optional/BepInExEntry.cs`，由`install.py --bepinex`隔离编译，主DLL继续没有BepInEx硬依赖。
- 新增`modpack/tests/fixtures/bepinex-loader/`用于明确的API/Unity夹具与PowerShell发现探针；这些文件不在主harness的`*.cs`顶层glob内。完整项目门禁消费34项工具套件，需主会话在最终整合候选上执行。

以下为第一轮历史证据，保留以追溯修复先后；不替代上述第二轮结果。

- 记录时间：2026-12-06T08:49:52+08:00，China Standard Time；命令实际起止时间未单独采样。根因红测发生在生产修改前；旧归档读入正常行断言为修复后的补充验证。
- `python -m unittest modpack.tests.test_full_audit_tools -v`：最终 **19/19通过**，28.760秒；日志`.hunt/full-mod-audit-136-20261205/tools-final-19.log`。PowerShell把unittest stderr渲染成NativeCommandError包装，但进程最终exit0且19条均ok，并非产品异常。
- `python modpack/install/selftest.py`：**46/46通过**，仅临时合成树；刷新其既有selftest-report.json。
- `python modpack/install/selftest_release.py`：**24/24通过**，仅临时合成树。
- `python -m unittest modpack.tests.test_compat_check modpack.tests.test_live_log modpack.tests.test_lobby_room_identity modpack.tests.test_native_contract_gate -v`：**14/15通过**，唯一失败为旧manifest的plugin_dll SHA与中间DLL不一致；必须由主会话在最终候选上刷新清单并复验，未通过的结果没有隐藏。
- 只读导入build_presets，对complete/hardcore/performance-first/vanilla-plus逐一比较make_config与配置JSON：**4/4完全一致**；validate(load_fields())返回空错误列表。
- `git diff --check`对本分线文件通过；未编译C#、生成发行包、操作真实游戏、部署、推送或访问远端。
- 交还文件：install.py、release/install.ps1、lobby_server.py、check_live_log.py、新test_full_audit_tools.py及本报告。公共run_regression未修改，19项入口需由主会话统一接入。

最终19项对应受测文件SHA256（全量源码候选仍须主会话串行门禁）：

| 文件 | SHA256 |
|---|---|
| modpack/install/install.py | B10F9262076FC888B7F5CCCED18FB2419B5141AC898D0B832DA901BFC25928EC |
| modpack/install/release/install.ps1 | 1B7CDCF96202B9F78DE1067229373629092D1017605E2A91D3F1C64469846D6A |
| modpack/tools/lobby_server.py | 3E680765173CDC49D7BC28D70FA70305B7E7B522A4492B13C7765A688E821E22 |
| modpack/tools/check_live_log.py | 3C1BABA2DD3CF68C7907C45FCFCC685121EE60CEAD2080B8044ACF231E91FB06 |
| modpack/tests/test_full_audit_tools.py | 06146747693624DF9A3EF2F7DE2D03B4F9F50F24D002799753DC64D0ACB49502 |
