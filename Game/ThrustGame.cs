using System.Reflection;
using Avalonia.Threading;
using Keen.Game2.Client.UI.TerminalScreen;
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Movement;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Multiplayer.SecureIds;
using GreensUtil;
using SE2Core;
// greensutil's classes, named in full so they can't be confused with game types of the same name.
using GGrid = GreensUtil.Grid;
using GThruster = GreensUtil.Thruster;

namespace GimmeThrustMP.Game;

/// <summary>
/// Terminal Control Panel: when the selection holds thrusters, append their max thrust to the
/// block description (ControlPanelViewModel.DetailsInfo.Description, shown under the block name).
///
/// - UI thread (UpdateBlockDetailsInfo postfix): rated max thrust straight from the block
///   definitions on the client (works everywhere, also as a multiplayer guest).
/// - "Available here" (what each thruster can give right now: on/off, power/fuel, thrust-class
///   efficiency at the grid's air density), re-read about once a second while the selection is shown:
///   * Single player and host: read on the in-process server (Scene.Tick postfix on the server
///     scene), which also knows how deep the grid is in water.
///   * Multiplayer guest (since 2026-12-15, Dan's choice: guest only, no host plugin needed): worked
///     out from the guest's own game. The Control Panel already holds, for every selected block, the
///     game's own status models (FunctionalDetailModel.Working, PowerableDetailModel.Enabled /
///     Supplied), which the server keeps up to date for the terminal. So nothing has to be looked up:
///     we read the very blocks the player selected. The only other input is the air density, read
///     from the guest's own copy of the grid the terminal was opened on (its AirData is synced to
///     every player). Water depth is known only to the host, so a guest counts the ship as dry.
///
/// Built on greensutil (2026-12-16): sessions come from Greens, the server finds each selected
/// thruster with TerminalIds + Thruster inside a Lookup (Dan's ID rule: 5 tries, every failure logged),
/// grids are greensutil Grid objects (air density, water), and thrust efficiency is Thruster.Efficiency.
///
/// The threads share one "Request" (the current selection) through the Gate lock:
///   UI thread      writes a new Request whenever the player changes the selection.
///   server thread  (single player / host) reads it about once a second, computes live values, and
///                  posts the new text back to the UI thread (Avalonia UI may only be changed there).
///   client thread  (guest) reads the air density about once a second and posts it to the UI thread,
///                  which then reads the selected blocks' status models and shows the text.
/// </summary>
internal static class ThrustGame
{
    // Private game fields, looked up by name in Hooks.Declare() (reflection, because they aren't public).
    public static FieldInfo? InspectedBlocksField;
    public static FieldInfo? TerminalScreenField;   // optional: SessionInGameUISessionComponent._terminalScreen

    // This plugin's log as a greensutil PluginLog (the same file SE2Core's Log writes to), for Lookup.
    private static PluginLog PLog => PluginLog.For("GimmeThrustMP");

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
        // Server thread only (single player / host): one id lookup per selected thruster (retried
        // once a second, up to 5 times, every failure logged), and the grids they sit on.
        public Lookup<GThruster>[]? Finds;
        public Dictionary<Entity, GGrid?>? Grids;

