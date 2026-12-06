# 历史总部态势与辖区摘要规模修复

执行日期：2026-12-06，日志使用实际运行时间和 +08:00 时区。候选版本仍为 1.3.6，读取的 HEAD 为 5cae287f7bdf2e16eb388861f94137c71b94a4f4；工作树包含其他协作修改。本专项仅修改 NetView.cs、NetRegions.cs、NetPeerRegistry.cs 中显示名格式化的窄接口，并新增独立测试和隔离探针。没有修改 NetBases.cs、NetBasesPatches.cs、RuntimeHarness.cs，没有发布、部署或 push。

## 根因及修复

- 生产链为 NetPatches.SituationBoard → NetView.BuildBoard → DistrictWords → NetPeerRegistry.NameOf → OfLocked。原实现对每个历史总部重复线性查询完整身份表，成本为 O(总部数 × 身份数)。5000 历史身份和总部、仅 8 在线属于受支持数据。
- DistrictWords 现在每次渲染取得一次 Peers 快照，建立 ordinal owner → NetPeer 临时索引，随后查名。NetPeerRegistry.DisplayNameOf 复用原 NameOf 的同一安全格式化代码，避免复制格式化规则，也不改注册表身份查询和存储结构。复杂度改为 O(身份数 + 总部数)。重复 owner 仍取表中第一条，与原 OfLocked 一致。
- 索引只活到一次渲染结束。直接修改显示名、重连改名、ApplyRoster 替换和 Reset 均在下一次渲染体现，不依赖新 revision，也没有跨房间缓存。未知 owner、空名、空 owner 的原有 fallback、控制符清理、TMP 标签转义与截断保留。
- 相邻链 NetRegions.TradeHintLine → SeatsIn 原来对每个匹配总部执行 List.Contains，历史总部集中在同一辖区时再次形成 O(n²)。现在以 ordinal HashSet 去重，仍按总部首次出现顺序追加完整名单；交易提示仍取前三位，离线殖民地仍可出现。
- NetPatches.SituationBoard 的 _delta.KnownIds 遍历及 TryRender / KindOf / CountOf 使用字典访问，为已知单位数的线性成本。本专项不修改此链。交易提示还保留一次总部查找、一次总部遍历和至多三次姓名查找，均为线性成本。

## 红绿证据

FullAuditDistrictUiScaleRegressionTests.Run(check) 共 12 项断言。先在未修复生产代码上执行：12 项中两项规模断言失败，其余行为断言通过。随后同一生产路径修复后 12/12 通过。最终隔离 Rebuild 后包含专项、FullAuditHistoricalUiScaleRegressionTests、HudVisualRegressionTests、UiArtAuditRegressionTests 和 UiPresentationPolishRegressionTests 的运行共 336 次断言、0 失败。此次数包含相邻 suite 内部重复调用，不是去重用例数。

测量单位为 ms 和当前线程 managed bytes；每个规模点预热一次，然后测三批、每批连续四次调用，表中使用耗时中位批。500/5000 身份仅 8 在线，同数 Alive 总部位于地图内；p0 在油料区，其余位于农业区，以触发集中辖区名单的实际最坏输入。完整态势仍保留全部历史总部。

| 调用 / 总部规模 | 修复前四次 ms | 最终四次 ms | 修复前 bytes | 最终 bytes |
|---|---:|---:|---:|---:|
| BuildBoard + ToString / 500 | 12.704 | 6.076 | 1,526,472 | 1,734,952 |
| BuildBoard + ToString / 5000 | 628.014 | 49.154 | 13,462,312 | 16,231,144 |
| TradeHintLine / 500 | 2.723 | 0.298 | 40,936 | 178,856 |
| TradeHintLine / 5000 | 404.023 | 5.530 | 532,264 | 1,823,304 |

临时字典和 HashSet 增加线性分配，消除了重复全表搜索。专项门槛为 10 倍规模时耗时低于 25 倍，分配低于 15 倍且完整板四次少于 32 MiB；红测两条耗时分别增长 49.4 / 148.4 倍，最终为 8.1 / 18.6 倍。时间随 JIT 和并行负载变化，保留精确原始结果，不转换为 Unity 帧耗时或游戏 FPS。

