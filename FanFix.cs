using System;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;

namespace GrabRepair;

/// <summary>
/// Workaround for the "weak fans" bug of update 21.3.3.
///
/// The bug: the update added <c>FanWindVolume.IsOutsideFanColumn</c>, which gives no push once a body
/// is "further than 1" along a fan's wind column. A Creative fan measures that with its UNSCALED length
/// (<c>LevelEditorCOMMON_Fan._colliderDistance</c> uses the fan part's own local scale, always 1; the
/// size set in the editor is on the object's root). So a fan made x3 pushes over the first third of
/// its wind only. Before the update a body past that point was still pushed, with the last value of
/// the fan's force curve: the clamp for it is still in <c>CalculateFanForce</c>, right after the call.
///
/// The fix: take the one new test out (six bytes of the game's code in memory, a jump replaced by an
/// instruction that does nothing), once, the first time Tick runs. It is not put back. The rest of
/// the new check stays: it still asks the physics whether the body really is inside the fan's column.
///
/// Where the test sits is written in below (0x54 bytes into the function) and compared with what
/// 21.3.3 has there; if the game's code differs, nothing is written and the fix stays off.
/// </summary>
internal static class FanFix
{
    // The test, 0x54 bytes into FanWindVolume.IsOutsideFanColumn (game 21.3.3):
    //   0F 2F 35 .. .. .. ..        comiss xmm6, [1.0]        projectedProportion against 1
    //   0F 28 B4 24 E0 00 00 00     movaps xmm6, [rsp+0E0h]
    //   0F 87 0F 04 00 00           ja "return true"          the six bytes taken out
    // The four bytes left open say how far away the 1.0 is kept: they move with every game update.
    private const int TestAt = 0x54, JumpAt = 0x63;
    private static readonly byte[] Test =
    {
        0x0F, 0x2F, 0x35, 0, 0, 0, 0,
        0x0F, 0x28, 0xB4, 0x24, 0xE0, 0x00, 0x00, 0x00,
        0x0F, 0x87, 0x0F, 0x04, 0x00, 0x00,
    };
    private static readonly byte[] Nop = { 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00 };   // one instruction that does nothing

    private static bool _done;
    private static IntPtr _site;   // the jump, in the game's code

    internal static void Tick()
    {
        if (_done) return;
        _done = true;                 // one attempt, whatever comes of it
        if (!Locate()) return;        // Locate logs why
        if (!Write(Nop))
            Plugin.Log.LogWarning($"[FanFix] could not write to the game's code (error {Marshal.GetLastWin32Error()}): the fix stays off.");
    }

    /// <summary>Looks whether this game's code has the test where 21.3.3 has it.</summary>
    private static bool Locate()
    {
        try
        {
            IntPtr klass = IL2CPP.GetIl2CppClass("TheMultiplayerGuys.FGCommon.dll", "", "FanWindVolume");
            IntPtr method = klass == IntPtr.Zero ? IntPtr.Zero : IL2CPP.il2cpp_class_get_method_from_name(klass, "IsOutsideFanColumn", 3);
            if (method == IntPtr.Zero) return Fail("this game has no FanWindVolume.IsOutsideFanColumn (not 21.3.3's fan code)");
            IntPtr fn = Marshal.ReadIntPtr(method);   // a method's code address is the first thing in its record
            if (fn == IntPtr.Zero) return Fail("the method has no code address");

            for (int i = 0; i < Test.Length; i++)
                if ((i < 3 || i > 6) && Marshal.ReadByte(fn, TestAt + i) != Test[i])
                    return Fail("the check is not written the way 21.3.3 has it");

            _site = fn + JumpAt;
            Plugin.Log.LogInfo("[FanFix] found the new fan check.");
            return true;
        }
        catch (Exception e) { return Fail(e.GetType().Name + ": " + e.Message); }
    }

    private static bool Fail(string why)
    {
        Plugin.Log.LogWarning($"[FanFix] not applied: {why}. The game's code is left as it is.");
        return false;
    }

    private static bool Write(byte[] bytes)
    {
        var size = (UIntPtr)(uint)bytes.Length;
        if (!VirtualProtect(_site, size, PageExecuteReadWrite, out uint old)) return false;
        try { Marshal.Copy(bytes, 0, _site, bytes.Length); }
        finally
        {
            VirtualProtect(_site, size, old, out _);
            FlushInstructionCache(GetCurrentProcess(), _site, size);
        }
        return true;
    }

    private const uint PageExecuteReadWrite = 0x40;

    [DllImport("kernel32")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr address, UIntPtr size, uint protect, out uint oldProtect);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, UIntPtr size);
}
