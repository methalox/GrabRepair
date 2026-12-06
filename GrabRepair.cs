using System;
using System.Collections.Generic;
using FG.Common;
using FG.Common.Character;
using FG.Common.Character.MotorSystem;
using FG.Common.LevelEditor.Serialization;
using FGClient;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MPG.Utility;
using UnityEngine;

namespace GrabRepair;

/// <summary>
/// Workaround for the creative-level "grab bug" round (ledges, trapezes and start flags let
/// go at once, speed boosts are weak).
///
/// The bug: server and client each number a creative level's pieces 1..N at load. In a bugged round
/// the server has left out some editor-only helper pieces, so above such a helper its numbers are
/// lower than ours and it refuses every request that names a piece by our number.
///
/// The repair: read the server's answers and re-number the client's pieces to the server's list.
/// Runs of consecutive helper numbers are groups; the pieces above the r-th group are region r, and
/// in a region the server can only be lower by one amount, the shift. Each region's shift is scored
/// against the answers recorded there; ties and unanswered regions go to what leaving out whole
/// kinds of helper would give. Until the server has confirmed something under a shifted number only
/// a few shifted numberings are tried (MaxBlind*), then the stock numbering comes back.
///
/// First grab: BeforeRefusal corrects the running grab. First boost: BoostTick re-sends it.
/// Hooks: HarmonyPatches/GrabRepairPatches.
/// </summary>
internal static class GrabRepair
{
    private sealed class Piece
    {
        public GeometryHashID Comp;
        public uint Orig, Current;   // the number the client's pass gave it; the number it carries now
        public bool Helper;          // editor-only: the level destroys it right after the numbering
        public bool Lost;            // destroyed, or given another ID by the game since
        public string Kind;          // helpers: the sort of object it belongs to
    }

    /// <summary>A guess at what the server left out: every helper of some kinds, and the shift per region that gives.</summary>
    private sealed class Hypothesis { public int Size; public int[] Shift; }

    private struct OpenGrab
    {
        public float T;          // when the request now out was made
        public bool Usable;      // it names a numbered piece
        public uint Id;          // the number the request now out names
        public int Asks;         // corrections made while the grab ran
        public bool Answered;    // the server's "no" to the request now out is already recorded
    }

    private sealed class Boost
    {
        public SpeedBoostManager Manager;
        public SpeedBoostInstance Instance;
        public readonly List<uint> Sent = new();     // the numbers the requests named
        public readonly List<uint> Arches = new();   // the same pieces by the client's own numbers
        public ComponentType Comp;
        public float T, LocalMult, VerifiedAt;       // requests out; strength worked out locally; server's word first seen
        public bool Resent;                          // the corrected requests are out
    }

    private struct Answer { public int Region; public uint Orig; public int Shift; public bool Confirmed; }

    private const uint SequentialMax = 100000;       // the pass hands out 1..N; other IDs are near 2^32
    private const float RefusalWindow = 0.5f;        // a "no" comes within a round trip; a later unconfirmed end says nothing
    private const float MinRoundTrip = 0.04f;        // no answer can be back sooner
    private const int MaxAnswers = 96, MaxBlindTries = 6, MaxBlindPerRegion = 3, MaxAsksPerGrab = 3, MaxKinds = 10;
    private const float BoostGroupWindow = 0.05f;    // the pieces of one arch fire together
    private const float BoostSilence = 0.2f;         // the server verifies within 0.10 s; nothing by now = turned down
    private const float BoostSettle = 0.05f;         // its word can come in two messages
    // natural logs of: yes under the right number 95 %, yes under a wrong number 25 %
    private const double LnYesRight = -0.051, LnNoRight = -2.996, LnYesWrong = -1.386, LnNoWrong = -0.288;
    private const double RankStep = 0.02, SwitchMargin = 0.3;

    // where the round came from
    private static IntPtr _roundCgm;
    private static float _nextPoll;

    // this load's numbering
    private static readonly List<Piece> _pieces = new();
    private static readonly Dictionary<uint, Piece> _byCurrent = new();
    private static readonly Dictionary<uint, GameObject> _stock = new();   // the game's ID registry, copied before the first change
    private static bool _stockTaken, _unsafe;
    private static IntPtr _piecesCgm;
    private static float _numberedAt = -1000f;
    private static uint _maxId;
    private static uint[] _helperIds = Array.Empty<uint>();
    private static int[] _groupEnd = { 0 };          // [r] = helpers numbered below region r
    private static int _groups;
    private static Hypothesis[] _hyps;

    // the decision, per region: how many numbers lower the server is taken to be
    private static int[] _want = { 0 }, _have = { 0 };   // decided; what the pieces carry now
    private static int[] _answersIn = { 0 }, _blindIn = { 0 };
    private static bool[] _off = { false };          // follows the region below
    private static bool[] _offByBudget = { false };  // off only until something is confirmed under a shifted number
    private static readonly List<Answer> _answers = new();
    private static readonly Dictionary<IntPtr, OpenGrab> _open = new();
    private static bool _pending, _anyWorked, _gaveUp, _announced;
    private static int _blindTries;
    private static Boost _boost;

    /// <summary>The grab state of the local bean's running grab while it names a numbered piece, else zero.</summary>
    private static IntPtr _holdState;
    internal static IntPtr HoldState => _holdState;

    /// <summary>
    /// The running grab's request is young enough for the server's "no" to still come. An object grab
    /// (a pushable ramp being dragged) can last minutes; its snapshot hook only looks in this time.
    /// </summary>
    private const float HoldLife = 2f;
    private static float _holdT;
    internal static bool HoldFresh => _holdState != IntPtr.Zero && Time.realtimeSinceStartup - _holdT < HoldLife;

    // ── the round ────────────────────────────────────────────────────────────────

    internal static void Tick()
    {
        float now = Time.realtimeSinceStartup;
        if (_pending) ApplyPending(now);
        if (_boost != null) BoostTick(now);
        if (_retryPick != null) PickupRetry();
        if (_pickPtr != IntPtr.Zero && !_pickEarly && now - _pickT >= BoostSilence) PickupSilent();
        if (now < _nextPoll) return;
        _nextPoll = now + 0.5f;
        try { SyncRound(now); } catch { }
    }

