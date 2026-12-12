using System.Reflection;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.GameSystems.Movement;
using Keen.Game2.Simulation.GameSystems.RangedAffectGenerators.Atmosphere;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Movement;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Definitions;
using Keen.VRage.Library.Utils;
using Keen.VRage.Multiplayer.SecureIds;
using Keen.VRage.Water;
using SE2Core;

namespace GimmeThrustMP.Game;

/// <summary>
/// Terminal Control Panel: when the selection holds thrusters, append their max thrust to the
/// block description (ControlPanelViewModel.DetailsInfo.Description, shown under the block name).
///
/// - UI thread (UpdateBlockDetailsInfo postfix): rated max thrust straight from the block
///   definitions on the client (works everywhere, also as a multiplayer client).
/// - Server thread (Scene.Tick postfix, single player): what each thruster can give right now
///   (power/fuel, on/off, thrust-class efficiency at the grid's air density / water), re-read
///   about once a second while the selection is shown, then posted back to the UI thread.
/// </summary>
internal static class ThrustGame
{
    public static FieldInfo? InspectedBlocksField;
    public static FieldInfo? TerminalScreenField;   // optional: SessionInGameUISessionComponent._terminalScreen

    private sealed class Request
    {
        public required ControlPanelViewModel Vm;
        public required List<EntityId> Ids;
        public required List<ThrusterReading> Rated;   // one per thruster, client-side rated values
        public required int SelectedBlocks;
        public required BlockDetailsInfo Base;          // the game's own info, before our text
        public BlockDetailsInfo? Shown;                 // what we last put on the VM
        public string? LastText;
        public DateTime Created = DateTime.UtcNow;
        public Entity?[]? Entities;                     // server thread only: resolved once
    }

    private static readonly object Gate = new();
    private static Request? _current;      // written on the UI thread, read on the server thread
    private static bool _pending;          // new request not yet evaluated on the server
    private static int _serverTicks;
    private static bool _loggedUi, _loggedServer;

    // ---------------- UI thread ----------------

    public static void OnDetailsInfoUpdated(ControlPanelViewModel vm)
    {
        var info = vm.DetailsInfo;
        if (info == null || InspectedBlocksField?.GetValue(vm) is not List<ControlPanelEntityViewModel> blocks || blocks.Count == 0)
        {
            Clear(vm);
            return;
        }

        var ids = new List<EntityId>();
        var rated = new List<ThrusterReading>();
        foreach (var b in blocks)
        {
            var def = b.Model?.Composite?.Definitions.OfType<ThrusterDefinition>().FirstOrDefault();
            if (def == null)
                continue;
            ids.Add(b.Model!.EntityId);
            rated.Add(new ThrusterReading { RatedN = def.ThrustPower, ThrustClass = def.ThrustClass.ToString() ?? "", Enabled = true, Powered = true, Efficiency = 1f });
        }
        if (rated.Count == 0)
        {
            Clear(vm);
            return;
        }

        var req = new Request { Vm = vm, Ids = ids, Rated = rated, SelectedBlocks = blocks.Count, Base = info };
        Apply(req, ThrustText.Format(rated, blocks.Count));
        lock (Gate)
        {
            _current = req;
            _pending = true;
        }
        if (!_loggedUi)
        {
            _loggedUi = true;
            Log.Write($"Terminal hook fired: {rated.Count} thruster(s) selected, rated {ThrustText.Force(rated.Sum(r => r.RatedN))}.");
        }
    }

    private static void Clear(ControlPanelViewModel vm)
    {
        lock (Gate)
        {
            if (_current != null && ReferenceEquals(_current.Vm, vm))
                _current = null;
        }
    }

    /// <summary>UI thread. Puts base description + our text on the VM.</summary>
    private static void Apply(Request req, string text)
    {
        if (req.LastText == text && req.Shown != null)
            return;
        var desc = req.Base.Description;
        var full = string.IsNullOrEmpty(desc) ? text : desc + "\n\n" + text;
        var info = new BlockDetailsInfo(req.Base.Title, full, req.Base.Icon);
        req.Shown = info;
        req.LastText = text;
        req.Vm.DetailsInfo = info;
    }

    // ---------------- server thread ----------------

