# INTENT — 每条链「想做什么」及其凭据（expected 的来源）

| 链 | 意图 | 凭据（proxy） |
|----|------|--------------|
| F1 | 启动后所有开关为真的层都真的挂上 | `ModPack.cs` ready 行输出 `patches=N`；Stage 9/10/11 实机日志 `Harmony 2/2`、`unresolved rules: 0`；`run_regression.py` 静态契约断言 Apply/Tick/RemoveAll 三者成对 |
| F2 | 每帧驱动不因单层异常整体停摆 | `ModPack.cs:401 SafeTick` 注释 F-010 + WARN 计数上 ready 行；宿主断言 `F-010` |
| F3 | 每张夜间卡两个选项都落到真实数值，玩家看到人话 | `MECHANICS-RESEARCH-2026-11-15.md` F3 正文「每张卡都有真数值后果」；`NightEvents.cs:55` 类注释；宿主 `Stage 30 every night card is plain language with a real consequence`；`DecisionPanel.cs:143` 页脚「放着不管，到日子就按最麻烦的那种算」 |
| F4 | 不作答也会在到期时自动按较麻烦一侧结算 | `NightEvents.cs:249` 玩家可见 Hint；`DecisionPanel.cs:17` 类注释「an unanswered question still has a consequence」；`FactionSystem.cs` 诉求的既有 OnExpire 范式（sibling implementation） |
| F5 | 差事进度来自真实读数，读不到不发免费奖励 | `Contracts.cs:31-33` 类注释 F-009；宿主 `Stage 30 unknown probes can only issue a day-based chore`；`Stage 30 finishing a chore pays a real reward` |
| F6 | 读档/换档回退时间后，惩罚清掉且系统继续结算 | 项目长期约定 F-008：`GameplayTime` 差值游标必须防回退；宿主 `Stage 30 a rewind drops stale penalties and the deck keeps working`；`NightEvents.cs:167-169` 注释 |
| F7 | 关闭/热重载后不留孤儿面板、不留已排队卡片 | 历史 F-003；`ModPack.cs Reload` 末尾 `DecisionPanel.Reset()`；Stage 9 主菜单 HUD 事故 |
| F8 | 旧配置文件缺新键时，用 C# 默认值生效且不覆盖用户手改 | `EmbeddedResources.ExtractAll` 不覆盖；Newtonsoft 缺键落初始化器；宿主 `ConfigUpgrade` 断言 |
| F9 | 回滚逐字节还原，备份缺失必须报错而非假成功 | `install/selftest.py` 逐字节哈希校验（历史 F-001） |
| F10 | 回归必须能抓住改回旧写法的变异 | 项目纪律：断言成型后做变异测试，断言必须变红；本轮 3 处变异已验证 |
| F11 | 玩家可见文本不得出现内部技术词 | 本轮用户明确要求；`run_regression.py` 静态契约 `Stage 30 player-facing text carries no internal vocabulary` |

**INTENT-UNGROUNDABLE**：无。F3 的「每张卡都有真后果」写进了研究文档与注释，
但实现里 `NightCard.Trader` 的 OptionB 是空数组（见 audit 候选），属于
「意图有凭据、实现偏离」而非凭据缺失。
