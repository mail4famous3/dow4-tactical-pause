# Tactical Pause for Dawn of War IV

0.4.5 beta for Dawn of War IV Windows build 7087.119646 (December 10 patch). Press F8 to pause, give orders, then press the same key to resume. Orders for different squads can start a few simulation ticks apart.

## Installation

1. Install the [DoW4 BepInEx Pack](https://www.nexusmods.com/warhammer40000dawnofwariv/mods/2) and complete its first launch. The previous release was tested with Be.793 revision 2.
2. Close the game. Extract the binary ZIP into the inner DawnOfWar4 folder containing DawnOfWar4.exe. The DLL belongs at BepInEx/plugins/ActivePause.BepInEx.dll.
3. Launch through Steam. Check BepInEx/LogOutput.log for Active Pause Probe 0.4.5.

## Settings

After the first launch, close the game and edit BepInEx/config/local.dow4.activepause.cfg. Set PauseKey to a single key such as F8, Space, A, CapsLock, Mouse4 or Mouse5. Pick a key that works with your existing controls. Set ShowIndicator to false to hide the Tactical Pause label. Relaunch to apply changes.

Give the game focus and allow queued orders to start before pausing again. Multiplayer is unsupported. To uninstall, close the game and remove the plugin DLL.

## Building from source

Use a .NET SDK with net6.0 targeting support. Point BepDir at a BepInEx IL2CPP installation containing core, and InteropDir at the game's generated BepInEx/interop folder.

```sh
dotnet build ActivePause.csproj -c Release -p:BepDir="/path/to/BepInEx" -p:InteropDir="/path/to/BepInEx/interop"
```

Package bin/Release/net6.0/ActivePause.BepInEx.dll under BepInEx/plugins in the install ZIP.

## Credits

DoW4 BepInEx Pack by ToasterOven0714. Plugin code generated with OpenAI Codex, with direction and playtesting of the previous release by the mod author.
