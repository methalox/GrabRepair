using System;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using UnityEngine;

namespace GrabRepair;

/// <summary>
/// GrabRepair: fixes the creative-level "grab bug", where ledges, trapezes and flags let go
/// instantly and speed boosts are weak. The server numbers level pieces differently from the
/// client, so the plugin learns the offset from the server's answers and re-numbers the
/// client's pieces to match.
/// </summary>
[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
public class Plugin : BasePlugin
{
    public const string PluginGuid = "dev.methalox.grabrepair";
    public const string PluginName = "GrabRepair";
    public const string PluginVersion = "1.0.4";

    internal static new ManualLogSource Log;

    public override void Load()
    {
        Log = base.Log;

        try { new Harmony(PluginGuid).PatchAll(typeof(HarmonyPatches.GrabRepairPatches)); }
        catch (Exception e) { Log.LogWarning($"Hooks failed to apply: {e.Message}"); }

        try { AddComponent<GrabRepairTicker>(); }
        catch (Exception e) { Log.LogWarning($"Ticker failed to start: {e.Message}"); }

        Log.LogMessage($"{PluginName} v{PluginVersion} loaded.");
    }
}

/// <summary>Calls GrabRepair.Tick() and FanFix.Tick() once per frame.</summary>
public class GrabRepairTicker : MonoBehaviour
{
    public GrabRepairTicker(IntPtr ptr) : base(ptr) { }

    private void Update()
    {
        GrabRepair.Tick();
        FanFix.Tick();
    }
}
