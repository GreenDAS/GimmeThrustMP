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
///
/// The two threads share one "Request" (the current selection) through the Gate lock:
///   UI thread      writes a new Request whenever the player changes the selection.
///   server thread  reads it about once a second, computes live values, and posts the new text
///                  back to the UI thread (Avalonia UI may only be changed on its own thread).
/// </summary>
internal static class ThrustGame
{
    // Private game fields, looked up by name in Hooks.Declare() (reflection, because they aren't public).
    public static FieldInfo? InspectedBlocksField;
    public static FieldInfo? TerminalScreenField;   // optional: SessionInGameUISessionComponent._terminalScreen

    /// <summary>Everything about one Control Panel selection that both threads need.</summary>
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
    private static int _serverTicks;       // server ticks since the last live read (60 ticks ~ 1 second)
    private static bool _loggedUi, _loggedServer;   // log the first hit of each path once, for debugging

    // ---------------- UI thread ----------------

    /// <summary>
    /// UI thread, right after the game rebuilt the Control Panel's block details (the selection
    /// changed). Collects the selected thrusters, shows their rated thrust at once, and leaves a
    /// Request for the server thread to add live values to.
    /// </summary>
    public static void OnDetailsInfoUpdated(ControlPanelViewModel vm)
    {
        // The game's own details (title, description, icon) for the selection.
        var info = vm.DetailsInfo;
        if (info == null || InspectedBlocksField?.GetValue(vm) is not List<ControlPanelEntityViewModel> blocks || blocks.Count == 0)
        {
            Clear(vm);
            return;
        }

        // Keep only the selected blocks that are thrusters: a block is a thruster when its
        // composite definition contains a ThrusterDefinition. The definition holds the rated thrust.
        var ids = new List<EntityId>();
        var rated = new List<ThrusterReading>();
        var keys = new List<(string Id, string Guid, string Name)>();   // for asking the host as a guest
        string gridName = "";
        float gridMass = 0f;
        foreach (var b in blocks)
        {
            var def = b.Model?.Composite?.Definitions.OfType<ThrusterDefinition>().FirstOrDefault();
            if (def == null)
                continue;
            ids.Add(b.Model!.EntityId);
            rated.Add(new ThrusterReading { RatedN = def.ThrustPower, ThrustClass = def.ThrustClass.ToString() ?? "", Enabled = true, Powered = true, Efficiency = 1f });
            // The terminal's block id is a random GUID that the host's server also knows (it made it),
            // so the host can look the block up directly. Type + name are the fallback.
            keys.Add((b.Model.EntityId.EntityGuid.ToString("N"), def.Guid.ToString(), b.DisplayName ?? ""));
            if (gridName.Length == 0 && b.Model.GridModel is { } gm)
            {
                gridName = gm.DisplayName ?? "";
                gridMass = gm.Mass;
            }
        }
        if (rated.Count == 0)
        {
            Clear(vm);
            GuestAvail.Clear();
            return;
        }

        // Show the rated values straight away, then hand the selection to the server thread.
        var req = new Request { Vm = vm, Ids = ids, Rated = rated, SelectedBlocks = blocks.Count, Base = info };
        if (Sessions.Server == null)
        {
            // Multiplayer guest: no server here, so ask the host (GuestAvail). Its answer replaces
            // the status line while this selection is still the one shown.
            int selected = blocks.Count;
            string status = Hooks.Link.On
                ? GuestAvail.Select(gridName, gridMass, keys, rated, (readings, statusText) =>
                {
                    if (!ReferenceEquals(req.Vm.DetailsInfo, req.Shown))
                        return;   // selection changed
                    Apply(req, readings != null ? ThrustText.Format(readings, selected) : ThrustText.WithStatus(rated, selected, statusText ?? ""));
                })
                : "";
            Apply(req, status.Length > 0 ? ThrustText.WithStatus(rated, selected, status) : ThrustText.Format(rated, selected));
            Clear(vm);
            return;
        }
        GuestAvail.Clear();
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

    /// <summary>The selection has no thrusters: stop live updates for this panel.</summary>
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
        // Same text as last time: don't touch the UI (avoids needless redraws every second).
        if (req.LastText == text && req.Shown != null)
            return;
        // Build a new details object rather than editing the game's: setting DetailsInfo is what
        // makes the panel redraw, and keeping req.Base untouched lets us rebuild from it later.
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
        // Only the in-process server (single player, or hosting) has the live thruster state.
        // As a multiplayer guest Sessions.Server is null and nothing happens here.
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
            // Turn the UI's entity ids into the server's actual block entities.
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

        // The game's table of thrust classes (ion, atmospheric, hydrogen...) with their efficiency curves.
        var cfg = Singleton<DefinitionManager>.Instance.GetConfiguration<ThrustClassesConfiguration>();
        // Read every selected thruster's live state.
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

        // Build the text here, then switch to the UI thread to show it.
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

    /// <summary>
    /// Server thread. Fills in one thruster's live values:
    ///   available = (block on ? current max thrust : 0) x efficiency of its thrust class here.
    /// "Current max thrust" is already 0 when the block has no power or fuel.
    /// </summary>
    internal static ThrusterReading Read(Entity entity, ThrusterReading r, ThrustClassesConfiguration cfg)
    {
        // Find the thruster and block components on the entity. "is" also matches subclasses
        // (an exact-type lookup would miss them).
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

        // Air density and water submersion where the grid is now; they decide the efficiency.
        float density = 0f, water = 0f;
        var grid = block?.Grid?.Entity;
        if (grid != null)
        {
            if (grid.Data.TryGet<AirData>(out var air)) density = air.Density;
            if (grid.Data.TryGet<WaterSubmersionData>(out var sub)) water = sub.Submersion;
        }
        // Ask the game's own formula, so we match what the ship actually gets.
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
        // Find the in-game UI component; its private _terminalScreen is null while the terminal is closed.
        foreach (var sc in client.SessionComponents.Components)
        {
            if (sc.GetType().Name != "SessionInGameUISessionComponent")
                continue;
            if (TerminalScreenField.GetValue(sc) == null)
                Reset();
            return;
        }
    }

    /// <summary>Forget the current selection (terminal closed or world unloaded).</summary>
    public static void Reset()
    {
        GuestAvail.Clear();
        lock (Gate)
        {
            _current = null;
            _pending = false;
        }
    }
}
