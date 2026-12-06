# 总部摧毁、结算时序与战况摘要审计

候选 1.3.6 / wire 7，原生基线为项目现有 `decompiled/Ifz`。生产调用链从 `HqController` 的同步 `OnNoHq` 事件进入 `GameOverController.HandleHqFallen`，Harmony 前缀必须当场决定是否保留游戏结算。

## 根因

1. `HqController` 在失去最后一个可用总部的同一调用栈上触发 `OnNoHq`；`GameOverController.HandleHqFallen` 随即开始原生失败结算。旧 `HandleHqFallenPrefix` 只读取 mod 总部注册表。注册表由 `NetBasesPatches.Watch()` 更新，而 Watch 仅在 `NetPatches.Tick` 的后续逐帧路径调用。因此最后一座 HQ 被摧毁时，prefix 看到旧的 `AliveCount > 0`，返回 false，永久吞掉原生结算。
2. 原生 `ExtendedMonoBehavior.OnDestroy` 随后执行 `Structure.Clear()`，其中 `StateMachine.Clear()` 清除状态机引用。之后即使逐帧 Watch 能运行，`Structure.IsRuined` 也会因状态机已清空而退回 false。光调整 Tick 顺序不能覆盖延迟 watcher。
3. `GameBridge.Alive` 已能分辨真正销毁的 Unity wrapper 与读档时暂未重绑的 `null`。旧 Watch 未使用该边界，仍尝试读已销毁对象的状态属性，造成总部继续被认为存活。
4. `NetBases.Line` 在无存活总部时用旧的固定 owner `host` 判断是否显示“全部失守”。实际新存档 owner 是 `p0` 至 `p7`，所以 `p0` 所有总部倒下后显示“无基地”。

## 修复

- 同步原生失败前缀先运行一次 Watch，再用更新后的注册表回答是否为最后一座；已毁 Unity wrapper 直接判为已失效，不再读取其清理后的属性。等待读档重绑的空引用保持 pending，不据此推断死亡。
- 状态摘要仅在有明确的 `FallenDay >= 0` 毁坏记录时显示“全部失守”；只有被搬迁或离房而标为 `-1` 的总部仍显示“无基地”。

## 红绿证据

- `base-lifecycle-red.log`：原始实现 **5 项失败**。唯一 HQ 同步回调被吞、两基地测试仍被旧登记阻止、Unity 销毁 wrapper 仍存活、`p0` 全失显示“无基地”。其他空引用、非本房间及空房边界通过。
- `harness-integration-11-build.log`：共享 RuntimeHarness 强制 Rebuild，23 个既有警告、0 错误。
- `integration-11-full-audit-base-lifecycle-only.log`：**9/9** 通过，包含最后 HQ 同步结算、双基地保留、重复回调幂等、Unity 销毁、加载未绑定、单机边界、`p0` 失守文案、离房和真正空房。
- `integration-11-functional-structure-only.log`：相邻原生结构专项 **50/50** 通过。

实际游戏进程中总部摧毁、延迟 `OnDestroy` 与结果弹窗仍需运行环境证据；当前测试验证生产 mod 前缀与结构注册逻辑，不把 stub 当作真实游戏验收。
