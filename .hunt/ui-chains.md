# UI Chains — mapper read-only pass

Root: `C:/Users/Administrator/WorkBuddy/2026-11-10-20-39-38/ifz-mod-dev`
Scope: `modpack/src/*.cs`. Each hop is a `file:line` verified to exist; content describes what is constructed/refreshed and the resulting on-screen element. No findings, no severity, no correctness conclusions. "User sees" is a description of the strings/controls the code writes, not a claim that they render correctly.

---

CHAIN 1 — Main-menu "联机模式" button appears, click opens the multiplayer config panel
1. user action: game shows its main menu (UI.EscMenu.MenuCanvas) — modpack/src/MenuInject.cs:52 — menu type resolved
2. modpack/src/MenuInject.cs:253–266 — `ShowPanelPostfix` re-shows hidden bugReportBtn and writes label "联机模式" — user sees a "联机模式" entry in the native menu slot
3. modpack/src/MenuInject.cs:281–294 — `OnCoopClick` delegate bound via AddClickListener (or BindClick fallback at :292)
4. (alternate path) modpack/src/MenuInject.cs:312–335 — `AddButton` clones a native template; :591–618 `AddFallback` builds a fresh button with Image/Text/Button (:604/:609/:610)
5. (deferred placement) modpack/src/NetPatches.cs:358 — `MenuInject.TickPlace()` called each frame → modpack/src/MenuInject.cs:816–844 — after 2 frames, re-parent clone, SetSiblingLast, `RebuildLayout` (:858–866) — user sees the button at its final on-screen slot
6. user action: click the button — modpack/src/MenuInject.cs:304 — `OnCoopClick` → `Show()` (:636)
7. modpack/src/MenuInject.cs:642–668 — NewGo "IFZ.ModPack.NetMenu", Canvas (sortingOrder 2000), scaler/raycaster, Dim, Panel 680×620
8. modpack/src/MenuInject.cs:671–704 — header/cards/inputs/buttons written — user sees the 3-step multiplayer config panel

CHAIN 2 — Config-panel choices and "开始联机" write visible state text
1. user action: click "开房"/"加入"/"单机" card — modpack/src/MenuInject.cs:681/683/685 — delegate sets `_draft.Role` and calls `Refresh()`
2. user action: fill IP/port — modpack/src/MenuInject.cs:690–691 — `Input(...)` TMP_InputField hosts with defaults "192.168.1.10"/"7777"
3. user action: click "用找到的房间" — modpack/src/MenuInject.cs:694 → :791–798 `UseFoundRoom()` — `SetInputText` + `SetText(_roomLabel, "已填入 …")`
4. user action: click "开始联机" — modpack/src/MenuInject.cs:701 → :923 `StartMode(role)`
5. modpack/src/MenuInject.cs:943–946 — status string "开房已就绪。…"/"加入已就绪。…"/"已设为单机，联机关闭。" written to _status (:697) — user sees the readiness instruction

CHAIN 3 — Esc pause-menu "联机" button opens the co-op panel
1. user action: open the game's pause menu (UI.EscMenuCanvas) — modpack/src/NetMenus.cs:105 — menu type resolved
2. modpack/src/NetMenus.cs:163/177 — `AddButton(menu)` → :249 — template path; :292 writes "联机" onto the native label
3. (fallback) modpack/src/NetMenus.cs:335–345 — NewGo "IFZ.ModPack.CoopButton" + Text "联机"
4. user action: click "联机" — modpack/src/NetMenus.cs:510–533 `Show(live)` chooses reuse vs rebuild by `_builtForLive`
5. modpack/src/NetMenus.cs:536–550 — NewGo "IFZ.ModPack.CoopPanel", Canvas (sortingOrder 2500), scaler/raycaster, Panel 620×780
6. modpack/src/NetMenus.cs:552–595 — "联  机" title, status label, sections 查看/战局/给对方 and 9 buttons — user sees the co-op control panel
7. modpack/src/NetMenus.cs:609–618 — `Refresh()` → `SetText(_statusLabel, line)` with line from `NetPatches` StatusLine delegate (modpack/src/NetPatches.cs:185–189)

CHAIN 4 — Co-op panel buttons change the live session and refresh their own labels
1. user action: click "尸潮压力 +"/"尸潮压力 −" — modpack/src/NetMenus.cs:576–577 — delegate `Run(TideUp/TideDown); Refresh()` — wiring at modpack/src/NetPatches.cs:202–211 (`NetPact.SetTide` or `Issue(NetCmd.EncTide(...))`)
2. user action: click "停战 / 开战" — modpack/src/NetMenus.cs:579 — wiring at modpack/src/NetPatches.cs:212–223 (`NetPact.SetPact` / `Issue(NetCmd.EncPact(...))`)
3. user action: click "送口粮 ×10"/"送弹药 ×10" — modpack/src/NetMenus.cs:583–584 — wiring at modpack/src/NetPatches.cs:224–231 (`Issue(NetCmd.EncGift(...))`); :929 `SetText(txt, "✓ 已发送")` — user sees a transient "✓ 已发送" on the button
4. user action: click "离开联机" — modpack/src/NetMenus.cs:580 — `Run(Leave); Close()` → :621–625 SetActive(false) — panel disappears
5. user action: Esc — modpack/src/NetMenus.cs:627–634 `TickInput()` → `Close()`

