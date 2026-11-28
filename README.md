# 🎵 TLD Radio Sync

> **⚠️ Vibe-Coded Mod Notice:** This mod was **vibe-coded with AI**! It was built by inspecting *The Long Drive*'s assemblies via reflection and hooking into its internal Steamworks P2P & radio classes. Expect rough edges, experimental behavior, and feel free to fork/improve it!

A **BepInEx 5** mod for **The Long Drive** that synchronizes **Custom Radio** playback across players in multiplayer over Steamworks P2P.

---

## ✨ Features

- **Track Sync:** Whatever custom track the host plays, all connected players automatically switch to the matching track.
- **Playback Position Sync:** Periodically syncs playback timestamps so everyone hears the same part of the song (with configurable desync tolerance).
- **Play / Pause Sync:** Toggling the radio on/off as the host syncs to clients.
- **On-Screen Status HUD:** Small overlay in the top-right corner showing connection role (`Host (DJ)` / `Client` / `Disconnected`) and current track.
- **Manual Resync (`F8`):** Press `F8` to force a sync broadcast (host).
- **Independent Volume:** Each player keeps their own in-game radio volume.

---

## 📋 Requirements

1. **The Long Drive** (Steam — multiplayer branch)
2. **BepInEx 5.x** (`win_x64` / Mono)
3. **Same audio files on all players' PCs:** Every player must have the same custom songs in their `Documents\TheLongDrive\CustomRadio\` folder (matched by filename).

---

## 🚀 Installation (Players)

1. Download and extract **BepInEx 5.x (`win_x64`)** into your *The Long Drive* game folder.
2. Run the game once and close it so `BepInEx/plugins/` is generated.
3. Put `TLDRadioSync.dll` into:
   ```
   <The Long Drive>\BepInEx\plugins\TLDRadioSync.dll
   ```
4. Make sure all friends install the mod and share the same `CustomRadio` folder!

---

## 🛠️ Building from Source

1. Install the **.NET SDK** (or Visual Studio 2022).
2. Update `GameDir` in `TLDRadioSync.csproj` (or pass `-p:GameDir="path\to\The Long Drive"`):
   ```powershell
   dotnet build -c Release -p:GameDir="D:\SteamLibrary\steamapps\common\The Long Drive"
   ```
3. Copy `bin\Release\TLDRadioSync.dll` into `<The Long Drive>\BepInEx\plugins\`.

---

## ⚙️ Configuration

After launching the game once, a config file is generated at:
```
<The Long Drive>\BepInEx\config\com.tldmods.radiosync.cfg
```

| Setting | Default | Description |
|---------|---------|-------------|
| `SyncInterval` | `5` | How often (seconds) the host broadcasts playback state |
| `MaxDesyncTolerance` | `1.5` | Maximum time drift (seconds) before seeking |
| `ForceResyncKey` | `F8` | Key to manually trigger sync |
| `ShowSyncUI` | `true` | Toggle top-right status overlay |
| `DebugLogging` | `false` | Enable verbose P2P debug logs |

---

## 🔍 How It Works (Under the Hood)

*The Long Drive* uses **Steamworks.NET (`SteamNetworking`)** P2P packets rather than Photon PUN. This mod:
- Hooks `syncScript.Update` via Harmony to listen on **Steam P2P Channel 1** (leaving the game's Channel 0 untouched).
- Hooks `custommusicscript.LoadRandomSong` and `radioscript.TurnRadio` to broadcast changes immediately when the host changes tracks or toggles the radio.
- Reads `mainscript.customRadio` and `mainscript.closestRadioToPlayer` via reflection.

---

## 📜 License

[MIT](LICENSE)
