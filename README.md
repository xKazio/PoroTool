<p align="center"><img src="docs/logo.png" width="150" alt="A fluffy poro sticking its tongue out"></p>
<h1 align="center">Poro Tool</h1>
<p align="center">A small desktop companion for League of Legends.<br>
<a href="https://github.com/xKazio/PoroTool/releases/latest"><b>Download the latest version</b></a></p>

![A quick look at Poro Tool](docs/preview.webp)

## In champ select and in game

- **Live board** — your champ-select teammates' Riot IDs (even while names are hidden), with rank, LP, win rate, champion record and last games on a card each; in game the enemy team too. Ranks and games come from your local client, win rates and champion records from u.gg, which gets the players' Riot IDs for that (Settings > Player data turns it off).
- **Build for your pick** — once you lock in: u.gg's most played runes, spells, items and skill order for your champion and role, and one click to export them into League.
- **Auto-accept** the ready check.
- **Multi-search** — open an OP.GG / DeepLoL / U.GG / Tracker.gg lookup for the revealed players, or click a card for just that player's profile.
- **Dodge** — leave champ select now, or arm a last-second dodge that fires just before the game starts. Riot no longer lets apps leave ranked/normal champ select, so there Poro Tool closes League and starts it again (a normal dodge, ~15–30 s); where the client still allows quitting it just leaves. Both buttons slide in when champ select starts and leave with it.
- **Ragequeue** — one click to start your usual queue, with optional auto pick & lock (a pick order: if your champion is banned or taken, the next one is picked), auto ban, auto dodge (re-queues after the dodge timer) and auto runes (u.gg's most played page for your champion and assigned role).
- **MENTAL** — for your own good: blocks Ranked Solo/Duo. Start that queue and you're right back in the lobby; every other queue works.
- **Discord status** — shows League on your Discord profile with your rank and, as the big image, your summoner icon or the champion / skin you're playing. Your name can be hidden; then it shows the champion you're playing instead. No setup: it connects on its own.
- **Update notifications** — tells you when a new version is on GitHub and opens the release page.
- **Runs in the background** — closing the window keeps Poro Tool in the tray next to the clock, and *Settings* can start it with Windows, so auto-accept, Ragequeue and the Discord status are ready whenever you open League.

![Champ select: your team, the enemy picks and your build](docs/champ-select.png)

<details><summary>In game</summary>

![Both teams in game](docs/in-game-view.png)

</details>

## Loot and collection

- **Bulk disenchant / upgrade** champion shards, skin shards, emotes, ward skins, icons and eternals — no client animations, no clicking one shard at a time.
- **Forge companions and emotes** in batches.
- **Open chests and capsules** with a chosen recipe, repeated as many times as you want.
- **Remove challenge tokens** from your profile banner (the client no longer lets you clear them).
- **Chat rank** — set the rank friends see when hovering your icon in chat (Solo/Duo or TFT).
- **Profile background** — browse every champion's skin splashes and set any of them as your profile background.
- **Chat status** — set a custom status message.
- **Purchase dates** — a sortable list of your champions with the date you bought them.
- **Buy missing champions** — buys every champion you don't own with Blue Essence, cheapest first, and leaves the rest when the essence runs out. Never spends RP.
- **Friends cleanup** — search and tick friends on a checklist, then bulk unfriend or block them in one go.
- **API console** — send raw requests to the LCU and inspect the responses.

<details><summary>Loot and profile backgrounds</summary>

![Loot](docs/loot.jpg)
![Profile backgrounds](docs/backgrounds.jpg)

</details>

(The players in the pictures are made up.)

Poro Tool talks to the official local League Client API (LCU) — the same one the client itself uses. It doesn't touch the game, doesn't read memory and doesn't automate gameplay.

## Download

Grab `PoroTool.exe` from the [latest release](https://github.com/xKazio/PoroTool/releases/latest) — it's a single portable file, no installer and nothing else to download.

**Requirements:** Windows with .NET Framework 4.8, which is preinstalled on Windows 10 (version 1903 and newer) and Windows 11. On older Windows install [.NET Framework 4.8](https://dotnet.microsoft.com/download/dotnet-framework/net48) first.

## Usage

1. Start the League client and log in.
2. Run `PoroTool.exe` — the status bar at the bottom shows when it connects.
3. Join a lobby or a champ select and the **Live** tab comes up by itself. For loot, open **Loot**, pick a category, adjust the amounts, choose *Disenchant* / *Upgrade* / *Forge* and confirm.

If it doesn't connect, give it a few seconds after logging in. Running Poro Tool as administrator can help on some setups.

If an automation (auto pick/ban, dodge) misbehaves, `%LocalAppData%\PoroTool\poro.log` shows every request it sent and what the client answered.

## Building

Requires the [.NET SDK](https://dotnet.microsoft.com/download) (any recent version — the app itself targets .NET Framework 4.8, which ships with Windows 10/11, so end users don't need to install anything):

```
dotnet build PoroTool.sln
```

The output lands in `PoroTool/bin/Debug/net48/`.

## License

Poro Tool is free to use, also while streaming or making videos. The code is here so you can see what the app does, not to be re-released: please don't re-upload it, publish copies or modified versions of it, or sell it without asking first. The full terms are in [LICENSE](LICENSE) (PolyForm Strict 1.0.0); parts made by others are listed in [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES.md).

## Legal

Poro Tool isn't endorsed by Riot Games and doesn't reflect the views or opinions of Riot Games or anyone officially involved in producing or managing League of Legends. League of Legends and Riot Games are trademarks or registered trademarks of Riot Games, Inc. League of Legends © Riot Games, Inc.
