using System;
using FG.Common;
using FG.Common.Character;
using FG.Common.LevelEditor.Serialization;
using HarmonyLib;

namespace GrabRepair.HarmonyPatches;

/// <summary>
/// The hooks of <see cref="GrabRepair"/> (workaround for the creative-level grab bug), applied at startup.
/// Every prefix returns nothing, so the game's method always runs; reference, int and bool parameters only.
/// The grabhooks run on state changes; the two snapshot hooks run once per server snapshot and cost one static read outside a running grab.
/// </summary>
internal class GrabRepairPatches
{
    [HarmonyPatch(typeof(MotorFunctionMantleStateGrab), nameof(MotorFunctionMantleStateGrab.Begin))]
    [HarmonyPostfix]
    private static void MantleBegin(MotorFunctionMantleStateGrab __instance)
        => GrabRepair.GrabBegin(__instance, __instance._motorFunctionMantle);

    [HarmonyPatch(typeof(MotorFunctionMantleStateGrab), nameof(MotorFunctionMantleStateGrab.End))]
    [HarmonyPrefix]
    private static void MantleEnd(MotorFunctionMantleStateGrab __instance)
    {
        if (GrabRepair.IsOpen(__instance)) GrabRepair.GrabEnd(__instance, __instance._HasServerConfirmedGrab_k__BackingField);
    }

    [HarmonyPatch(typeof(MotorFunctionSwingStateGrab), nameof(MotorFunctionSwingStateGrab.Begin))]
    [HarmonyPostfix]
    private static void SwingBegin(MotorFunctionSwingStateGrab __instance)
        => GrabRepair.GrabBegin(__instance, __instance._motorFunctionSwing);

    [HarmonyPatch(typeof(MotorFunctionSwingStateGrab), nameof(MotorFunctionSwingStateGrab.End))]
    [HarmonyPrefix]
    private static void SwingEnd(MotorFunctionSwingStateGrab __instance)
    {
        if (GrabRepair.IsOpen(__instance)) GrabRepair.GrabEnd(__instance, __instance._HasServerConfirmedGrab_k__BackingField);
    }

    [HarmonyPatch(typeof(MotorFunctionGrabStateGrab), nameof(MotorFunctionGrabStateGrab.Begin))]
    [HarmonyPostfix]
    private static void GrabBegin(MotorFunctionGrabStateGrab __instance)
        => GrabRepair.GrabBegin(__instance, __instance.MotorFunctionGrab);

    [HarmonyPatch(typeof(MotorFunctionGrabStateGrab), nameof(MotorFunctionGrabStateGrab.End))]
    [HarmonyPrefix]
    private static void GrabEnd(MotorFunctionGrabStateGrab __instance)
    {
        if (GrabRepair.IsOpen(__instance)) GrabRepair.GrabEnd(__instance, __instance._HasServerConfirmedGrab_k__BackingField);
    }

    // the pass that numbers a creative level's pieces
    [HarmonyPatch(typeof(LevelEditorGeometryHashUtils), nameof(LevelEditorGeometryHashUtils.GenerateUniqueHashesForGeometries))]
    [HarmonyPrefix]
    private static void BeforeNumbering() => GrabRepair.BeforeNumbering();

    [HarmonyPatch(typeof(LevelEditorGeometryHashUtils), nameof(LevelEditorGeometryHashUtils.GenerateUniqueHashesForGeometries))]
    [HarmonyPostfix]
    private static void Numbered(bool __0) => GrabRepair.Numbered(__0);

    [HarmonyPatch(typeof(SpeedBoostManager), nameof(SpeedBoostManager.AddSpeedBoost))]
    [HarmonyPostfix]
    private static void BoostAdded(SpeedBoostManager __instance, JointTargetDescription applier)
        => GrabRepair.BoostAdded(__instance, applier);

