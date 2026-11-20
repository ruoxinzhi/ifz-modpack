# INTENT — 每条链「本该怎样」的代理证据

expected 必须有代理；没有代理的只能写「推断」，不能当验收标准。

| 链 | 意图 | 代理（文件:行 / 文档） |
|---|---|---|
| 1 夜袭 | 22h–4h 有概率加压，36h 后逐步升级，不是随机乱加 | `ModPack.cs` 启动日志 `nightRaids=True (22h-4h, chance 0.18/h) quietEscalation=True(36h)`；`GameplayPatches.cs:151` |
| 2 伤害 | 分区/最后坚守/逐日 escalation 是**乘算加成**，失血是额外持续伤害且不能重入 | `CombatPatches.cs:342-436` 注释与 `modpack/tests/RuntimeHarness.cs` Stage 24 断言 |
| 3 射速 | 冷却与弹药消耗发生在同一个攻击帧，不能双扣或漏扣 | `CombatPatches.cs:413-415` 与回归契约「7 钩」 |
| 4 噪音 | 枪声比近战吸引更多怪，衰减按游戏小时，上限 +120% 仇恨 / +30% 袭击 | `NoiseSystem.cs:150-216` + 启动日志 `shot=6 melee=1.2 decay=4/h` |
| 5 感染 | 咬伤有概率、潜伏 4h、36h 致命、药剂 0.35/剂量 | `InfectionSystem.cs:226-333` + 启动日志 |
| 6 配给 | 存粮多时满配给，少于 6/3 天降档；quarterConsumption=0.40 | `RationingSystem.cs:119-221` + 启动日志 |
| 7 天气节气 | 冷<=6C 工作 -20%、热>=26C -12%、风暴仇恨 -30%、卡壳 10%；节气只缩放粮/菜，温室免疫 | `WeatherSystem.cs:69-197`、`SolarTermPatches.cs` + 启动日志 |
| 8 远征 | 深度 = HQ 到格子距离 ÷ TileWorldSize，depthStep=2，loot=0.8x，伤势基数 0.1 | `ExpeditionSystem.cs:214-301` + `SYSTEMS.md` + 启动日志 |
| 9 派系 | 8 天一轮诉求，忠诚<0.30 罢工效率×0.70，士兵按 Id 分桶拒战 | `FactionSystem.cs:439-522`、`DecisionPanel.cs` + 启动日志 |
| 10 建造 | 九项 BuildBlockReason 全是地形/碰撞；`OutsideOfMap` 永不放行，overlap 需 roadOnly | `BuildFreedom.cs:126-254` + 长期约定（MEMORY.md） |
| 11 诱饵 | 260m / 6h，弹药消耗 8/h，只影响 `StartAttackingHq` | `DecoySystem.cs:246-358` + 启动日志 |
| 12 联机规则 | 座位默认敌对、停战显式；掠夺 3%/分钟上限 200；夺基地 300 游戏秒/70m；3 天订单 40×座位；守 21 天胜利 | `NetPvp.cs:92-125`、`NetWar.cs`、`NetObjective.cs`、`NetEnding.cs` + `REQUIREMENTS-MULTIPLAYER.md` |

**INTENT-UNGROUNDABLE**：`NetEnding` 的「全房胜利/失败」只有代码与文档表述，没有实机两客户端证据；
其 expected 只能按文档写，不能声称已验收。
