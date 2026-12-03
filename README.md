# GrabRepair

BepInEx IL2CPP plugin for Fall Guys that fixes the creative-level grab bug
(ledges, trapezes and flags letting go instantly, weak speed boosts).

## Install
Put `GrabRepair.dll` in `BepInEx/plugins`.

## Build
Create a `lib` folder next to the `.csproj` and copy in, from your game folder:
- from `BepInEx/core`: `BepInEx.Core.dll`, `BepInEx.Unity.IL2CPP.dll`, `Il2CppInterop.Runtime.dll`, `0Harmony.dll`
- from `BepInEx/interop` (created after launching the game once with BepInEx): the rest
  (`Assembly-CSharp.dll`, `Il2Cppmscorlib.dll`, `MT.FGClient.dll`, `TheMultiplayerGuys.FGCommon.dll`,
  `TheMultiplayerGuys.Utility.dll`, `UnityEngine.CoreModule.dll`, `UnityEngine.InputLegacyModule.dll`,
  `Wushu.LevelEditor.Runtime.dll`, `Mediatonic.Catapult.ClientSdk.Runtime.dll`, `mvvmbindings.dll`)

Then run `dotnet build`.
