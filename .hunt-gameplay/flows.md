# FLOWS — 玩法链（trigger → hop → … → 用户看到什么）

1. **夜间尸潮加压**：`GameplayPatches.Apply:151` → patch `SwarmSpawner.OnHourChanged` `:189` →
   `HourChangedPostfix:239` → `SpawnSwarm` prefix `:190` → 尸潮规模/时段 → 玩家夜袭强度。
2. **一次攻击的伤害**：`CombatPatches.Apply:342` → `GetDamage` postfix `:384` → 分区加成 / 最后坚守 /
   逐日 escalation → `Health.SubtractHp` postfix `:392`（失血重入闸门） → 掉血数字与死亡。
3. **射速与弹药**：`CanAttackThisFrame` prefix `:413` + `TryRemoveAmmo` postfix `:415` → 冷却/弹匣 →
   玩家实际射速与空仓提示。
4. **噪音→仇恨→围攻**：`NoiseSystem.Apply:150` → `AttackPostfix:201` / `AggroPostfix:216` →
   `SecuritySystem.AggroPostfix:277` → 怪群索敌半径 → 基地被围。
5. **咬伤与感染**：`InfectionSystem.Apply:226` → `GetDamagePostfix:302` → 潜伏计时 →
   `EfficiencyPostfix:333` / 药品消耗 → 居民变僵尸或康复。
6. **口粮配给**：`RationingSystem.Apply:119` → `ConsumptionPostfix:200` / `EfficiencyPostfix:212` →
   `CaptureStockroomsPostfix:221` → 库存扣减与工作效率 → 粮仓数字。
7. **天气/节气效率**：`WeatherSystem.Apply:69` → `EfficiencyPostfix:171` / `AggroPostfix:182` /
   `MisfirePrefix:197`；`SolarTermPatches` → `GetCurrentTemperatureEfficiency` postfix →
   温室免疫 → 粮食产量与卡壳率。
8. **远征车队**：`ExpeditionSystem.Apply:214` → enter/spawnHorde/members/work/finished/add 六钩
   `:250-301` → 深度 / 战利品 / 伤势 → 远征面板。
9. **派系政治**：`FactionSystem.Apply:439` → `EfficiencyPostfix:515` / `RefusePrefix:522` →
   `DecisionPanel` Alt+1~3 → 8 天诉求、忠诚<0.30 罢工、士兵拒战 → 工作与出兵。
10. **建造自由**：`BuildFreedom.Apply:126` → 5 个 validator postfix（`:245`、`:254` 等） →
    `BuildBlockReason` 九项 → 玩家能否放下建筑。
11. **诱饵**：`DecoySystem.Apply:246` → `AddPostfix:341` / `StartPrefix:358` → 假基地吸引尸潮 → 主基地存活。
12. **联机玩法规则**：`NetPvp.Apply:92` → `IsEnemyPrefix:125` → 敌我判定 →
    `NetTrade` 护送/劫掠 → `NetWar` 夺基地 → `NetObjective` 订单 → `NetEnding` 全局结局。

跨区域接缝（chain_contract 重点）：3→5（同一次攻击被多个伤害层处理）、4→9（噪音与罢工同时改效率）、
6→7（配给与温度同时改效率）、8→2（远征战斗复用战斗层）、12→2（PvP 用原生索敌/战斗）。
