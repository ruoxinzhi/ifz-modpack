# Nexus Mods 发布素材

> 上传时从这个文件复制。描述用 BBCode（N 网描述编辑器认这个）。
> 最后同步：2026-12-06，对应版本 1.3.6。

## Mod name

```
Co-op muster-ifz
```

## Summary（约 300 字符，N 网短描述）

```
Eight-player co-op and a broad survival overhaul for Infection Free Zone. Independent bases, one shared city, one horde. Hold the line together, trade, ally, or fight over the ruins.
```

## Description（BBCode，整段粘贴）

```
[b]Co-op muster-ifz[/b] turns Infection Free Zone into a shared city for up to eight players. Every player can keep a separate headquarters, storage, economy and squads while the same infected horde presses on everyone. Cooperate, trade, form a confirmed alliance, compete for buildings, or fight over resources.

[h]Multiplayer[/h]
[list]
[*][b]Three ways to connect[/b] — LAN, Steam, or the developer-hosted lobby. The lobby needs no port forwarding and no account; it's free and it's on whenever the mod is.
[*][b]Separate bases, shared map[/b] — each player runs their own headquarters, storage, economy and squads. Trading, alliances and territorial control are negotiated, not assumed.
[*][b]Version locked[/b] — host and guests must run the exact same mod and game build. A mismatch is refused with the reason in the log, never a silent failure.
[*][b]Auto-reconnect[/b] — dropped guests retry automatically. Returning players recover their previous colony; new players receive an independent identity and must choose and confirm their own headquarters.
[*][b]Diagnostics[/b] — an in-game panel shows link phase, drop reason and who is still handshaking.
[/list]

[h]Gameplay overhaul[/h]
[list]
[*][b]Vehicles[/b] — convoy logistics, a 45-second siege window, escort rules, and cargo loss if nobody comes to pick you up.
[*][b]Combat[/b] — damage model, minefields, overwatch, decoys, veterancy.
[*][b]Survival[/b] — morale, rationing, noise, infection, weather and solar terms across the year.
[*][b]Economy and building[/b] — trade, contracts, faction pressure, expeditions, base damage.
[*][b]Performance[/b] — parallel disk loading and frame-budget trimming.
[/list]

[h]Installation[/h]
[list=1]
[*]Download the archive and close the game.
[*]Extract it anywhere and run [b]install.cmd[/b].
[*]If it can't find the game folder, drag the [i]Infection Free Zone[/i] folder into the window.
[/list]
No BepInEx. No Python. No manual file editing. The installer drops one DLL, registers it in two manifests, and lays down a config. Uninstall is [b]uninstall.cmd[/b].

[h]Updates[/h]
On the main menu the mod asks GitHub once for a newer build and offers it. The download happens in-game; the DLL is swapped on exit, so a running session is never interrupted. To opt out, set [code]"Update": { "Enabled": false }[/code] in [code]IFZ.ModPack/modpack.json[/code].

[h]Notes[/h]
[list]
[*]Requires a legitimate copy of the game. No game files, art or decompiled code are bundled.
[*][b]UI is Chinese only.[/b] The game itself stays in your language; the mod's own menus, popups and error text are Chinese. An English pass is planned — say so in the comments if you want a ping when it ships.
[*]Host and guests need identical mod and game versions. One patch number apart is enough to be refused.
[*]8-player rooms occupy 8 relay seats; a relay node serves one guest per tunnel. Eight-player admission does not guarantee every public-network route can sustain the full traffic load.
[/list]

[h]Source and license[/h]
GPL-3.0. Source, issue tracker and the full changelog:
https://github.com/ruoxinzhi/ifz-modpack

[h]Found a bug?[/h]
Attach [code]IFZ.ModPack.log[/code] from the game folder. It is already scrubbed of user names, full IPs and Steam IDs.
```

## 分类与标签

- Category：`Miscellaneous`（IFZ 页面现有 mod 全在这个分类里，别自立门户）
- Tags：`Multiplayer`、`Co-op`、`Overhaul`、`Vehicles`、`Survival`
- Adult content：No
- 语言标注：`Chinese`（因为 UI 是中文），描述里已经写明了

## 上传前确认

- [ ] N 网账号已登录（上传全程用你自己的登录态，我不碰密码）
- [ ] 文件用 `dist/IFZ.ModPack-v1.3.6.zip`，不要传裸 DLL
- [ ] 版本号填 `1.3.6`
- [ ] 描述里中文 UI 那条别删——删了会被当成英文 mod，评论会炸

## 中文介绍（发国内社区用，不上 N 网）

一个兼玩法扩展与联机于一体的 mod。玩法扩展涵盖车辆、战斗、生存等多个方面；联机支持局域网、Steam，以及依托开发者免费提供的服务器、零门槛开房。最多八名玩家会在同一座城市里各自管理总部、居民、库存和小队，可以合作、贸易、结盟，也可以争夺建筑和资源。