CHAIN 5 — "自检（哪一环断了）" button shows the diagnostic page on the board
1. user action: click "自检（哪一环断了）" — modpack/src/NetMenus.cs:570–571 — `Close(); Run(ShowDiag)`
2. modpack/src/NetPatches.cs:190–195 — `ShowDiag` delegate: `_diagOpen = true; _diagClock = 0f; BoardPanel.Show(NetDiag.Page(_hosting))`
3. modpack/src/NetDiag.cs:40–261 — `Page(hosting)` returns the Chinese diagnostic text (labels 会话/世界时钟/B 的钱袋/建筑目录/…/本机时钟; footer "自检 N 项异常（Alt+J）" / "全部就绪。Alt+J 关闭")
4. modpack/src/NetPatches.cs:1278–1285 — `BoardPanel.Show`: Create on first call, `Set(_text,"text",content)`, SetActive(true)
5. modpack/src/NetPatches.cs:1315–1328 — board Canvas (sortingOrder 900) + Text (fontSize 15, CJK font, rich text, 620×340 at center+40) — user sees the self-check page
6. modpack/src/NetPatches.cs:489–490 — while `_diagOpen`, per-frame `BoardPanel.Show(NetDiag.Page(...))` rewrites the page; `Alt+J` toggles `_diagOpen` (same block)

CHAIN 6 — "态势板" / Alt+M shows the battle map on the board
1. user action: click "态势板" — modpack/src/NetMenus.cs:572–573 — `Close(); Run(ShowBoard)`
2. modpack/src/NetPatches.cs:196–201 — `ShowBoard` delegate: host gets `PushNotice("房主不需要态势板：世界就在这台机器上")`; guest flips `NetView.SetBoardOpen(!NetView.BoardOpen)` and hides board when closed
3. modpack/src/NetView.cs:55–76 — board string: "战场态势" + 休战/交战 color tag + 尸潮压力 + 延迟, ASCII grid rows, legend "P 你的小队 · B 对方的队伍 · Z 尸群 · H 主基地", chat line "对手说：…"
4. modpack/src/NetPatches.cs:1257 — `BoardPanel.Show(text)` — text delivered to the board
5. modpack/src/NetPatches.cs:1278–1285 / :1315–1328 — board text write + board construction — user sees the battle map with colored rich text

CHAIN 7 — "认领刚选中的建筑，作为我的总部" writes notices and issues a claim
1. user action: select a building in the native game (native action), then click the claim button — modpack/src/NetMenus.cs:588–589 — `Run(ClaimBase)`
2. modpack/src/NetPatches.cs:234–236 — `ClaimBase` delegate: host gets `PushNotice("房主已经有总部了，这个按钮是给客机用的")`
3. modpack/src/NetPatches.cs:237–249 — `NetPick.Last` / `PositionOf` guards with `PushNotice("先在游戏里点一栋楼把它的面板打开，再回来认领")`, `PushNotice("找不到这栋楼的位置，认领没发出去")`, then `PushNotice("正在认领这栋楼…")`
4. modpack/src/NetPatches.cs:1093–1099 — `PushNotice` (default 6s; overload takes seconds) — user sees a transient notice
5. modpack/src/NetPatches.cs:250 — `Issue(NetCmd.EncClaimBase(bx,bz,GuestOwner,1f,NextId()))` — network command issued
6. modpack/src/NetPatches.cs:858–860 — on result `if (!ok) PushNotice(detail)` else `PushNotice("基地认好了（再按 Alt+E 可换一栋）")` — user sees the outcome notice

CHAIN 8 — Faction demand becomes a decision prompt, answered with Alt+number
1. gameplay layer builds the prompt — modpack/src/FactionSystem.cs:292–310 — Title "【…】提出诉求", options "让步：给 …"/"拒绝：…"/"压下：…"
2. modpack/src/DecisionPanel.cs:58–62 — `Push(decision)` appends to Queue
3. modpack/src/ModPack.cs:375 / :377 — per-frame `SafeTick("faction", ...)` → modpack/src/FactionSystem.cs:501/512 `Tick()` → `DecisionPanel.Tick()`
4. modpack/src/DecisionPanel.cs:65–72 — `Tick`: dequeue to `_current`, `Show()`
5. modpack/src/DecisionPanel.cs:123–126 — `Show`: `Compose(_current)` → `ModPackHud.SetDecision(_text)`
6. modpack/src/DecisionPanel.cs:129–150 — Compose: `<b>Title</b>`, body, `<color=#E8C47A>` numbered options, `<color=#8FA3B0>` hint "按住 Alt 按数字选；…"
7. modpack/src/ModPackHud.cs:56–71 — `SetDecision`: sets `_decisionTarget=1`, `_decisionT=0`, `SetPanelActive(true)`, `ApplyDecisionVisual(0)`, `RefreshDecision()` → :314–318 writes `text` on _decisionText
8. modpack/src/ModPackHud.cs:235–273 — per-frame Tick eases `_decisionT` via HudMotion; :260–262 alpha ramp; :265–266 Slide/Scale — user sees the decision slip slide in at bottom-center
9. user action: hold Alt and press 1–4 — modpack/src/DecisionPanel.cs:77–83 — `Choose(index)` → :100–112 `option.Resolve()`, `ModPackHud.SetDecision("")`, `Advance()`

