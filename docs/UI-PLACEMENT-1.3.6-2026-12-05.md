# 1.3.6 UI 显示位置与呈现链路专项检查

## 基线与检查范围

- 基线：`main` / `dc1f7c7`；版本保持 `1.3.6`，联机协议保持 `6`。
- 检查入口、原生父节点挂载、兄弟绘制顺序、角色切换、内容重建、缩放补偿、按钮实际点击范围、分页、原生弹窗占用和文字呈现。
- 核对 `NetMenus`、`NativeMount`、`NativeTypography`、`MenuInject`、`MenuInject.Lobby`、`DecisionPanel`、`NativePanelInject`、`MoraleView` 以及 `BoardPanel`。游戏依据为现有 `decompiled/Ifz` 和安装目录的原生布局元数据。
- 复用现有原生素材、字体及布局约定；本轮没有新增界面、贴图或 HTML 预览。

## 已修复的问题

| 修复前 | 修复后 | 根因与玩家影响 |
| --- | --- | --- |
| 管理列表行距 34，缩小时按钮会增高到接近 40；相邻“解封”按钮重叠 | 行距统一为 42，最高 40 的按钮之间保留至少 2 个局部单位 | 点击面补偿超过了原有行槽。后创建按钮会接收重叠区的点击，点上一行底部会操作下一位玩家。 |

修复位于 `modpack/src/NetMenus.cs` 的 `BuildAdmin`。只调整该列表的行距；文本和按钮仍共用同一个行中心，权限、分页和回调不变。八行最下方按钮的底边不低于 −235，仍位于内容底界 −239 之内；首行顶边不高于 99，低于标题底边 102；右列最近控件仍保留横向间隔。

## 回归保护

- 新增 8 条记录的实际管理页测试，依次运行 `1280×900 → 720×640 → 640×480 → 1280×900` 父容器。检查行间空隙、标题和页脚边界，以及放大后恢复原始高度。这里的尺寸均为 UI 父容器逻辑尺寸。
- 按每行按钮中心和底边内 1 单位的位置计算实际命中目标，再调用生产按钮回调，核对收到的玩家 key。每次点击后重新取得重建后的活动控件，避免验证旧对象。
- 原实现有 4 项预期失败：两种紧凑尺寸各出现按钮重叠与点击错玩家。调整行距后这 4 项全部通过。测试只保存、替换、恢复内存中的名单，不调用封禁文件的存读操作。
- 修正 UI 测试夹具：父子关系维护真实兄弟列表，`SetAsLastSibling` 从空方法改为实际重排。补充首次挂载、后来新增原生兄弟后再次打开这两条层级断言。
- 增加 48 组房主／客机页面几何检查：四种父容器尺寸 `1280×900`、`720×640`、`640×480`、`2560×1080`；每种尺寸分别检查各角色六页，覆盖概览、玩家、贸易、管理、外交、态势和聊天的适用页面。
- 上述改动共新增 60 项 UI 断言，纳入现有默认回归门禁。

## 原生链路核对

| 检查项 | 观察与结论 |
| --- | --- |
| 房内界面被原生菜单遮挡 | 首次挂载和复用打开均提升到最后一个兄弟节点；新增的真实层级夹具验证通过。 |
| 大厅与原生弹窗争用显示层 | 大厅使用独立 Canvas 排序；原生弹窗占用时已有透明度、交互与射线避让，不把缺少重复兄弟排序调用误报为故障。 |
| 原生挂载父节点隐藏 | 资产确认 `panelsParent` 与 `panelToShow` 属于同一个 GameObject。常规按钮入口需要父链可见，主菜单加入只隐藏自有大厅，现有自动重开路径检查 `PanelOpen`。未证实一条需要修改挂载逻辑的实际失败链路。 |
| 低分辨率导致原生短通知拒绝 | 原版 `UICanvasScaleMatcher` 按宽高比分别采用按宽或按高匹配；物理窗口高度 480 不等于 UI 逻辑高度 480，排除此前基于错误单位的候选。共享弹窗横排按钮的实际宽度另见后续 `UI-PAGES-1.3.6-2026-12-05.md`。 |
| 报告、时钟与士气信息 | 核对现有原生正文逐页度量、真实 Mask 限高、显示前复检、报告保留、时钟 Tooltip 临时追加／恢复及士气原生布局前追加路径；相关 UI 回归继续执行。 |