    // where the game ends a grab the server said "no" to: BeforeRefusal may correct the running grab first
    [HarmonyPatch(typeof(MotorFunctionMantle), nameof(MotorFunctionMantle.ApplyUrgentUnbufferedStateSnapshot))]
    [HarmonyPrefix]
    private static void MantleSnapshot(MotorFunctionMantle __instance, NetMotorAgentStateSnapshot stateSnapshot, int stateIndex)
    {
        if (GrabRepair.HoldState == IntPtr.Zero) return;
        MotorTaskGrab task = null;
        try { task = __instance._grabTask; } catch { }
        GrabRepair.BeforeRefusal(__instance, task, stateSnapshot, stateIndex);
    }

    [HarmonyPatch(typeof(MotorFunctionSwing), nameof(MotorFunctionSwing.ApplyUrgentUnbufferedStateSnapshot))]
    [HarmonyPrefix]
    private static void SwingSnapshot(MotorFunctionSwing __instance, NetMotorAgentStateSnapshot stateSnapshot, int stateIndex)
    {
        if (GrabRepair.HoldState == IntPtr.Zero) return;
        MotorTaskGrab task = null;
        try { task = __instance._grabTask; } catch { }
        GrabRepair.BeforeRefusal(__instance, task, stateSnapshot, stateIndex);
    }

    // Object grabs. A pushable ramp's colliders are child objects with their own piece number, and the game
    // names a grabbed collider by its own number before it looks for the moving body's network ID
    // (GrabTarget.FindAndSetJointTargetDescription), so a ramp cannot be dragged in a bugged round. The grab
    // function ends a refused grab in its own ShouldApplyStateSnapshot, by the same rule as a ledge grab.
    [HarmonyPatch(typeof(MotorFunctionGrab), nameof(MotorFunctionGrab.ShouldApplyStateSnapshot))]
    [HarmonyPrefix]
    private static void GrabSnapshot(MotorFunctionGrab __instance, NetMotorAgentStateSnapshot stateSnapshot, int stateIndex)
    {
        if (!GrabRepair.HoldFresh) return;
        MotorTaskGrab task = null;
        try { task = __instance._grabTask; } catch { }
        GrabRepair.BeforeRefusal(__instance, task, stateSnapshot, stateIndex);
    }

    // power-up pickups: the request, the server's yes, and the game's own "failed" handler (no address shared, tools/re "who")
    [HarmonyPatch(typeof(MotorFunctionPowerup), nameof(MotorFunctionPowerup.RequestPowerupEquip_Local))]
    [HarmonyPrefix]
    private static void PickupRequested(MotorFunctionPowerup __instance, PowerupSO __0, IPowerupPickup __4) => GrabRepair.PickupRequested(__instance, __0, __4);

    [HarmonyPatch(typeof(MotorFunctionPowerup), nameof(MotorFunctionPowerup.ConfirmPowerupEquip_Local))]
    [HarmonyPostfix]
    private static void PickupConfirmed() => GrabRepair.PickupConfirmed();

    [HarmonyPatch(typeof(Levels.Powerups.COMMON_PowerupPickup), nameof(Levels.Powerups.COMMON_PowerupPickup.OnPowerupPickedFailed_Local))]
    [HarmonyPostfix]
    private static void PickupFailed(Levels.Powerups.COMMON_PowerupPickup __instance, FallGuysCharacterController __0) => GrabRepair.PickupFailed(__instance, __0);
    
    // triangle bumpers fix: in front of every save the Bumper Triangles go to the
    [HarmonyPatch(typeof(LevelSaver), nameof(LevelSaver.PopulateSchema))]
    [HarmonyPrefix]
    private static void BeforeSave() => GrabRepair.BeforeSave();

    [HarmonyPatch(typeof(LevelSaver), nameof(LevelSaver.PopulateSchema))]
    [HarmonyPostfix]
    private static void AfterSave(UGCLevelDataSchema __result) => GrabRepair.AfterSave(__result);
}
