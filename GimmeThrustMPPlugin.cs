// Entry point of the plugin. The game creates this class when it loads the DLL named in its
// -plugins: launch argument, keeps it alive for the whole run, and disposes it on exit.
using System.Runtime.CompilerServices;
using Keen.VRage.Core;
using Keen.VRage.Core.Plugins;
using Keen.VRage.Library.Utils;
using SE2Core;

namespace GimmeThrustMP;

/// <summary>
/// SE2 prototype: GimmeThrustMP.
///
/// Select a thruster in the terminal Control Panel and its max thrust shows under the block
/// description: the rated value from the definition, plus what it can give right now
/// here - on/off, power/fuel and thrust-class efficiency at the grid's air density / water.
///
/// Built on greensutil (GreenDAS's shared helper plugin, GreensUtil.dll), which must come FIRST in
/// the -plugins: launch line. greensutil provides the log file, the game sessions, and the Grid,
/// Thruster, TerminalIds and Lookup classes this plugin uses.
///
/// Layout (keeps game updates cheap - see the skill's "Surviving game updates"):
///   Game\      the ONLY code that touches the game: feature declarations + hooks (Game\Hooks.cs)
///              and reads/writes of game state. A game update means fixing this folder.
///   *.cs       the prototype's own logic, on plain data. No Keen.* namespaces except math.
///   SE2Core\   shared core, vendored from the skill (features, compat). Log.cs is patched to
///              write through greensutil's PluginLog.
///
/// Load: SpaceEngineers2.exe "-plugins:C:\path\to\GreensUtil.dll;C:\path\to\GimmeThrustMP.dll"
/// Log:  %APPDATA%\SpaceEngineers2\GimmeThrustMP\GimmeThrustMP.log (one file, written over each launch)
///
/// How it starts up:
///   1. The constructor only opens the log and starts a 1-second timer (nothing else is safe yet).
///   2. Each timer tick runs Pump() on a thread-pool thread. Pump waits until the game engine
///      exists and greensutil is ready, then installs the Harmony patches once (Feature.InstallAll).
///      If greensutil isn't loaded after 5 tries (one a second), it logs that and stays off.
///   3. From then on, every second Pump queues one Tick onto the engine thread, which lets the
///      plugin's features do their periodic work. (greensutil keeps the game sessions current.)
/// </summary>
public class GimmeThrustMPPlugin : IPlugin, IDisposable
{
    // How many times (once a second) to look for greensutil before giving up (Dan's retry rule).
    private const int MaxGreensTries = 5;

    // Fires Pump() once a second on a background (thread-pool) thread.
    private readonly Timer _timer;
    // True once the Harmony patches have been installed (done only once per run).
    private bool _installed;
    // 1 while a Tick is waiting on the engine thread's queue, so we never queue a second one.
    private int _tickQueued;
    // Set when the game shuts the plugin down; volatile because several threads read it.
    private volatile bool _disposed;
    // Failed greensutil checks so far, and whether we gave up (greensutil missing from the launch line).
    private int _greensTries;
    private bool _greensMissing;

    public GimmeThrustMPPlugin(PluginHost host)
    {
        // Keep the constructor tiny. The game relaunches itself once at startup, so this runs in
        // a bootstrapper process too, long before the engine or Avalonia exist. Never patch,
        // bind ports or touch game/Avalonia types here. The log never throws (it falls back to its
        // own file if GreensUtil.dll can't be found).
        Log.Init("GimmeThrustMP");
        Log.Write("Plugin loaded.");
        // First Pump after 2 seconds (greensutil's starts at 1 s), then every second.
        _timer = new Timer(_ => Pump(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
    }

    /// <summary>Runs once a second on a timer thread. Installs the patches when the engine and
    /// greensutil are up, then hands a Tick to the engine thread.</summary>
    private void Pump()
    {
        try
        {
            // Only the process that brings up the engine gets past the first check.
            if (!_disposed && VRageCore.HasValue && GreensReady())
            {
                if (!_installed)
                {
                    _installed = true;
                    Log.Write($"greensutil {GreensVersion()} is ready.");
                    // Declares every feature, checks all its game hooks/members exist, then patches
                    // only the features that are complete. Logs one ON/OFF line per feature.
                    try { Feature.InstallAll(new HarmonyLib.Harmony("se2.GimmeThrustMP".ToLowerInvariant())); }
                    catch (Exception ex) { Log.Write($"Install failed: {ex}"); }
                }

                // Game state is only safe to touch on the engine thread: queue a 1 Hz tick there.
                // CompareExchange flips _tickQueued from 0 to 1 only if no tick is already waiting,
                // so a slow engine frame can't pile up several ticks.
                if (Interlocked.CompareExchange(ref _tickQueued, 1, 0) == 0)
                {
                    Singleton<VRageCore>.Instance.UpdateQueue.Enqueue(() =>
                    {
                        // Now on the engine thread. Allow the next tick to be queued.
                        Interlocked.Exchange(ref _tickQueued, 0);
                        if (_disposed)
                            return;
                        // The plugin's own once-a-second work (see Game\Hooks.cs).
                        global::GimmeThrustMP.Game.Hooks.Tick();
                    });
                }
            }
        }
        catch (Exception ex)
        {
            // Never let an exception escape a timer thread: it would take the whole game down.
            Log.Write($"Pump error: {ex.Message}");
        }
        // Write any buffered log lines to disk (greensutil does this too, but not if it's missing).
        Log.Flush();
    }

    /// <summary>
    /// True once greensutil is loaded and ready. Called once a second after the engine is up. If
    /// greensutil isn't loaded, it tries up to 5 times, logging each miss, then logs how to fix it
    /// and stays false (the plugin then does nothing).
    /// </summary>
    private bool GreensReady()
    {
        if (_greensMissing)
            return false;
        try
        {
            if (GreensReadyCore())
                return true;
            if (GreensLoadedCore())
                return false;   // loaded, still installing its hooks: wait, this isn't a failed try
            _greensTries++;
            Log.Write($"greensutil isn't loaded yet, try {_greensTries} of {MaxGreensTries}.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            // GreensUtil.dll isn't in the launch line or next to this plugin.
            _greensTries++;
            Log.Write($"greensutil not found, try {_greensTries} of {MaxGreensTries}: {ex.GetType().Name}: {ex.Message}");
        }
        if (_greensTries >= MaxGreensTries)
        {
            _greensMissing = true;
            Log.Write("greensutil isn't loaded, so Gimme Thrust stays off. Put GreensUtil.dll FIRST in the -plugins: launch line.");
        }
        return false;
    }

    // Kept in their own never-inlined methods, so a missing GreensUtil.dll throws inside GreensReady's
    // try/catch (when these are compiled) instead of when Pump is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool GreensReadyCore() => GreensUtil.Greens.Ready;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool GreensLoadedCore() => GreensUtil.Greens.Loaded;
    [MethodImpl(MethodImplOptions.NoInlining)] private static string GreensVersion() => GreensUtil.Greens.Version;

    /// <summary>Called by the game on shutdown: stop the timer and write the last log lines.</summary>
    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        Log.Close();
    }
}