原生资产事实：

- `level3` 的 `MenuCanvas` 组件 6310：`panelToShow` 指向 GameObject 1164；`panelsParent` 指向 RectTransform 4678，后者的 GameObject 同为 1164。
- `level4` 的 `EscMenuCanvas` 组件 6070：`panelToShow` 指向 GameObject 198；`panelsParent` 指向 RectTransform 3415，后者的 GameObject 同为 198。原版 `Start`／`Hide` 会隐藏这个父容器。
- `sharedassets4.assets` 的 CanvasScaler 36251：`ScaleWithScreenSize`，参考分辨率 `1920×1080`，`MatchWidthOrHeight`，序列化高度权重 `1`。该组件属于总部选择画布；这条元数据不代表共享弹窗，也不能代替运行时 `UICanvasScaleMatcher` 的宽高比切换逻辑。
- 元数据读取脚本及完整结果：`.hunt/ui-placement-136-20261205/read_placement_metadata.py`、`placement-metadata.json`。只读对象与字段元数据，不读取纹理；每文件设有 16 MiB 读取上限。

## 验证记录

| 检查 | 本轮结果 | 证据 |
| --- | --- | --- |
| 完整回归门禁 | **571/571**，0 失败 | `.hunt/ui-placement-136-20261205/final-regression.log`、`modpack/tests/regression-report.json` |
| C# 完整宿主 | **1999 项通过**，0 失败 | 回归报告 `harness_output` |
| UI 专项宿主 | **316 项通过**，0 失败 | 回归报告 `ui_output`；这是独立 UI 模式的重复执行，不与完整宿主相加 |
| 48 组页面几何、管理按钮边缘点击及层级检查 | 全部通过 | `matrix-ui.log` 及完整门禁中的 UI 输出 |
| 安装器自检 | **46/46** | 最终清单与完整回归门禁 |
| 发布包自检 | **24/24** | 完整门禁 Stage 121 |
| net472 生产编译 | **114 个源文件，950,784 字节 DLL** | 完整门禁编译项；保留已有编译警告 |
| API 兼容性 | **COMPAT: PASS** | `final-compat.log`；检查 `0.26.11.21 10 BETA` 现有程序集，兼容基线为 317 成员；8 个旧备用名称不解析符合预期 |
| 日志与交付清单测试 | **7/7** | 最终门禁后刷新清单，再运行 `final-live-log.log` |
| UTF-8、差异及产物一致性 | **5 个变更文本文件严格解码通过**，无 U+FFFD；`git diff --check` 通过；DLL 实测哈希与清单一致 | 提交前核对输出，2026-12-05 19:47:05 +08:00 |

完整门禁于 **2026-12-05 19:43:53 +08:00（Asia/Shanghai）** 写完日志，随后完成清单刷新和兼容性、日志检查。原始测试输出与资产读取结果集中保存在 `.hunt/ui-placement-136-20261205/`。

最终 DLL：`modpack/bin/IFZ.ModPack.dll`。实际文件和 `modpack/manifest.json` 的 SHA256 一致：

```text
e85e6d0614638180071f8ced76761faf6093f6e0f32a1882da3c79544dca6016
```

复验命令：

```powershell
python -X utf8 -B modpack/tests/run_regression.py
python -X utf8 -B modpack/tools/build_manifest.py
python -X utf8 -B modpack/tools/compat_check.py
python -X utf8 -B modpack/tests/test_live_log.py
git diff --check
```

本轮以生产构建、UI 替身宿主、真实原生资产布局和源码调用链为证据，没有启动游戏或制作游戏内截图。
