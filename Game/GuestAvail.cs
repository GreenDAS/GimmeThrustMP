using System.Globalization;
using Avalonia.Threading;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.Movement;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.WorldObjects.Characters;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.BlockOctrees;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using SE2Core;

namespace GimmeThrustMP.Game;

/// <summary>
/// "Available here" for multiplayer guests, over the shared link (PeLink, tag "GT").
///
/// Guest: when thrusters are selected in the terminal, sends the host
///   "req" = "&lt;seq&gt;;&lt;grid mass kg&gt;;&lt;grid name&gt;;&lt;thruster list&gt;"
/// where the list is "&lt;definition guid&gt;~&lt;block name&gt;" per thruster, comma-separated, names
/// escaped. Asks again about once a second while the selection stays.
/// Host: finds the player's grid by name (nearest to the player, mass breaks ties), matches each
/// thruster on it by definition and name, reads it exactly like single player (ThrustGame.Read) and
/// replies "rep" = "&lt;seq&gt;;ok;&lt;live list&gt;" (ThrustText.EncodeLive) or "&lt;seq&gt;;notfound".
///
/// The terminal's block ids can't be used: they are private to each player's terminal session.
/// Limit: several identical thrusters with the same name can't be told apart; each still gets one of
/// them, so a mixed on/off set of same-named thrusters may show the wrong ones as off.
/// </summary>
internal static class GuestAvail
{
    // ---------------- guest ----------------
    private sealed class Ask
    {
        public required int Seq;
        public required string Payload;               // request text without the seq
        public required List<ThrusterReading> Rated;  // client-side rated values, request order
        public required Action<List<ThrusterReading>?, string?> Show;   // UI: readings or status text
        public DateTime LastSent = DateTime.MinValue, LastReply = DateTime.UtcNow;
    }
    private static readonly object Gate = new();
    private static Ask? _ask;
    private static int _seq;
    private static bool _loggedAsk;

    /// <summary>Called from Hooks.Declare after PeLink.Define.</summary>
    public static void Setup(Action<HostState> alsoOnHostState)
    {
        PeLink.OnHostReceive = OnHostReceive;
        PeLink.OnGuestReceive = OnGuestReceive;
        PeLink.OnHostStateChanged = s =>
        {
            alsoOnHostState(s);
            Ask? ask;
            lock (Gate)
                ask = _ask;
            if (ask != null && s == HostState.No)
                Post(() => ask.Show(null, ThrustText.HostLacksPlugin));
        };
    }

    /// <summary>UI thread: guest selected thrusters. Returns the status line to show for now.</summary>
    public static string Select(string gridName, float gridMass, List<(string Id, string Guid, string Name)> thrusters,
        List<ThrusterReading> rated, Action<List<ThrusterReading>?, string?> show)
    {
        var ci = CultureInfo.InvariantCulture;
        // Big selections send only the ids (keeps the message under the link's 64-chunk limit);
        // the type + name fallback is then unavailable for them.
        bool idsOnly = thrusters.Count > 30;
        string list = string.Join(",", thrusters.Select(t => idsOnly ? t.Id + "~~" : t.Id + "~" + t.Guid + "~" + Uri.EscapeDataString(t.Name)));
        string payload = string.Create(ci, $"{MathF.Round(gridMass):0};{Uri.EscapeDataString(gridName)};{list}");
        lock (Gate)
            _ask = new Ask { Seq = ++_seq, Payload = payload, Rated = rated, Show = show };
        if (!_loggedAsk)
        {
            _loggedAsk = true;
            Log.Write($"Guest: {thrusters.Count} thruster(s) on '{gridName}' selected; asking the host (link state {PeLink.Host}).");
        }
        return PeLink.Host == HostState.No ? ThrustText.HostLacksPlugin : ThrustText.AskingHost;
    }

    public static void Clear()
    {
        lock (Gate)
            _ask = null;
    }

    /// <summary>Engine thread, 1 Hz (guest): send or refresh the request.</summary>
    public static void Tick()
    {
        Ask? ask;
        lock (Gate)
        {
            ask = _ask;
            if (ask == null || PeLink.Host != HostState.Yes || DateTime.UtcNow - ask.LastSent < TimeSpan.FromSeconds(1))
                return;
            ask.LastSent = DateTime.UtcNow;
        }
        PeLink.SendToHost("req", ask.Seq.ToString(CultureInfo.InvariantCulture) + ";" + ask.Payload);
    }