    private static ClientGameManager LiveManager()
    {
        if (!SingletonBehaviour<GlobalGameStateClient>.HasInstance) return null;
        var view = SingletonBehaviour<GlobalGameStateClient>.Instance.GameStateView;
        if (view == null) return null;
        view.GetLiveClientGameManager(out ClientGameManager cgm);
        return cgm;
    }

    /// <summary>A new game manager is a new round: everything learned about the old one goes.</summary>
    private static void SyncRound(float now)
    {
        var cgm = LiveManager();
        IntPtr ptr = cgm != null ? cgm.Pointer : IntPtr.Zero;
        if (ptr == _roundCgm) return;
        _roundCgm = ptr;
        _open.Clear();

        // should the numbering ever run just before the manager exists, the fresh table is this round's
        if (ptr != IntPtr.Zero && _pieces.Count > 0 && _piecesCgm == IntPtr.Zero && now - _numberedAt < 60f)
        {
            _piecesCgm = ptr;
            return;
        }
        ClearNumbering();
    }

    private static void ClearNumbering()
    {
        _pieces.Clear();
        _byCurrent.Clear();
        _stock.Clear();
        _answers.Clear();
        _helperIds = Array.Empty<uint>();
        _groupEnd = new[] { 0 };
        _groups = 0;
        _hyps = null;
        _holdState = IntPtr.Zero;
        _boost = null;
        _maxId = 0;
        _blindTries = 0;
        _stockTaken = _unsafe = _pending = _anyWorked = _gaveUp = _announced = false;
        _piecesCgm = IntPtr.Zero;
        SizeRegions(1);
    }

    private static void SizeRegions(int regions)
    {
        _want = new int[regions];
        _have = new int[regions];
        _answersIn = new int[regions];
        _blindIn = new int[regions];
        _off = new bool[regions];
        _offByBudget = new bool[regions];
    }

    // ── the numbering pass ───────────────────────────────────────────────────────

    /// <summary>Before the game numbers a level: pieces that carry the server's numbers get their own back (the pass keeps numbers it finds).</summary>
    internal static void BeforeNumbering()
    {
        if (AllZero(_have)) return;
        try
        {
            var cgm = LiveManager();
            if (cgm != null && cgm.Pointer == _piecesCgm && _pieces.Count > 0) Apply(new int[_have.Length], cgm);
        }
        catch { }
    }

    /// <summary>Right after the numbering: which component got which number, which are helpers, and the regions they make.</summary>
    internal static void Numbered(bool online)
    {
        try
        {
            float now = Time.realtimeSinceStartup;
            SyncRound(now);
            ClearNumbering();
            if (!online) return;                              // the editor's own offline play: no server to disagree with

            var all = UnityEngine.Object.FindObjectsOfType<GeometryHashID>(true);
            int found = all != null ? all.Length : 0;
            var seen = new HashSet<uint>();
            for (int i = 0; i < found; i++)
            {
                var g = all[i];
                if (g == null) continue;
                uint id = g._hashID;
                if (id == 0 || id > SequentialMax) continue;
                var go = g.gameObject;
                if (go == null) continue;
                if (!seen.Add(id)) { _unsafe = true; continue; }

                bool helper = IsDestroyTarget(g, go) || go.name == "Placement_Collider";
                _pieces.Add(new Piece { Comp = g, Orig = id, Current = id, Helper = helper, Kind = helper ? KindOf(go) : null });
                if (id > _maxId) _maxId = id;
            }
            _pieces.Sort((a, b) => a.Orig.CompareTo(b.Orig));
            _piecesCgm = _roundCgm;
            _numberedAt = now;
            RebuildIndex();

            // helpers, lowest first, and the groups they form (runs of consecutive numbers)
            var helpers = new List<uint>();
            var ends = new List<int> { 0 };
            var kindNames = new List<string>();
            var helperKind = new List<int>();
            foreach (var p in _pieces)
            {
                if (!p.Helper) continue;
                if (helpers.Count > 0 && p.Orig != helpers[helpers.Count - 1] + 1) ends.Add(helpers.Count);
                helpers.Add(p.Orig);
                int kind = kindNames.IndexOf(p.Kind ?? "");
                if (kind < 0) { kind = kindNames.Count; kindNames.Add(p.Kind ?? ""); }
                helperKind.Add(kind);
            }
            if (helpers.Count > 0) ends.Add(helpers.Count);
            _helperIds = helpers.ToArray();
            _groupEnd = ends.ToArray();
            _groups = _groupEnd.Length - 1;
            SizeRegions(_groups + 1);
            BuildHypotheses(helperKind, kindNames.Count);
        }
        catch { ClearNumbering(); }
    }