        // Multiplayer guest only (Guest = true): what the UI thread needs to read the live state,
        // and where the client thread reads the air density.
        public bool Guest;
        public List<ControlPanelEntityViewModel>? Blocks;   // the selected thrusters' Control Panel entries, same order as Rated
        public List<ThrusterDefinition>? Defs;              // their block definitions (rated thrust, thrust class)
        public Entity? Interacted;                          // client entity the terminal was opened on (a block)
        public DateTime NextClientRead;                     // client thread: next air density read
        public Lookup<GGrid>? AirGrid;                      // client thread: the terminal's grid, with its air data
    }

    private static readonly object Gate = new();
    private static Request? _current;      // written on the UI thread, read on the server thread
    private static bool _pending;          // new request not yet evaluated on the server
    private static int _serverTicks;       // server ticks since the last live read (60 ticks ~ 1 second)
    private static bool _loggedUi, _loggedServer, _loggedGuest;   // log the first hit of each path once, for debugging

    // UI thread only: the terminal screen most recently opened (only one is open at a time), so a
    // guest's selection can find the block the terminal was opened on. Weak, so a closed screen can
    // be garbage-collected.
    private static WeakReference<TerminalScreenViewModel>? _terminal;

    // ---------------- UI thread ----------------

    /// <summary>TerminalScreenViewModel ctor postfix (guest feature): remember the terminal screen.</summary>
    public static void OnTerminalBuilt(TerminalScreenViewModel terminal) =>
        _terminal = new WeakReference<TerminalScreenViewModel>(terminal);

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
        var thrusterBlocks = new List<ControlPanelEntityViewModel>();   // guest: read their status models later
        var defs = new List<ThrusterDefinition>();
        foreach (var b in blocks)
        {
            var def = b.Model?.Composite?.Definitions.OfType<ThrusterDefinition>().FirstOrDefault();
            if (def == null)
                continue;
            ids.Add(b.Model!.EntityId);
            rated.Add(new ThrusterReading { RatedN = def.ThrustPower, ThrustClass = def.ThrustClass.ToString() ?? "", Enabled = true, Powered = true, Efficiency = 1f });
            thrusterBlocks.Add(b);
            defs.Add(def);
        }
        if (rated.Count == 0)
        {
            Clear(vm);
            return;
        }

        // Show the rated values straight away, then hand the selection to the server thread.
        var req = new Request { Vm = vm, Ids = ids, Rated = rated, SelectedBlocks = blocks.Count, Base = info };
        Apply(req, ThrustText.Format(rated, blocks.Count));
        if (Greens.Server == null)
        {
            // Multiplayer guest: no server here. If the guest feature is on, the client tick adds
            // "Available here" from the guest's own game (OnClientSceneTick); otherwise rated only.
            if (!Hooks.Guest.On)
            {
                Clear(vm);
                return;
            }
            req.Guest = true;
            req.Blocks = thrusterBlocks;
            req.Defs = defs;
            if (_terminal != null && _terminal.TryGetTarget(out var terminal))
                req.Interacted = terminal.Interacted;
        }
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
        // As a multiplayer guest Greens.Server is null and nothing happens here.
        var server = Greens.Server;
        if (server == null || !ReferenceEquals(scene, server.Scene))
            return;

        Request? req;
        lock (Gate)
        {
            req = _current;
            if (req == null || req.Guest)
                return;   // nothing selected, or a guest's selection (read by OnClientSceneTick)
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

        if (req.Finds == null)
        {
            // One lookup per selected thruster: the UI's terminal id -> the server's block entity.
            // Each is tried on this tick and, while it fails, once a second after (up to 5 tries).
            req.Finds = new Lookup<GThruster>[req.Ids.Count];
            for (int i = 0; i < req.Ids.Count; i++)
                req.Finds[i] = new Lookup<GThruster>($"selected thruster {i + 1} of {req.Ids.Count}", PLog);
            req.Grids = new Dictionary<Entity, GGrid?>();
        }

        // Read every selected thruster's live state.
        var readings = new List<ThrusterReading>(req.Ids.Count);
        for (int i = 0; i < req.Ids.Count; i++)
        {
            var r = req.Rated[i];
            var id = req.Ids[i];
            var find = req.Finds[i];
            var thruster = find.Try(() => FindThruster(server, id));
            if (thruster == null)
            {
                readings.Add(r);   // not found (yet): AvailableN stays null -> only rated shown
                continue;
            }
            try
            {
                if (!thruster.IsLoaded)
                    throw new InvalidOperationException("the block is no longer loaded");
                thruster.Refresh();
                readings.Add(Read(thruster, r, GridOf(req, thruster)));
            }
            catch (Exception ex)
            {
                // Block removed or grid closed since the selection: look it up again from scratch
                // (the lookup logs each failed try and gives up after 5).
                Log.Write($"Selected thruster {i + 1} of {req.Ids.Count} couldn't be read ({ex.GetType().Name}: {ex.Message}); looking it up again.");
                find.Reset();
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

    /// <summary>Server thread: one id lookup try for a selected thruster (terminal id -> block -> thruster).</summary>
    private static (GThruster? Found, string Why) FindThruster(Keen.VRage.Core.Game.Systems.Session server, EntityId id)
    {
        var entity = TerminalIds.ToEntity(server, id, out var why);
        if (entity == null)
            return (null, why);
        var thruster = GThruster.FromEntity(entity, out why);
        return (thruster, why);
    }

    /// <summary>Server thread: the greensutil Grid a thruster sits on, made once per grid per selection
    /// (making a Grid reads all its blocks). Null if the thruster isn't on a grid.</summary>
    private static GGrid? GridOf(Request req, GThruster thruster)
    {
        var gridEntity = thruster.GridEntity;
        if (gridEntity == null)
            return null;
        if (!req.Grids!.TryGetValue(gridEntity, out var grid))
        {
            grid = GGrid.FromEntity(gridEntity, out var why);
            if (grid == null)
                Log.Write($"Couldn't read the grid of a selected thruster ({why}); counting it as in space and dry.");
            req.Grids[gridEntity] = grid;
        }
        return grid;
    }

    /// <summary>
    /// Server thread. Fills in one thruster's live values:
    ///   available = (working ? current max thrust : 0) x efficiency of its thrust class here.
    /// "Current max thrust" is already 0 when the block has no power or fuel. Air density and water
    /// depth come from the thruster's grid; they decide the efficiency.
    /// </summary>
    internal static ThrusterReading Read(GThruster thruster, ThrusterReading r, GGrid? grid)
    {
        r.RatedN = thruster.RatedN;
        r.ThrustClass = thruster.ThrustClass;
        r.Enabled = thruster.Working;
        r.Powered = thruster.Powered;
        float density = grid?.AirDensity ?? 0f;
        float water = grid?.WaterSubmersion ?? 0f;
        // The game's own formula, so we match what the ship actually gets.
        r.Efficiency = thruster.Efficiency(density, water);
        r.AvailableN = thruster.AvailableN(density, water);
        return r;
    }

    // ---------------- client thread (multiplayer guest) ----------------

    /// <summary>
    /// Scene.Tick postfix, every scene (guest feature). On a guest's client scene, about once a
    /// second: read the air density where the ship is, then let the UI thread work out "Available
    /// here" from the selected blocks' own status models.
    /// </summary>
    public static void OnClientSceneTick(Scene scene)
    {
        var client = Greens.Client;
        if (client == null || !ReferenceEquals(scene, client.Scene) || Greens.Server != null)
            return;   // not the client scene, or single player / host (read on the server instead)

        Request? req;
        bool pending;
        lock (Gate)
        {
            req = _current;
            if (req == null || !req.Guest)
                return;
            pending = _pending;
            _pending = false;
        }
        var now = DateTime.UtcNow;
        if (!pending && now < req.NextClientRead)
            return;
        req.NextClientRead = now.AddSeconds(1);
        if (TerminalScreenField == null && now - req.Created > TimeSpan.FromMinutes(15))
        {
            Clear(req.Vm);   // terminal probably closed long ago; stop reading
            return;
        }

        // The grid the terminal was opened on, with its air data: tried once a second, up to 5 times,
        // every failure logged (Dan's retry rule); then the panel says so and stops trying.
        req.AirGrid ??= new Lookup<GGrid>("the air density where the ship is (the terminal's grid)", PLog);
        if (req.AirGrid.GaveUp)
            return;   // gave up on this selection; the panel already says why
        var grid = req.AirGrid.Try(() => FindAirGrid(req.Interacted));
        float? density = grid != null && grid.IsLoaded ? grid.AirDensity : null;
        if (grid != null && density == null)
        {
            // Found before, but the grid is gone or lost its air data: look again from scratch.
            Log.Write($"Guest: {grid} {(grid.IsLoaded ? "has no air data now" : "is no longer loaded")}; looking again.");
            req.AirGrid.Reset();
            return;
        }
        if (density == null)
        {
            if (req.AirGrid.GaveUp)
                PostGuest(req, () => ThrustText.WithStatus(req.Rated, req.SelectedBlocks, ThrustText.NoAirData));
            return;
        }
        float d = density.Value;
        PostGuest(req, () => ThrustText.Format(GuestRead(req, d), req.SelectedBlocks));
    }

    /// <summary>
    /// Client thread: one try at the grid of the block the terminal was opened on, as a greensutil
    /// Grid with air data (AirData, which the server sends to every player). All selected thrusters
    /// are on that grid or on grids attached to it, so they share its spot and its air.
    /// </summary>
    private static (GGrid? Found, string Why) FindAirGrid(Entity? interacted)
    {
        if (interacted == null)
            return (null, "the terminal's block isn't known (the terminal opened before the plugin started?)");
        if (interacted.Scene?.IsEntityAlive(interacted.DEntity) != true)
            return (null, "the block the terminal was opened on is no longer loaded");
        var grid = GGrid.FromEntity(interacted, out var why);
        if (grid == null)
            return (null, why);
        if (grid.AirDensity == null)
            return (null, $"{grid} has no air data yet");
        return (grid, "");
    }

    /// <summary>
    /// UI thread (guest): each selected thruster's live state from the Control Panel's own status
    /// models for that block, which the server keeps current for the terminal:
    ///   available = (working ? rated thrust : 0) x efficiency of its thrust class at this air density.
    /// "Working" is the game's own flag: on, powered or fuelled, built and undamaged, grid switched on.
    /// Water is taken as 0 (only the host knows it); the game's own client thruster effects do the same.
    /// </summary>
    private static List<ThrusterReading> GuestRead(Request req, float density)
    {
        var readings = new List<ThrusterReading>(req.Rated.Count);
        for (int i = 0; i < req.Rated.Count; i++)
        {
            var r = req.Rated[i];
            var vm = req.Blocks![i];
            var def = req.Defs![i];
            var functional = vm.FunctionalDetailModel;
            if (functional == null)
            {
                readings.Add(r);   // no status model for this block: AvailableN stays null -> rated only
                continue;
            }
            var powerable = vm.PowerableDetailModel;
            r.Enabled = powerable?.Enabled ?? true;
            r.Powered = powerable?.Supplied ?? true;
            r.GridOff = powerable != null && !powerable.GridIsTurnedOn;
            r.Broken = !functional.Functional;
            r.Efficiency = GThruster.Efficiency(def, density, 0f);   // water 0: only the host knows it
            r.AvailableN = functional.Working ? def.ThrustPower * r.Efficiency : 0f;
            readings.Add(r);
        }
        if (!_loggedGuest)
        {
            _loggedGuest = true;
            Log.Write($"Guest read (air density {density:0.00}): {string.Join("; ", readings.Select(x => $"{x.ThrustClass} rated {ThrustText.Force(x.RatedN)} now {(x.AvailableN.HasValue ? ThrustText.Force(x.AvailableN.Value) : "?")} eff {x.Efficiency:0.00} on={x.Enabled} powered={x.Powered} gridOn={!x.GridOff} built={!x.Broken}"))}");
        }
        return readings;
    }

    /// <summary>Any thread: build the text on the UI thread and show it, if the selection is unchanged.</summary>
    private static void PostGuest(Request req, Func<string> text) =>
        Dispatcher.UIThread.Post(() => Hooks.Guest.Run(() =>
        {
            if (!ReferenceEquals(req.Vm.DetailsInfo, req.Shown))
            {
                // Selection changed: stop reading for this one.
                lock (Gate)
                {
                    if (ReferenceEquals(_current, req))
                        _current = null;
                }
                return;
            }
            Apply(req, text());
        }));

    /// <summary>Engine thread, 1 Hz: stop live refresh once the terminal is closed.</summary>
    public static void CheckTerminalOpen(Keen.VRage.Core.Game.Systems.Session client)
    {
        if (TerminalScreenField == null)
            return;
        // Find the in-game UI component; its private _terminalScreen is null while the terminal is closed.
        foreach (var sc in client.SessionComponents.Components)
        {
            if (sc is not Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent)
                continue;
            if (TerminalScreenField.GetValue(sc) == null)
                Reset();
            return;
        }
    }

    /// <summary>Forget the current selection (terminal closed or world unloaded).</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            _current = null;
            _pending = false;
        }
    }
}
