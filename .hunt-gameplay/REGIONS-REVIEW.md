# 「区域特产」玩法复查报告 — 2026-11-20

## 现状（先说清这条玩法到底怎么运作）

`NetRegions.cs` 定义 5 个辖区，每个辖区由**基地坐标**决定，不读档、不落盘：把 (X,Z) 按 25m 网格取整后做 FNV-1a 哈希，再模 5 取表项（`ProfileFor:67-79`）。同一建筑跨读档/重连总是同一辖区。

| 辖区 | 字母 | 每小时产出 | 每小时消耗 |
|---|---|---|---|
| 农业区 | F | 口粮 ×8 | 药品 ×2 |
| 油料区 | O | 燃料 ×5 | 口粮 ×3 |
| 林区 | W | 木料 ×9 | 燃料 ×2 |
| 工业区 | M | 弹药 ×6 | 木料 ×3 |
| 医药区 | D | 药品 ×2 | 弹药 ×2 |

供应闭环确实是闭合的：农→油→林→工→医→农（每个辖区的产出正是下一个辖区想要的东西）。`PartnerFor:160` 找到「生产我所缺资源」的辖区，`TradeHintLine:174` 把缺货提示写成「缺 X → Y 区：玩家名」。

实际结算在 `Tick:99`：每个小时，所有存活基地按自己的辖区往**座位钱包**加特产（`NetCoop.Gain`），若能负担则从钱包扣 upkeep（`NetCoop.MoveExact`，`held` 不足就跳过，钱包不会变负）。产出走钱包，车队贸易也走钱包，所以「辖区互通」在账面上是接起来的。

调用点：房主 `NetPatches.cs:964` 与 `:997` 每帧各调一次（后者带 `fromSync`），靠 `_lastHour` 幂等；`Grants`/`BoardLine` 是唯一玩家可见输出（HUD/自检页/态势板提示行）。

## 候选问题（已交给独立反驳，结论见下节）

### R-1 `GrantFor(d, held)` 忽略 held，且零调用者
- 位置：`NetRegions.cs:90-95,133,135`。注释写「capped by what the seat can afford」，实现直接 `return d.GiveRate`；`Tick` 也不调用它，直接 `NetCoop.Gain(d.Gives, d.GiveRate)`。
- 影响：注释误导；真正产出不受持有量限制（但这是设计选择，未必是缺陷）。

### R-2 态势板字母 O 双重含义
- 位置：`NetView.cs:70,85,86`。辖区先画 `d.Glyph`，随后玩家 blip 用 `P/B/Z` 覆盖；图例却同时写「O 别的玩家」和「辖区 F农 O油 W林 M工 D医」。
- 影响：油料区格子与其它玩家标记共用 O，玩家看板会误读。

### R-3 房主同帧两次 `Tick`
- 位置：`NetPatches.cs:964,997`，`NetRegions.cs:113-121`。两处都带 `_lastHour` 幂等；已有断言 `RuntimeHarness.cs:5421-5426` 覆盖第二次只返回 0。
- 影响：目前被门禁兜住，是潜在双发点而非现缺陷。

### R-4 贸易页回避同货判断坐标错一位
- 位置：`NetPatches.cs:57-62,421,431,457,474`；`NetTrade.cs:108-111,240-255`。`CycleGive` 用 `CargoIds[_giveIndex]`，`CycleWant` 无检查，`SendConvoy` 把 `want` 直接下发，可能出现 give==want 的往返单。

### R-5 无供应方座位时提示不可执行
- 位置：`NetRegions.cs:136,174-187`。找不到伙伴时显示「房里没有 X 区，先交易再说」——但本来就是想交易才看这行提示，且 upkeep 停摆无任何提示。

### R-6 医药区特产不进联合订单轮转
- 位置：`NetObjective.cs:36-39,69,113`，`NetRegions.cs:53-55`。订单只在口粮/弹药/木料/燃料四种间轮转，医药区的 `res_drugs` 永不成为订单目标（0.26.10 兼容修正后，旧名 `res_medicines` 仅作存档别名）。
- 注意：这条的「期望」是推断（`docs/MULTIPLAYER-SCALE.md:176` 只说轮转资源），没有硬代理，不能仅凭两表长度不同判缺陷。

## 独立反驳结论（K1–K6，逐条亲自读码）

| 候选 | 判定 | 关键理由 |
|---|---|---|
| R-1 GrantFor 忽略 held | **NOT_A_BUG**（K1） | `GrantFor` 全仓零调用，真实发放走 `Tick:133` 的 `NetCoop.Gain`，cap 语义由 `CanPay` 在 upkeep 侧承担。死代码 + 注释误导是文档异味，不是玩家可见缺陷。 |
| R-2 图例 O 两义 | **REAL_BUG**（minor） | blip 渲染只产出 P/B/Z（`NetView.cs:70`），根本没有"别的玩家=O"；地图上出现的 O 只能来自油料区 glyph。图例 `:85` 写「O 别的玩家」、`:86` 写「O 油」，且 B 无图例。玩家会把油料区误读成玩家。 |
| R-3 同帧两次 Tick | **NOT_A_BUG**（K3+K4） | `_lastHour` 在发放前就写回（`NetRegions.cs:116-121`），第二次调用 `hours=0` 直接返回；`RuntimeHarness.cs:5421-5431` 也验证一小时一发。把守卫说成风险源是 inversion。 |
| R-4 同货判断坐标错一位 | **REAL_BUG**（low–mid） | `_wantIndex=0` 表示无要求、1..5 对应 `CargoIds[0..4]`，正确判断应是 `_giveIndex+1 == _wantIndex`，代码用 `_giveIndex == _wantIndex`（`NetPatches.cs:421`）。结果既漏检（give=food/want=food），又误检（want=无 时触发跳转，反而造出 give==want）。`CycleWant:431` 无检查，下游 `NetTrade.Dispatch` 也无守卫。 |
| R-5 无供应座位提示不可执行 | **NOT_A_BUG**（K3+K4） | 提示是纯文本，不驱动逻辑；没有辖区座位不等于没人持有该资源。upkeep 付不起就不扣是 `CanPay:97-102` 的刻意规则（"never drives a purse negative"），不是故障。 |
| R-6 药品不进订单轮转 | **NOT_A_BUG**（K4+K6） | 订单资源池是独立系统的 4 种基础资源，文档只承诺"全房分奖励"，未承诺覆盖 5 种辖区特产；医药区玩家仍可贸易取得订单资源。两表长度不同是设计选择。 |

**结论：区域特产玩法真正站得住的只有 2 个问题**——态势板图例误导（R-2）和贸易光标同货判断错位（R-4）。其余 4 条经独立反驳排除，不进修复队列。

**修复状态（2026-11-20 续）**：R-2 已修——图例改为「P 你的小队 · B 被指挥小队 · Z 尸群 · H 主基地」，O 只保留油料区含义；R-4 已修——同货判断改为 `_wantIndex - 1 == _giveIndex`，并在 `CycleWant`/派车队前加同源守卫，`SendConvoy` 遇到同货会明确拒绝。Stage 81 契约覆盖，回归 368/368。

## 盲点
- 无两真机联调，辖区提示在真实房间里的可读性未验证。
- `ProfileFor` 的哈希与真实城市地貌无关；「你在农业区」是 mod 自己贴的标签，不是游戏地图的真实农业用地——这属于设计意图问题，缺代理证据，不作为缺陷计入。