    /// <summary>A FraggleDestroyables above this piece lists it (or an object it sits under, or its ID component) for destruction.</summary>
    private static bool IsDestroyTarget(GeometryHashID g, GameObject go)
    {
        try
        {
            var owners = go.GetComponentsInParent<FraggleDestroyables>(true);
            if (owners == null) return false;
            var self = go.transform;
            for (int i = 0; i < owners.Length; i++)
            {
                var d = owners[i];
                if (d == null) continue;
                var gos = d._gameObjectsToDestroy;
                for (int k = 0; gos != null && k < gos.Count; k++)
                {
                    var x = gos[k];
                    if (x != null && self.IsChildOf(x.transform)) return true;
                }
                var comps = d._componentsToDestroy;
                for (int k = 0; comps != null && k < comps.Count; k++)
                {
                    var c = comps[k];
                    if (c != null && c.Pointer == g.Pointer) return true;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>The sort of object a helper belongs to: the names of the three objects above it, without clone and copy marks.</summary>
    private static string KindOf(GameObject go)
    {
        try
        {
            string kind = "";
            var t = go.transform.parent;
            for (int i = 0; i < 3 && t != null; i++, t = t.parent)
            {
                string name = t.name ?? "";
                int cut = name.IndexOf('(');                  // "(Clone)", " (3)"
                kind += (cut > 0 ? name.Substring(0, cut) : name).Trim() + "/";
            }
            return kind;
        }
        catch { return ""; }
    }

    /// <summary>Every set of helper kinds, with the shift per region that leaving those kinds out gives.</summary>
    private static void BuildHypotheses(List<int> helperKind, int kinds)
    {
        _hyps = null;
        if (kinds == 0 || kinds > MaxKinds || _groups == 0) return;
        if ((long)(1 << kinds) * (_groups + 1) > 200000) return;

        var below = new int[kinds][];                         // [kind][region] = helpers of that kind numbered below the region
        for (int k = 0; k < kinds; k++) below[k] = new int[_groups + 1];
        for (int i = 0; i < helperKind.Count; i++)
        {
            int g = 1;
            while (_groupEnd[g] <= i) g++;                    // the group helper i is in
            for (int r = g; r <= _groups; r++) below[helperKind[i]][r]++;
        }

        var all = new Hypothesis[1 << kinds];
        for (int mask = 0; mask < all.Length; mask++)
        {
            var h = new Hypothesis { Shift = new int[_groups + 1] };
            for (int k = 0; k < kinds; k++)
            {
                if ((mask & (1 << k)) == 0) continue;
                h.Size++;
                for (int r = 1; r <= _groups; r++) h.Shift[r] += below[k][r];
            }
            all[mask] = h;
        }
        _hyps = all;
    }

    /// <summary>Number in use -> piece. A number two pieces carry at once names neither.</summary>
    private static void RebuildIndex()
    {
        _byCurrent.Clear();
        HashSet<uint> twice = null;
        foreach (var p in _pieces)
        {
            if (p.Lost || p.Helper) continue;
            if (!_byCurrent.TryAdd(p.Current, p)) (twice ??= new HashSet<uint>()).Add(p.Current);
        }
        if (twice != null)
            foreach (uint id in twice) _byCurrent.Remove(id);
    }

    // ── regions and shifts ───────────────────────────────────────────────────────

    private static bool IsHelper(uint orig) => Array.BinarySearch(_helperIds, orig) >= 0;
    private static bool AllZero(int[] shifts) => Array.TrueForAll(shifts, s => s == 0);
    private static bool Same(int[] a, int[] b) => a.AsSpan().SequenceEqual(b);

    /// <summary>The region a number lies in: 0 below the first helper, r above the r-th group of helpers.</summary>
    private static int RegionOf(uint orig)
    {
        int below = Array.BinarySearch(_helperIds, orig);     // helpers numbered below it
        if (below < 0) below = ~below;
        int r = _groups;
        while (_groupEnd[r] > below) r--;
        return r;
    }

    /// <summary>
    /// The shift to use in region r (r >= 1) given every answer recorded there: the one in use,
    /// unless another explains the answers better by more than SwitchMargin. After a refusal it
    /// returns -1 when every shift has been refused and none was ever confirmed.
    /// </summary>
    private static int Decide(int r, bool confirmed)
    {
        int max = _groupEnd[r];
        int cur = _want[r];

        if (!confirmed)
        {
            bool anyYes = false;
            var refusedShifts = new HashSet<int>();
            foreach (var a in _answers)
            {
                if (a.Region != r) continue;
                if (a.Confirmed) anyYes = true; else refusedShifts.Add(a.Shift);
            }
            if (!anyYes && refusedShifts.Count > max) return -1;
        }

        // the order shifts are preferred in when the answers do not tell them apart: what leaving out
        // whole kinds of helper would give (fewest kinds first, among the guesses that agree with the
        // other answered regions); then the shift of the region below; then, if that region lacks all
        // its helpers, this one lacking all of its own too; then upward; then downward
        var rank = new int[max + 1];
        for (int v = 0; v <= max; v++) rank[v] = -1;
        int n = 0;
        if (_hyps != null)
        {
            var fewest = new int[max + 1];
            for (int v = 0; v <= max; v++) fewest[v] = int.MaxValue;
            foreach (var h in _hyps)
            {
                int v = h.Shift[r];
                if (v <= max && h.Size < fewest[v] && Fits(h, r)) fewest[v] = h.Size;
            }
            while (true)
            {
                int pick = -1;
                for (int v = 0; v <= max; v++)
                    if (rank[v] < 0 && fewest[v] != int.MaxValue && (pick < 0 || fewest[v] < fewest[pick])) pick = v;
                if (pick < 0) break;
                rank[pick] = n++;
            }
        }
        int below = _want[r - 1] > max ? max : _want[r - 1];
        int size = _groupEnd[r] - _groupEnd[r - 1];
        if (rank[below] < 0) rank[below] = n++;
        if (below > 0 && _want[r - 1] == _groupEnd[r - 1] && below + size <= max && rank[below + size] < 0) rank[below + size] = n++;
        for (int v = below + 1; v <= max; v++) if (rank[v] < 0) rank[v] = n++;
        for (int v = below - 1; v >= 0; v--) if (rank[v] < 0) rank[v] = n++;

        double bestL = double.NegativeInfinity, curL = 0;
        int best = cur, bestRank = int.MaxValue;
        for (int v = 0; v <= max; v++)
        {
            double l = -RankStep * rank[v];
            foreach (var a in _answers)
            {
                if (a.Region != r) continue;
                if (a.Shift == v) l += a.Confirmed ? LnYesRight : LnNoRight;
                else l += a.Confirmed ? LnYesWrong : LnNoWrong;
            }
            if (v == cur) curL = l;
            if (l > bestL || (l == bestL && rank[v] < bestRank)) { bestL = l; best = v; bestRank = rank[v]; }
        }
        return best != cur && bestL - curL > SwitchMargin ? best : cur;
    }

    /// <summary>One outcome per piece and shift; a confirmation stays.</summary>
    private static void Record(int r, uint orig, int shift, bool confirmed)
    {
        for (int i = 0; i < _answers.Count; i++)
        {
            var a = _answers[i];
            if (a.Orig != orig || a.Shift != shift) continue;
            if (confirmed && !a.Confirmed) { a.Confirmed = true; _answers[i] = a; }
            return;
        }
        _answers.Add(new Answer { Region = r, Orig = orig, Shift = shift, Confirmed = confirmed });
        if (_answers.Count > MaxAnswers) _answers.RemoveAt(0);
    }

    /// <summary>The guess agrees with the shift in use in every region the server has answered in (other than one).</summary>
    private static bool Fits(Hypothesis h, int except)
    {
        for (int q = 1; q <= _groups; q++)
            if (q != except && !_off[q] && _answersIn[q] > 0 && h.Shift[q] != _want[q]) return false;
        return true;
    }

    /// <summary>Regions with no answer yet take what the helper kinds suggest (fewest kinds left out, the lower shift on a tie), or else the shift of the region below; so do regions that were switched off.</summary>
    private static void Follow()
    {
        for (int r = 1; r <= _groups; r++)
        {
            if (_off[r]) { _want[r] = _want[r - 1]; continue; }
            if (_answersIn[r] != 0) continue;
            int bestSize = int.MaxValue, best = -1;
            if (_hyps != null)
                foreach (var h in _hyps)
                {
                    if (h.Size > bestSize || !Fits(h, r)) continue;
                    if (h.Size < bestSize || h.Shift[r] < best) { bestSize = h.Size; best = h.Shift[r]; }
                }
            _want[r] = best >= 0 ? best : _want[r - 1];
        }
    }

    // ── grabs ────────────────────────────────────────────────────────────────────

    internal static bool IsOpen(MotorFunctionState state)
        => state != null && _open.ContainsKey(state.Pointer);

    /// <summary>The local bean starts a grab: note which number it names.</summary>
    internal static void GrabBegin(MotorFunctionState state, MotorFunctionWithGrabTarget function)
    {
        if (state == null || _pieces.Count == 0 || _groups == 0 || _unsafe) return;
        try
        {
            var character = state.MotorAgent?.Character;
            if (character == null || !character.IsLocalPlayer) return;
            var grab = new OpenGrab { T = Time.realtimeSinceStartup };
            var target = function != null ? function._grabTarget_k__BackingField : null;
            var jtd = target != null ? target._jtd : null;
            if (IsPassNumber(jtd))
            {
                grab.Id = jtd.objectIdentifier.m_NetworkID;
                grab.Usable = true;
            }
            _open[state.Pointer] = grab;
            _holdState = grab.Usable ? state.Pointer : IntPtr.Zero;
            _holdT = grab.T;
        }
        catch { }
    }

    /// <summary>
    /// Before the game handles a server snapshot for the ledge or trapeze function of the local bean
    /// while one of its grabs runs. The game ends an unconfirmed grab when a snapshot shows the bean
    /// in the function's idle state and covers the frame the grab began in. When that "no" leads to
    /// another numbering, the pieces are re-numbered at once, the running request gets the piece's
    /// new number and the state's begin frame moves up, so the game's own rule skips this "no" and
    /// waits for the answer to the corrected request. That answer is final. This is the one place
    /// where the repair changes what the game does with a server message.
    /// </summary>
    internal static void BeforeRefusal(MotorFunctionWithGrabTarget function, MotorTaskGrab task, NetMotorAgentStateSnapshot snapshot, int stateIndex)
    {
        try
        {
            if (function == null || snapshot == null) return;
            var state = function._currentState;
            if (state == null) return;
            IntPtr key = state.Pointer;
            if (key != _holdState) return;                    // not in the grab state whose begin was seen
            if (!_open.TryGetValue(key, out var grab) || !grab.Usable || grab.Answered) return;

            var states = function._orderedStates;
            if (states == null || stateIndex < 0 || stateIndex >= states.Count) return;
            var serverState = states[stateIndex];
            if (serverState == null || serverState.ID != function._firstStateID) return;
            uint snapFrame = snapshot._clientFrameNumber;
            if (snapFrame < state.StateBeginFrameNumber) return;

            float now = Time.realtimeSinceStartup;
            uint sent = grab.Id;
            grab.Answered = true;                             // recorded here, not a second time when the grab ends
            _open[key] = grab;
            if (!TakeAnswer(sent, false, now - grab.T, out Piece piece) || piece == null) return;
            if (grab.Asks >= MaxAsksPerGrab) return;   // applied after the grab instead

            uint next = piece.Orig - (uint)_want[RegionOf(piece.Orig)];
            uint frame = (uint)Time.frameCount;
            if (next == sent || snapFrame > frame) return;

            var cgm = LiveManager();
            if (cgm == null || cgm.Pointer != _piecesCgm) return;
            if (!Apply((int[])_want.Clone(), cgm)) return;
            if (piece.Lost || piece.Current != next) return;

            // the function's grab target and the grab task's copy of it (the game sends the task when it differs from what it last sent)
            var target = function._grabTarget_k__BackingField;
            var taskTarget = task != null ? task.target : null;
            int renamed = Rename(target != null ? target._jtd : null, sent, next);
            if (taskTarget != null && (target == null || taskTarget.Pointer != target.Pointer))
                renamed += Rename(taskTarget._jtd, sent, next);
            if (renamed == 0) return;

            state.StateBeginFrameNumber = frame + 1;          // the corrected request goes out with this frame or the next
            grab.Id = next;
            grab.T = now;
            _holdT = now;
            grab.Asks++;
            grab.Answered = false;
            _open[key] = grab;
        }
        catch { }
    }

    /// <summary>Gives a grab target's description the piece's new number, if it names the piece by the old one.</summary>
    private static int Rename(JointTargetDescription jtd, uint was, uint now)
    {
        if (jtd == null || jtd.objectType != JointTargetObjectType.Static) return 0;
        var id = jtd.objectIdentifier;
        if (id.m_NetworkID != was) return 0;
        id.m_NetworkID = now;
        jtd.objectIdentifier = id;
        return 1;
    }

    /// <summary>The grab ends: whether the server had confirmed it is its answer for the number its request named last.</summary>
    internal static void GrabEnd(MotorFunctionState state, bool confirmed)
    {
        try
        {
            IntPtr key = state.Pointer;
            if (key == _holdState) _holdState = IntPtr.Zero;
            if (!_open.Remove(key, out var grab) || !grab.Usable) return;
            if (!confirmed && grab.Answered) return;          // that "no" was recorded when it arrived
            float held = Time.realtimeSinceStartup - grab.T;
            if (!confirmed && held < MinRoundTrip) return;   // ended before the server can have seen the corrected request
            TakeAnswer(grab.Id, confirmed, held, out _);
        }
        catch { }
    }

    /// <summary>
    /// The server's answer to a request that named <paramref name="sentId"/>: recorded, and the
    /// numbering decided anew from all answers. True when that asks for another numbering than the
    /// pieces carry (it is then pending, for Tick, BeforeRefusal or BoostTick to apply).
    /// </summary>
    private static bool TakeAnswer(uint sentId, bool confirmed, float held, out Piece piece)
    {
        piece = null;
        try
        {
            if (!confirmed && held > RefusalWindow) return false;
            if (!_byCurrent.TryGetValue(sentId, out piece) || piece.Lost || piece.Helper) { piece = null; return false; }
            int r = RegionOf(piece.Orig);
            if (r == 0) return false;                         // numbered before any helper: nothing can have shifted it
            int used = (int)piece.Orig - (int)sentId;         // the shift this request went out under
            if (used < 0 || used > _groupEnd[r]) return false;

            var cgm = LiveManager();
            if (cgm == null || cgm.Pointer != _piecesCgm) return false;
            if (_gaveUp || _off[r]) return false;

            Record(r, piece.Orig, used, confirmed);
            _answersIn[r]++;

            if (confirmed && used > 0 && !_anyWorked)
            {
                // the server does answer to a shifted number in this round: regions that ran out of guesses may search again
                _anyWorked = true;
                Announce();
                for (int q = 1; q <= _groups; q++)
                    if (_offByBudget[q]) { _off[q] = false; _offByBudget[q] = false; }
            }

            int before = _want[r];
            int next = Decide(r, confirmed);
            if (next < 0) _off[r] = true;                     // every shift refused, none confirmed: not this repair's to fix
            else if (next != before)
            {
                // a shifted numbering the server has never confirmed anything under is a guess: only so many per round and per region
                if (next > 0 && !_anyWorked)
                {
                    if (++_blindTries > MaxBlindTries)
                    {
                        _gaveUp = true;                       // stock numbering for the rest of the round
                        Array.Clear(_want, 0, _want.Length);
                        _pending = true;
                        return false;
                    }
                    if (++_blindIn[r] > MaxBlindPerRegion) { _off[r] = true; _offByBudget[r] = true; }
                }
                if (!_off[r]) _want[r] = next;
            }
            Follow();
            // the other answered regions start their own order of preference from this one's shift
            for (int q = 1; q <= _groups; q++)
            {
                if (q == r || _off[q] || _answersIn[q] == 0) continue;
                int v = Decide(q, true);
                if (v >= 0) _want[q] = v;
            }
            Follow();
            return _pending = !Same(_want, _have);
        }
        catch { return false; }
    }

    /// <summary>One line in the BepInEx log, once per round: the bug is present and the pieces carry the server's numbers.</summary>
    private static void Announce()
    {
        if (_announced) return;
        _announced = true;
        try { Plugin.Log.LogInfo($"Bugged round: the server's piece numbers are lower by {string.Join("/", new ArraySegment<int>(_have, 1, _have.Length - 1))} (per region). Repaired."); }
        catch { }
    }

    // ── speed boosts ─────────────────────────────────────────────────────────────

    /// <summary>The local bean passes a speed arch piece: note which number the request names and how strong the client makes the boost.</summary>
    internal static void BoostAdded(SpeedBoostManager manager, JointTargetDescription applier)
    {
        if (manager == null || _pieces.Count == 0 || _groups == 0 || _unsafe || _gaveUp) return;
        try
        {
            if (!IsPassNumber(applier)) return;
            var character = manager._characterController;
            if (character == null || !character.IsLocalPlayer) return;
            var instance = manager._currentSpeedBoost;
            if (instance == null) return;
            uint id = applier.objectIdentifier.m_NetworkID;
            if (!_byCurrent.TryGetValue(id, out var piece)) return;

            float now = Time.realtimeSinceStartup;
            var b = _boost;
            if (b == null || b.Resent || b.VerifiedAt > 0f || now - b.T > BoostGroupWindow || b.Instance.Pointer != instance.Pointer)
            {
                // The game leaves the "verified" mark on once the server has verified a boost in the round, so
                // only the boosts before that can be told from ones it did not answer. Later ones are not watched.
                if (instance._serverVerified) { _boost = null; return; }
                b = _boost = new Boost { Manager = manager, Instance = instance, Comp = applier.componentType, T = now };
            }
            if (!b.Sent.Contains(id)) { b.Sent.Add(id); b.Arches.Add(piece.Orig); }
            b.LocalMult = instance._currentMovementSpeedMultiplier;
        }
        catch { }
    }

    /// <summary>
    /// The server's word on a boost that no verified boost came before. A boost the client starts
    /// dies after 1 s unless the server verifies it; the server does so within a round trip, at the
    /// strength it gives it, and sends nothing for a request it turns down.
    ///   verified at the client's strength          = confirmed
    ///   verified weaker (it took only some pieces) = refused
    ///   nothing after BoostSilence                 = refused
    /// Each is one answer for the arch. A refusal that leads to another numbering is followed by the
    /// arch's requests under the new numbers, once (the server takes them while the bean is within
    /// its range check of the arch, 3 m). What comes of those is no answer: after a weak boost
    /// several numberings would bring it to full strength, and after a silent one a late "yes" to
    /// the first requests looks the same.
    /// </summary>
    private static void BoostTick(float now)
    {
        try
        {
            var b = _boost;
            var instance = b.Instance;
            float held = now - b.T;
            bool verified = instance._serverVerified;
            bool full = instance._currentMovementSpeedMultiplier >= b.LocalMult - 0.01f;

            if (b.Resent)
            {
                if (verified && full) { _boost = null; Announce(); }
                else if (held > 1f) _boost = null;
                return;
            }

            if (verified)
            {
                if (b.VerifiedAt == 0f) b.VerifiedAt = now;
                if (now - b.VerifiedAt < BoostSettle) return;
            }
            else if (held < BoostSilence) return;
            _boost = null;

            if (verified && full) { TakeAnswer(b.Sent[0], true, 0f, out _); return; }
            if (!TakeAnswer(b.Sent[0], false, 0f, out _) || _gaveUp || _open.Count > 0) return;
            var cgm = LiveManager();
            if (cgm == null || cgm.Pointer != _piecesCgm || !Apply((int[])_want.Clone(), cgm)) return;

            // the arch's requests again, under the new numbers and with the time the game's own requests for this boost carry
            float start = instance._localStartedTime;
            int sent = 0;
            foreach (uint orig in b.Arches)
            {
                uint id = orig - (uint)_have[RegionOf(orig)];
                if (b.Sent.Contains(id)) continue;            // the server has had a request under this number already
                b.Manager.CreateActivationRequest(new JointTargetDescription(new MPGNetID(id), JointTargetObjectType.Static, b.Comp), start);
                sent++;
            }
            if (sent > 0) _boost = new Boost { Instance = instance, T = now, LocalMult = b.LocalMult, Resent = true };
        }
        catch { _boost = null; }
    }

    // ── re-numbering ─────────────────────────────────────────────────────────────

    private static void ApplyPending(float now)
    {
        try
        {
            // never under a grab that is still running (BeforeRefusal does that itself); an entry whose End never came does not hold this up for long
            if (_open.Count > 0)
            {
                List<IntPtr> stale = null;
                foreach (var kv in _open)
                    if (now - kv.Value.T > 5f) (stale ??= new List<IntPtr>()).Add(kv.Key);
                if (stale != null) foreach (var key in stale) _open.Remove(key);
                if (_open.Count > 0) return;
            }
            _pending = false;
            var cgm = LiveManager();
            if (cgm == null || cgm.Pointer != _piecesCgm || _pieces.Count == 0) return;
            if (!Same(_want, _have)) Apply((int[])_want.Clone(), cgm);
        }
        catch { _pending = false; }
    }

    /// <summary>
    /// Makes the client's pieces carry the numbers the server has when each region is lower by its
    /// shift (all 0 = as the game numbered them). The registry is rebuilt from the copy taken before
    /// the first change, so going back to all 0 restores it entry for entry.
    /// </summary>
    private static bool Apply(int[] shifts, ClientGameManager cgm)
    {
        var cache = cgm._geometryCache;
        if (cache == null) return false;

        if (!_stockTaken)
        {
            _stock.Clear();
            for (uint k = 1; k <= _maxId; k++)
                if (cache.TryGetValue(k, out GameObject registered) && registered != null) _stock[k] = registered;
            _stockTaken = true;
        }

        try
        {
            Renumber(shifts, cache);
            return true;
        }
        catch
        {
            // half-done is the one state that must not stay: put the game's own numbering back and leave this round alone
            _gaveUp = true;
            _pending = false;
            Array.Clear(_want, 0, _want.Length);
            try { Renumber(new int[_have.Length], cache); } catch { }
            return false;
        }
    }

    private static void Renumber(int[] shifts, Il2CppSystem.Collections.Generic.Dictionary<uint, GameObject> cache)
    {
        bool stock = AllZero(shifts);

        // 1. the registry: every stock entry moves to the server's number for it. Helper entries stay
        //    out of a shifted table (their objects are gone, and the server may not have them at all).
        for (uint k = 1; k <= _maxId; k++) cache.Remove(k);
        var used = new HashSet<uint>();
        foreach (var kv in _stock)
        {
            var go = kv.Value;
            if (go == null) continue;                         // destroyed since the copy was taken
            uint id = kv.Key;
            if (!stock)
            {
                if (IsHelper(kv.Key)) continue;
                id = kv.Key - (uint)shifts[RegionOf(kv.Key)];
            }
            if (used.Add(id)) cache.Add(id, go);
        }

        // 2. the pieces themselves: grabs read the number off the component when they start
        foreach (var p in _pieces)
        {
            if (p.Lost) continue;
            if (p.Comp == null || p.Comp._hashID != p.Current) { p.Lost = true; continue; }
            if (p.Helper) continue;                           // still alive although listed for destruction: leave it be
            uint id = p.Orig - (uint)shifts[RegionOf(p.Orig)];
            if (id == p.Current) continue;
            p.Comp._hashID = id;
            p.Current = id;
        }
        RebuildIndex();
        _have = (int[])shifts.Clone();

        // 3. speed arches and bounce boards name themselves by a copy of their number taken at level
        //    load: the game's own CacheNetIdentifier (it reads the number off the piece) is run on them again
        try
        {
            foreach (var arch in UnityEngine.Object.FindObjectsOfType<COMMON_SpeedArch>(true))
                if (arch != null && IsPassNumber(arch.Identifier)) arch.CacheNetIdentifier();
        }
        catch { }
        try
        {
            foreach (var board in UnityEngine.Object.FindObjectsOfType<Levels.COMMON_BounceBoard>(true))
                if (board != null && IsPassNumber(board.BounceBoardIdentifier)) board.CacheNetIdentifier();
        }
        catch { }
        // power-up pickups too, and they also sit in a table keyed by that number: every old entry
        // comes out first, then each pickup caches its new number (which puts it back in the table)
        try
        {
            var pickups = UnityEngine.Object.FindObjectsOfType<Levels.Powerups.COMMON_PowerupPickup>(true);
            if (SingletonBehaviour<PowerupCollectionManager>.HasInstance)
            {
                var table = SingletonBehaviour<PowerupCollectionManager>.Instance;
                foreach (var pick in pickups)
                    if (pick != null && IsPassNumber(pick.PowerupPickupIdentifier)) table.UnregisterPowerupPickup(pick.PowerupPickupIdentifier);
                foreach (var pick in pickups)
                    if (pick != null && IsPassNumber(pick.PowerupPickupIdentifier)) pick.CacheNetIdentifier();
            }
        }
        catch { }
    }

    // ── power-up pickups ─────────────────────────────────────────────────────────

    private const float PickupReach = 2.5f;                   // the game lets a bean take a pickup from 3 m

    private static IntPtr _pickPtr;                           // the pickup the local bean's last request named,
    private static uint _pickId;                              // the number it named itself by,
    private static PowerupSO _pickSo;                         // and the power-up it held
    private static bool _pickResent;                          // that request was this repair's one repeat
    private static MotorFunctionPowerup _pickMf;              // the bean's power-up function that holds the pending request
    private static float _pickT;                              // when it went out
    private static bool _pickEarly;                           // its refusal was already taken after BoostSilence
    private static Levels.Powerups.COMMON_PowerupPickup _retryPick;   // a refilled pickup to ask for again next frame
    private static FallGuysCharacterController _retryBean;

    /// <summary>The local bean asks the server for a pickup's power-up.</summary>
    internal static void PickupRequested(MotorFunctionPowerup mf, PowerupSO powerup, IPowerupPickup pickup)
    {
        _pickPtr = IntPtr.Zero;
        _pickResent = false;
        _pickEarly = false;
        _pickMf = mf;
        _pickT = Time.realtimeSinceStartup;
        if (_pieces.Count == 0 || _groups == 0 || _unsafe || _gaveUp) return;
        try
        {
            var pick = pickup?.TryCast<Levels.Powerups.COMMON_PowerupPickup>();
            if (pick == null || !IsPassNumber(pick.PowerupPickupIdentifier)) return;
            _pickId = pick.PowerupPickupIdentifier.objectIdentifier.m_NetworkID;
            _pickSo = powerup;
            _pickPtr = pick.Pointer;
        }
        catch { _pickPtr = IntPtr.Zero; }
    }

    /// <summary>The server granted it: an answer like a confirmed grab's.</summary>
    internal static void PickupConfirmed()
    {
        if (_pickPtr == IntPtr.Zero) return;
        _pickPtr = IntPtr.Zero;
        TakeAnswer(_pickId, true, 0f, out _);
    }

    /// <summary>
    /// The server refused it and the game has put the pickup back: an answer like a refused grab's.
    /// If it asks for a new numbering, that is applied at once where no grab is running, and the
    /// pickup gets back the power-up it held. The game puts it back empty (that is why it never
    /// returned), while the server still has it. Where the numbering did change, the game's own
    /// pickup step runs once more next frame (PickupRetry), so the first touch gets the power-up.
    /// A refused repeat says nothing sure (the bean may have left the pickup's reach): no answer
    /// is taken from it, the pickup is only filled again.
    /// </summary>
    internal static void PickupFailed(Levels.Powerups.COMMON_PowerupPickup pick, FallGuysCharacterController bean)
    {
        if (pick == null || pick.Pointer != _pickPtr) return;
        _pickPtr = IntPtr.Zero;
        bool resent = _pickResent || _pickEarly;             // its refusal is on record already, or it says nothing sure
        try
        {
            bool applied = false;
            if (!resent)
            {
                if (!TakeAnswer(_pickId, false, 0f, out _) || _gaveUp) return;
                if (_open.Count == 0)
                {
                    var cgm = LiveManager();
                    applied = cgm != null && cgm.Pointer == _piecesCgm && Apply((int[])_want.Clone(), cgm);
                }
            }
            if (_pickSo == null || pick._selectedPowerup != null) return;
            if (pick._pickupState != Levels.Powerups.COMMON_PowerupPickup.PowerupPickupState.Generated) return;
            pick._selectedPowerup = _pickSo;
            pick.SetVisualsForPowerup(_pickSo);
            if (applied && bean != null) { _retryPick = pick; _retryBean = bean; }
        }
        catch { }
    }

    /// <summary>
    /// No answer to a pickup request for BoostSilence. The server stays silent about a request it refuses, and the
    /// game itself only gives up after 1.5 s and more, when the bean is long past the pickup. So the silence is
    /// taken as the refusal now. If that leads to a new numbering, the request, which is still pending in the
    /// bean's equip task, is renamed to the pickup's new number, the way a running grab is.
    /// </summary>
    private static void PickupSilent()
    {
        _pickEarly = true;
        try
        {
            if (!TakeAnswer(_pickId, false, 0f, out var piece) || piece == null || _gaveUp || _open.Count > 0) return;
            var cgm = LiveManager();
            if (cgm == null || cgm.Pointer != _piecesCgm || !Apply((int[])_want.Clone(), cgm)) return;
            var task = _pickMf != null ? _pickMf._equipPowerupTask : null;
            var target = task != null ? task.PowerupEquipTarget : null;
            uint next = piece.Current;
            if (target == null || next == _pickId || Rename(target.PickupIdentifier, _pickId, next) == 0) { return; }
            _pickId = next;
        }
        catch { }
    }

    /// <summary>The frame after a refusal that changed the numbering: the bean is still at the pickup, so the game's own pickup step runs again.</summary>
    private static void PickupRetry()
    {
        var pick = _retryPick;
        var bean = _retryBean;
        _retryPick = null;
        _retryBean = null;
        try
        {
            if (pick == null || bean == null || !bean.IsLocalPlayer || _gaveUp || _open.Count > 0) return;
            if (pick._selectedPowerup == null || pick._pickupState != Levels.Powerups.COMMON_PowerupPickup.PowerupPickupState.Generated) return;
            var cgm = LiveManager();
            if (cgm == null || cgm.Pointer != _piecesCgm) return;
            if ((bean.transform.position - pick.transform.position).sqrMagnitude > PickupReach * PickupReach) return;
            pick.ApplyPowerup_Local(bean);
            _pickResent = _pickPtr != IntPtr.Zero;            // PickupRequested ran inside it
        }
        catch { }
    }

    /// <summary>The identifier is a number handed out by the level's numbering pass.</summary>
    private static bool IsPassNumber(JointTargetDescription id)
    {
        if (id == null || id.objectType != JointTargetObjectType.Static) return false;
        uint number = id.objectIdentifier.m_NetworkID;
        return number != 0 && number <= SequentialMax;
    }
    
    // ── triangles last fix ─────────────────────────────────────────────────────────

    /// <summary>Prefab name (as the object is called) -> every numbered piece of it is an editor helper.</summary>
    private static readonly Dictionary<string, bool> _carrier = new(StringComparer.Ordinal);

    private static int _carriersInSave = -1;      // of the save that is running, for the note after it
    private static bool _movedInSave;

    /// <summary>In front of LevelSaver.PopulateSchema.</summary>
    internal static void BeforeSave()
    {
        _carriersInSave = -1;
        _movedInSave = false;
        try { Reorder(); }
        catch (Exception e) { Plugin.Log.LogWarning($"Fix not applied to this save: {e.Message}"); }
    }

    /// <summary>After LevelSaver.PopulateSchema: what the save wrote at the end of its list of objects.</summary>
    internal static void AfterSave(UGCLevelDataSchema schema)
    {
        if (_carriersInSave <= 0 || schema == null) return;
        try
        {
            var others = schema.OtherObjects;
            int n = others != null ? others.Length : 0;
            int show = Math.Min(Math.Min(_carriersInSave, n), 6);
            var tail = new List<string>();
            for (int i = n - show; i < n; i++)
            {
                var s = others[i];
                tail.Add(s != null ? (s.Name ?? "?") : "?");
            }
            Plugin.Log.LogInfo($"Save written{(_movedInSave ? " (order changed in this save)" : "")}: {n} other objects, " +
                               $"{_carriersInSave} helper carriers; the last {show}: {string.Join(", ", tail)}");
        }
        catch { }
    }

    private static int Count()
    {
        var all = LevelIO.PlaceableObjects;
        return all != null ? all.Count : 0;
    }

    private static LevelEditorPlaceableObject[] Snapshot(out int n)
    {
        var all = LevelIO.PlaceableObjects;
        n = all != null ? all.Count : 0;
        var objs = new LevelEditorPlaceableObject[n];
        if (n == 0) return objs;
        var arr = new Il2CppReferenceArray<LevelEditorPlaceableObject>(n);
        all.CopyTo(arr, 0);
        for (int i = 0; i < n; i++) objs[i] = arr[i];
        return objs;
    }

    private static void Reorder()
    {
        var objs = Snapshot(out int n);
        if (n == 0) return;

        var carries = new bool[n];
        int first = -1, carriers = 0;
        for (int i = 0; i < n; i++)
        {
            var o = objs[i];
            if (ReferenceEquals(o, null)) continue;
            if (!Carries(o)) continue;
            carries[i] = true;
            carriers++;
            if (first < 0) first = i;
        }
        _carriersInSave = carriers;
        if (carriers == 0 || n - first == carriers) return;          // none, or they are last already

        // everything from the first carrier on is taken out and put back: it must all be readable first
        int tail = n - first;
        var guids = new Il2CppSystem.Guid[tail];
        for (int i = 0; i < tail; i++)
        {
            var o = objs[first + i];
            if (ReferenceEquals(o, null))
            {
                Plugin.Log.LogWarning("The level's list holds an empty entry; order left as it is.");
                return;
            }
            guids[i] = o.GetGuid();
        }

        // out: last to first, so that the slots come back in rising order
        int removedFrom = n;
        bool clean = true;
        for (int i = n - 1; i >= first; i--)
        {
            int before = Count();
            LevelIO.RemoveGameObject(guids[i - first]);
            if (Count() != before - 1) { clean = false; break; }      // not filed under its own GUID: stop and undo
            removedFrom = i;
        }

        // back in: the others in their old order, then the carriers in theirs (or, when stopped, exactly as it was)
        var order = new List<LevelEditorPlaceableObject>(tail);
        if (clean)
        {
            for (int i = first; i < n; i++) if (!carries[i]) order.Add(objs[i]);
            for (int i = first; i < n; i++) if (carries[i]) order.Add(objs[i]);
        }
        else
        {
            for (int i = removedFrom; i < n; i++) order.Add(objs[i]);
        }

        int lost = 0;
        foreach (var o in order)
        {
            try { LevelIO.AddPlaceableObject(o); }
            catch
            {
                try { LevelIO.AddPlaceableObject(o); }
                catch (Exception e) { lost++; Plugin.Log.LogError($"An object could not be put back into the level's list: {e.Message}"); }
            }
        }

        int now = Count();
        if (lost > 0 || now != n)
        {
            Plugin.Log.LogWarning($"The level's list went from {n} to {now} objects. Do not save again: leave the editor and open the level again.");
            return;
        }
        if (!clean)
        {
            Plugin.Log.LogWarning("An object is not filed under its own GUID; order put back as it was.");
            return;
        }

        // is the list now in the wanted order?
        var after = Snapshot(out int n2);
        bool asWanted = n2 == n;
        for (int i = 0; asWanted && i < tail; i++)
        {
            var a = after[first + i];
            asWanted = !ReferenceEquals(a, null) && a.Pointer == order[i].Pointer;
        }
        if (!asWanted)
        {
            Plugin.Log.LogWarning($"The level's list did not take the wanted order ({carriers} helper carriers, {n} objects); nothing is lost.");
            return;
        }

        _movedInSave = true;
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int i = first; i < n; i++)
        {
            if (!carries[i]) continue;
            string name = NameOf(objs[i]);
            kinds[name] = kinds.TryGetValue(name, out int c) ? c + 1 : 1;
        }
        var parts = new List<string>();
        foreach (var kv in kinds) parts.Add($"{kv.Value} x {kv.Key}");
        Plugin.Log.LogInfo($"{carriers} object(s) moved to the end of the level's order ({n} objects, {tail - carriers} passed): {string.Join(", ", parts)}");
    }

    private static string NameOf(LevelEditorPlaceableObject o)
    {
        try { return (o.name ?? "").Replace("(Clone)", "").Trim(); }
        catch { return ""; }
    }

    /// <summary>
    /// True for an object that has numbered pieces and every one of them is an editor helper (deleted
    /// before play): today the Bumper Triangles only. Such an object loses nothing by being numbered
    /// last. An object with a real numbered piece next to a helper stays where it is.
    /// </summary>
    private static bool Carries(LevelEditorPlaceableObject o)
    {
        string name = NameOf(o);
        if (name.Length == 0) return false;
        if (_carrier.TryGetValue(name, out bool known)) return known;

        bool carrier = name.IndexOf("Feature_Triangle", StringComparison.OrdinalIgnoreCase) >= 0;
        if (!carrier)
        {
            try
            {
                var ids = o.GetComponentsInChildren<GeometryHashID>(true);
                int pieces = 0, helpers = 0;
                for (int i = 0; ids != null && i < ids.Length; i++)
                {
                    var g = ids[i];
                    var go = g != null ? g.gameObject : null;
                    if (go == null) continue;
                    pieces++;
                    if (go.name == "Placement_Collider" || IsDestroyTarget(g, go)) helpers++;
                }
                carrier = pieces > 0 && helpers == pieces;
            }
            catch { carrier = false; }
        }
        _carrier[name] = carrier;
        return carrier;
    }
}