最终相邻真实菜单 TickRefresh(.25) 四次测量：500 总部为 5.089 ms / 1,770,712 bytes，5000 总部为 119.924 ms / 16,233,160 bytes；完整详情长 91,508 UTF-16 chars，首尾殖民地、图内计数、详细态势入口均保留。此前相邻运行同候选为 103.479 ms。该菜单回调使用真实 BuildBoard 和现有 typed UI 双件，未加入真实网络 _delta 输入；TradeHintLine 在专项独立调用测量。

行为断言还覆盖：直接修改离线姓名、富文本注入转义、空名与未知 owner、非有限/已毁总部排除、房间 roster 替换和 Reset、交易伙伴完整顺序/重复去重/搬迁与改名、离房身份保留、同身份重连与第九位拒绝。测试结束恢复原 roster 引用、总部列表、注册表时钟/next slot 和 NetCoop 脏标记。

## 复验与产物

隔离工程：.hunt/full-mod-audit-136-20261205/district-ui/DistrictUiProbe.csproj。它编译当次全部生产源码和项目测试，独占该目录的 bin/obj，不生成共享 mod DLL。目标 net8.0，实际 CLR 10.0.15，RollForward Major。最终构建 0 errors / 23 warnings，均为当前共享树已有类别：重复 using、过时 API、unused fields/events、harness 引用比较等。

红测命令（在生产修复前执行）：

~~~powershell
dotnet run --project .hunt/full-mod-audit-136-20261205/district-ui/DistrictUiProbe.csproj --configuration Release -- .hunt/full-mod-audit-136-20261205/district-ui/district-ui-red.log
~~~

最终重建和验证：

~~~powershell
dotnet build .hunt/full-mod-audit-136-20261205/district-ui/DistrictUiProbe.csproj --configuration Release -t:Rebuild --nologo -v:q
dotnet run --project .hunt/full-mod-audit-136-20261205/district-ui/DistrictUiProbe.csproj --configuration Release --no-build -- .hunt/full-mod-audit-136-20261205/district-ui/district-ui-final.log adjacent
git diff --check -- modpack/src/NetView.cs modpack/src/NetPeerRegistry.cs modpack/src/NetRegions.cs modpack/tests/FullAuditDistrictUiScaleRegressionTests.cs
~~~

- district-ui-red.log：2026-12-06T17:45:01.3609028+08:00；12 checks / 2 expected failures。原 NetView SHA256 E348D3B48492BE76F2E9A6EC6C3838F7D3A58243CF88E8FCD3A2C347C61BA15C；NetPeerRegistry 6E9D128BE779702E15A6E15160A0A6451FF1E082D9141DDFBBFEEF05891C0263；NetRegions 152F79518CDE68E76246C9FAC318F507EEB61B13D4AE0F10A7E87203941793AF。
- district-ui-green.log：2026-12-06T17:47:49.6551810+08:00；12 checks / 0 failures。随后只增强了测试状态恢复，不再修改生产代码。
- district-ui-adjacent.log：2026-12-06T17:48:12.2797872+08:00；336 checks / 0 failures。
- district-ui-build.log：最终独占 Rebuild；0 errors。
- district-ui-final.log：2026-12-06T17:51:05.2492283+08:00；336 checks / 0 failures；最终 NetView SHA256 202BF12C2091B7170FD20869AD554EA073C3A6C91B92EAEF543EBEBCF880F548；NetPeerRegistry 027C2950E0FB0CC0608E54D04939BFA6DEC7ADA39224D62939DE3146A1CE89C3；NetRegions DD4E01FD754F4276A76F067A02E36E2910FF98B06038ECBFF0A189E53AD09342。

RuntimeHarness 的新专项登记和最终整仓门禁由主会话统一处理；可在现有 FullAuditHistoricalUiScaleRegressionTests.Run(Check) 相邻处登记 FullAuditDistrictUiScaleRegressionTests.Run(Check)。未操作真实游戏，没有本候选截图、输入设备、实际 8 人房间和游戏 FPS 验收。