    /// <summary>Client thread: the host's reply.</summary>
    private static void OnGuestReceive(string kind, string payload)
    {
        if (kind != "rep")
            return;
        var f = payload.Split(';', 3);
        if (f.Length < 2 || !int.TryParse(f[0], out int seq))
            return;
        Ask? ask;
        lock (Gate)
        {
            ask = _ask;
            if (ask == null || ask.Seq != seq)
                return;   // reply to an older selection
            ask.LastReply = DateTime.UtcNow;
        }
        if (f[1] == "ok" && f.Length == 3)
        {
            var readings = new List<ThrusterReading>(ask.Rated);
            if (ThrustText.DecodeLive(f[2], readings))
            {
                Post(() => ask.Show(readings, null));
                return;
            }
        }
        if (f[1] == "notfound")
        {
            Post(() => ask.Show(null, ThrustText.HostNotFound));
            return;
        }
        Log.Write($"Guest: unreadable reply '{(payload.Length > 120 ? payload[..120] + "..." : payload)}'.");
    }

    private static void Post(Action a) => Dispatcher.UIThread.Post(() => Hooks.Terminal.Run(a));

    // ---------------- host ----------------
    private static readonly Dictionary<IdentityId, DateTime> LastServed = new();

    /// <summary>Server thread: a guest's request.</summary>
    private static void OnHostReceive(IdentityId player, string kind, string payload)
    {
        if (kind != "req")
            return;
        var server = Sessions.Server;
        if (server == null)
            return;
        lock (LastServed)
        {
            if (LastServed.TryGetValue(player, out var last) && DateTime.UtcNow - last < TimeSpan.FromMilliseconds(250))
                return;
            LastServed[player] = DateTime.UtcNow;
        }
        var f = payload.Split(';', 4);
        if (f.Length != 4)
            return;
        string seq = f[0];
        float.TryParse(f[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float mass);
        string gridName = Uri.UnescapeDataString(f[2]);
        var wanted = f[3].Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Split('~', 3))
            .Where(x => x.Length == 3)
            .Select(x => (Id: x[0], Guid: x[1], Name: Uri.UnescapeDataString(x[2])))
            .ToList();
        if (wanted.Count == 0)
            return;

        // 1. Exact: the terminal ids the guest got were made by this server, which still knows them.
        var exact = new Entity?[wanted.Count];
        int exactFound = 0;
        ISecureEntityIds? secure = null;
        foreach (var c in server.SessionComponents.Components)
            if (c is ISecureEntityIds s) { secure = s; break; }
        for (int i = 0; i < wanted.Count; i++)
        {
            if (secure == null || !Guid.TryParseExact(wanted[i].Id, "N", out var g))
                continue;
            if (IdCache.TryGetValue(g, out var e) && !InWorld(e, server))
            {
                IdCache.Remove(g);   // block removed since: look it up again
                e = null;
            }
            if (e == null)
            {
                try { e = secure.TryGetEntity(new EntityId(g), null); }
                catch { e = null; }
                if (e != null)
                {
                    if (IdCache.Count > 512)
                        IdCache.Clear();
                    IdCache[g] = e;
                }
            }
            if (e != null && HasThruster(e))
            {
                exact[i] = e;
                exactFound++;
            }
        }
        if (!_loggedIdLookup)
        {
            _loggedIdLookup = true;
            Log.Write($"Host: thruster lookup by terminal id: {exactFound} of {wanted.Count} found{(exactFound < wanted.Count ? "; the rest by grid + type + name" : "")}.");
        }

        // 2. Fallback for any not found: the grid by name, then thrusters on it by type + name.
        Entity? grid = null;
        if (exactFound < wanted.Count)
        {
            var (character, seat) = PlayerBody(server, player);
            grid = FindGrid(server, gridName, mass, character, seat);
        }
        if (grid == null && exactFound == 0)
        {
            Log.Write($"Host: player {player} asked about {wanted.Count} thruster(s) on '{gridName}' ({mass:0} kg): not found.");
            PeLink.SendToPlayer(player, "rep", seq + ";notfound");
            return;
        }

        // Thrusters on that grid, by "guid~name", each usable once (exact matches excluded).
        var pool = new Dictionary<string, Queue<Entity>>();
        var storage = grid?.TryGet<BlockOctreeComponent>();
        if (storage != null)
        {
            foreach (var block in storage.GetAllCubeBlocks())
            {
                if (block == null)
                    continue;
                var thruster = block.Entity.TryGet<ThrusterComponent>();
                if (thruster == null)
                {
                    foreach (var c in block.Entity.Components)
                        if (c is ThrusterComponent t) { thruster = t; break; }
                    if (thruster == null)
                        continue;
                }
                if (exact.Any(x => ReferenceEquals(x, block.Entity)))
                    continue;
                string key = thruster.Definition.Guid.ToString() + "~" + BlockName(block);
                if (!pool.TryGetValue(key, out var q))
                    pool[key] = q = new Queue<Entity>();
                q.Enqueue(block.Entity);
            }
        }

        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<ThrustClassesConfiguration>();
        var readings = new List<ThrusterReading>(wanted.Count);
        int found = 0;
        for (int i = 0; i < wanted.Count; i++)
        {
            var (_, guid, name) = wanted[i];
            var r = new ThrusterReading { Enabled = true, Powered = true, Efficiency = 1f };
            Entity? e = exact[i];
            if (e == null && pool.TryGetValue(guid + "~" + name, out var q) && q.Count > 0)
                e = q.Dequeue();
            if (e != null)
            {
                try
                {
                    r = ThrustGame.Read(e, r, cfg);
                    found++;
                }
                catch (Exception ex)
                {
                    Log.Write($"Host: thruster read failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
            readings.Add(r);
        }
        if (found == 0)
        {
            Log.Write($"Host: player {player}: none of {wanted.Count} thruster(s) matched on '{gridName}'.");
            PeLink.SendToPlayer(player, "rep", seq + ";notfound");
            return;
        }
        PeLink.SendToPlayer(player, "rep", seq + ";ok;" + ThrustText.EncodeLive(readings));
    }

    // Server thread only: terminal id GUID -> block entity (lookups scan the game's whole id table).
    private static readonly Dictionary<Guid, Entity> IdCache = new();
    private static bool _loggedIdLookup;

    private static bool InWorld(Entity e, Session server)
    {
        try { return ReferenceEquals(e.Scene, server.Scene); }
        catch { return false; }
    }

    private static bool HasThruster(Entity e)
    {
        foreach (var c in e.Components)
            if (c is ThrusterComponent)
                return true;
        return false;
    }

    private static string BlockName(CubeBlockComponent block)
    {
        try
        {
            if (block is FunctionalBlockComponent fb && !string.IsNullOrWhiteSpace(fb.DisplayName.RawText))
                return fb.DisplayName.EvaluateText();
            return block.Definition.LocalizableBlockTypeDisplayName.EvaluateText();
        }
        catch { return ""; }
    }

    /// <summary>The player's character and, if seated, the seat block, from the game's possession list.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]   // uses playtest-only game types: keep them out of callers' JIT
    private static (Entity? Character, Entity? Seat) PlayerBody(Session server, IdentityId player)
    {
        Entity? character = null, seat = null;
        foreach (var sc in server.SessionComponents.Components)
        {
            if (sc is not PossessionSessionComponent possession)
                continue;
            foreach (var e in possession.GetStack(player))
            {
                if (e == null)
                    continue;
                if (character == null && e.TryGet<CharacterComponent>() != null)
                    character = e;
                foreach (var c in e.Components)
                    if (c is SeatComponent)
                    {
                        seat ??= e;
                        break;
                    }
            }
            break;
        }
        return (character, seat);
    }

    /// <summary>The grid called name: the player's seat grid if it matches, else the nearest one with
    /// that name (within 2 km), preferring a mass match.</summary>
    private static Entity? FindGrid(Session server, string name, float mass, Entity? character, Entity? seat)
    {
        var seatGrid = seat?.TryGet<CubeBlockComponent>()?.Grid?.Entity;
        if (seatGrid != null && GridName(seatGrid) == name)
            return seatGrid;
        Vector3D? at = null;
        try { if (character != null) at = character.Data.GetWorldTransform().Position; }
        catch { }
        Entity? best = null;
        double bestScore = double.MaxValue;
        foreach (var g in server.GetEntitiesOfType<CubeGridComponent>())
        {
            if (GridName(g) != name)
                continue;
            double d = at is { } p ? Vector3D.Distance(g.Data.GetWorldTransform().Position, p) : 0;
            if (at != null && d > 2000)
                continue;
            float m = g.TryGet<GridMassComputerComponent>()?.ComputedMass ?? 0f;
            double score = d + (Math.Abs(m - mass) <= Math.Max(5f, mass * 0.01f) ? 0 : 100000);
            if (score < bestScore)
            {
                bestScore = score;
                best = g;
            }
        }
        return best;
    }

    private static string GridName(Entity grid)
    {
        try { return grid.TryGet<CubeGridComponent>()?.DisplayName.EvaluateText() ?? ""; }
        catch { return ""; }
    }

    public static void Reset()
    {
        Clear();
        lock (LastServed)
            LastServed.Clear();
    }
}