    /// <summary>Scene.Tick postfix, every scene. Works only on the in-process server scene.</summary>
    public static void OnSceneTick(Scene scene)
    {
        var server = Sessions.Server;
        if (server == null || !ReferenceEquals(scene, server.Scene))
            return;

        Request? req;
        lock (Gate)
        {
            req = _current;
            if (req == null)
                return;
            bool due = _pending || ++_serverTicks >= 60;   // new selection: now; else ~1 s
            if (!due)
                return;
            _pending = false;
            _serverTicks = 0;
        }
        if (TerminalScreenField == null && DateTime.UtcNow - req.Created > TimeSpan.FromMinutes(15))
        {
            Clear(req.Vm);   // terminal probably closed long ago; stop polling
            return;
        }

        if (req.Entities == null)
        {
            // Resolve once per selection: TryGetEntity with a null context scans every tracked entity.
            ISecureEntityIds? secure = null;
            foreach (var c in server.SessionComponents.Components)
                if (c is ISecureEntityIds s) { secure = s; break; }
            if (secure == null)
                return;
            req.Entities = new Entity?[req.Ids.Count];
            for (int i = 0; i < req.Ids.Count; i++)
                req.Entities[i] = secure.TryGetEntity(req.Ids[i], null);
            int missing = req.Entities.Count(e => e == null);
            if (missing > 0)
                Log.Write($"{missing} of {req.Ids.Count} selected thruster(s) not found on the server; showing rated thrust only for those.");
        }

        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<ThrustClassesConfiguration>();
        var readings = new List<ThrusterReading>(req.Ids.Count);
        for (int i = 0; i < req.Ids.Count; i++)
        {
            var r = req.Rated[i];
            var entity = req.Entities[i];
            if (entity == null)
            {
                readings.Add(r);   // AvailableN stays null -> only rated shown
                continue;
            }
            try { readings.Add(Read(entity, r, cfg)); }
            catch (Exception ex)
            {
                // Block removed or grid closed since the selection: stop reading it.
                Log.Write($"Thruster read failed, dropping it: {ex.GetType().Name}: {ex.Message}");
                req.Entities[i] = null;
                readings.Add(r);
            }
        }

        if (!_loggedServer)
        {
            _loggedServer = true;
            Log.Write($"Server read: {string.Join("; ", readings.Select(x => $"{x.ThrustClass} rated {ThrustText.Force(x.RatedN)} now {(x.AvailableN.HasValue ? ThrustText.Force(x.AvailableN.Value) : "?")} eff {x.Efficiency:0.00} on={x.Enabled} powered={x.Powered}"))}");
        }

        var text = ThrustText.Format(readings, req.SelectedBlocks);
        Dispatcher.UIThread.Post(() => Hooks.Terminal.Run(() =>
        {
            // Only update if the panel still shows what we put there (selection unchanged).
            if (!ReferenceEquals(req.Vm.DetailsInfo, req.Shown))
            {
                lock (Gate)
                {
                    if (ReferenceEquals(_current, req))
                        _current = null;
                }
                return;
            }
            Apply(req, text);
        }));
    }

    private static ThrusterReading Read(Entity entity, ThrusterReading r, ThrustClassesConfiguration cfg)
    {
        ThrusterComponent? thruster = null;
        CubeBlockComponent? block = null;
        foreach (var c in entity.Components)
        {
            if (c is ThrusterComponent t) thruster = t;
            else if (c is CubeBlockComponent b) block = b;
        }
        if (thruster == null)
            return r;

        var def = thruster.Definition;
        r.RatedN = def.ThrustPower;
        r.ThrustClass = def.ThrustClass.ToString() ?? "";
        r.Enabled = !entity.Data.Has<DisabledTag>();

        float maxNow = def.ThrustPower;
        if (entity.Data.TryGet<ThrustData>(out var td))
            maxNow = td.MaxThrustPower;   // 0 when its power/fuel buffer isn't supplied
        r.Powered = maxNow > 0f || def.ThrustPower <= 0f;

        float density = 0f, water = 0f;
        var grid = block?.Grid?.Entity;
        if (grid != null)
        {
            if (grid.Data.TryGet<AirData>(out var air)) density = air.Density;
            if (grid.Data.TryGet<WaterSubmersionData>(out var sub)) water = sub.Submersion;
        }
        r.Efficiency = cfg.ThrustClasses.TryGetValue(def.ThrustClass, out var cls)
            ? GridMovementCollectorComponent.GetThrustEfficiency(in cls, density, water)
            : 1f;
        r.AvailableN = r.Enabled ? maxNow * r.Efficiency : 0f;
        return r;
    }

    /// <summary>Engine thread, 1 Hz: stop live refresh once the terminal is closed.</summary>
    public static void CheckTerminalOpen(Keen.VRage.Core.Game.Systems.Session client)
    {
        if (TerminalScreenField == null)
            return;
        foreach (var sc in client.SessionComponents.Components)
        {
            if (sc.GetType().Name != "SessionInGameUISessionComponent")
                continue;
            if (TerminalScreenField.GetValue(sc) == null)
                Reset();
            return;
        }
    }

    public static void Reset()
    {
        lock (Gate)
        {
            _current = null;
            _pending = false;
        }
    }
}