CHAIN 9 — Ignored decision expires and animates out
1. game day advances — modpack/src/DecisionPanel.cs:87–97 — `Expire(day)`: if `day > ExpiresOnDay`, `_current=null`, `_text=""`, `ModPackHud.SetDecision("")`, `expired.OnExpire()` (faction default "refused"), `Advance()`
2. modpack/src/ModPackHud.cs:62–66 — empty next sets `_decisionTarget = 0f` (animate out)
3. modpack/src/ModPackHud.cs:235–253 — per-frame Tick decreases `_decisionT` by `step = dt / HudMotion.ExitSeconds (0.18f)`; at `_decisionT <= 0.0005f` calls `SetPanelActive(false)`
4. modpack/src/ModPackHud.cs:256–273 / :301–309 — final alpha/position write and reflection `SetActive(false)` — user sees the prompt fade out and disappear

CHAIN 10 — Daily status line appears in the self-drawn HUD
1. per-frame — modpack/src/ModPack.cs:380–383 — `hud` SafeTick → `ModPackHud.Tick(Time.unscaledDeltaTime)`
2. modpack/src/ModPack.cs:388–392 — `Time.frameCount % 30 == 0` gate → `ModPackHud.SetStatus(SecurityControl... FrameBudget.Scale ...)`
3. modpack/src/ModPackHud.cs:84–97 — `StatusLine(...)`: if a chore is active uses `ContractBoard.StatusLine()`, else builds "今日 | 天气… · 库房… · 夜里… · 画面…"
4. modpack/src/ModPackHud.cs:49–55 — `SetStatus/SetSolarTerm/SetDecoyLine/SetNetLine` → `Refresh()`
5. modpack/src/ModPackHud.cs:100–160 — HUD Canvas + Panel + Label built once by `Apply`; :314–318-equivalent `Refresh` writes combined lines — user sees the stacked lines at bottom-left

CHAIN 11 — Discovered rooms update the room-finder label once per second
1. user action: config panel open — modpack/src/MenuInject.cs:695 — `NetDiscovery.StartScan()`
2. per-frame — modpack/src/NetPatches.cs:356 — `MenuInject.TickRooms(Time.unscaledDeltaTime)`
3. modpack/src/MenuInject.cs:899–915 — `_roomClock += dt`; at 1s reads `NetDiscovery.Peers()`; writes "还没找到房间，可以手动填 IP" or "找到 N 个房间，最近：…"
4. modpack/src/MenuInject.cs:693 — `_roomLabel` created as Text at (x=-100,y=-58,w=420,h=26) — user sees the changing discovery line under the IP field

CHAIN 12 — Multiplayer status line is injected under the game's own clock panel
1. boot — modpack/src/NetPatches.cs (via ModPack boot) — `NativePanelInject.Apply()` at modpack/src/NativePanelInject.cs:42–80
2. modpack/src/NativePanelInject.cs:67–74 — Harmony.Patch on `UI.TimePanelCanvas.Init` (parameterless overload) → `InitPostfix`
3. game constructs its clock panel → modpack/src/NativePanelInject.cs:106–118 — `InitPostfix` → `Attach`; reads field `parent`; NewGo "IFZ.ModPack.NetStatus"
4. modpack/src/NativePanelInject.cs:124–134 — SetParent under the clock panel's container; `AddComponent(TextMeshProUGUI)` — the row inherits native layout
5. modpack/src/NativePanelInject.cs:136–146 — fontSize 14, TMP font from "Microsoft YaHei", raycastTarget false, `SetText(_pending)`, `_row` cached — user sees a status row beneath the clock
6. per-frame — modpack/src/NetPatches.cs:1224 — `NativePanelInject.SetLine(line + alert)` (line from :1210–1211 with 工地/尸潮; :1234–1235 "B 库房 …")
7. modpack/src/NativePanelInject.cs:150–163 — `SetLine` writes text and toggles `enabled` by `_pending.Length > 0` — user sees live multiplayer status; empty string hides the row in single-player
8. disconnect — modpack/src/NetPatches.cs:776 — `NativePanelInject.SetLine("")` — row hidden
