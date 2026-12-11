# GrabRepair

BepInEx IL2CPP plugin for Fall Guys that fixes the creative-level grab bug
(ledges, trapezes and start flags letting go instantly, pushable ramps that cannot be dragged, weak speed boosts)
and the weak fans bug of update 21.3.3.

## Install
Put `GrabRepair.dll` in `BepInEx/plugins`.

## Triangles last fix
Bumper Triangles carry only editor helper pieces, but they still take up numbers in the
level's save order and can push the real pieces placed after them out of place. When you
save a level, the plugin now moves these objects to the end of the order. Nothing else
changes, and no objects are added or removed.

How to use:
1. Open your level in the editor.
2. Save it. The fix is applied on save, so a level made before installing the plugin
   only needs one new save.
3. Optionally, check `BepInEx/LogOutput.log` for a line like
   `N object(s) moved to the end of the level's order`.

If the log says `Do not save again`, leave the editor without saving and open the level again.

## Build
Create a `lib` folder next to the `.csproj` and copy in, from your game folder:
- from `BepInEx/core`: `BepInEx.Core.dll`, `BepInEx.Unity.IL2CPP.dll`, `Il2CppInterop.Runtime.dll`, `0Harmony.dll`
- from `BepInEx/interop` (created after launching the game once with BepInEx): the rest
  (`Assembly-CSharp.dll`, `Il2Cppmscorlib.dll`, `MT.FGClient.dll`, `TheMultiplayerGuys.FGCommon.dll`,
  `TheMultiplayerGuys.Utility.dll`, `UnityEngine.CoreModule.dll`, `Wushu.LevelEditor.Runtime.dll`)

Then run `dotnet build`.
