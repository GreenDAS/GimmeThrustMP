// SE2Core - shared prototype core. VENDORED from the prototype-engineers skill (core\).
//
// LOCAL PATCH (2026-12-16, GimmeThrustMP, same as greensutil's): the skill's Log made a new
// timestamped file every launch (<Short>_<time>_<pid>.log), so logs piled up. Dan's rule: one log per
// plugin, overwritten each session. This Log keeps the same members SE2Core uses (Init, Write, Flush,
// Close, Short, Path) but forwards to greensutil's PluginLog: %APPDATA%\SpaceEngineers2\<Short>\<Short>.log.
// If GreensUtil.dll can't be loaded (missing from the launch line), it writes that same file itself,
// so the "put GreensUtil.dll first" message still reaches the log.
// A core update from the skill would overwrite this file: re-apply the patch.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace SE2Core;

/// <summary>SE2Core's log, forwarding to greensutil's PluginLog (one file, overwritten each launch).</summary>
internal static class Log
{
    // greensutil's log for this plugin (typed as object so this class loads without GreensUtil.dll).
    private static object? _log;
    // Fallback when GreensUtil.dll can't be loaded: our own one-file log.
    private static readonly ConcurrentQueue<string> Fallback = new();
    private static readonly object FallbackGate = new();
    private static StreamWriter? _fallbackWriter;

    public static string Short { get; private set; } = "Plugin";
    public static string? Path { get; private set; }

    public static void Init(string shortName)
    {
        Short = shortName;
        try
        {
            _log = Open(shortName);
            Path = PathOf(_log);
        }
        catch
        {
            _log = null;
            OpenFallback();
        }
    }

    /// <summary>Queue a line. Prefixed with the time and [Short] automatically.</summary>
    public static void Write(string message)
    {
        if (_log != null)
        {
            try { WriteTo(_log, message); return; } catch { }
        }
        Fallback.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [{Short}] {message}");
    }

    public static void Flush()
    {
        if (_log != null)
        {
            try { FlushTo(_log); } catch { }
        }
        lock (FallbackGate)
        {
            while (Fallback.TryDequeue(out var line))
            {
                try { _fallbackWriter?.WriteLine(line); } catch { }
            }
        }
    }

    public static void Close()
    {
        Flush();
        lock (FallbackGate)
        {
            try { _fallbackWriter?.Dispose(); } catch { }
            _fallbackWriter = null;
        }
    }

    // greensutil calls, each in its own never-inlined method so a missing GreensUtil.dll throws
    // inside the try/catch above instead of when this class is compiled.
    [MethodImpl(MethodImplOptions.NoInlining)] private static object Open(string name) => GreensUtil.PluginLog.For(name);
    [MethodImpl(MethodImplOptions.NoInlining)] private static string? PathOf(object log) => ((GreensUtil.PluginLog)log).Path;
    [MethodImpl(MethodImplOptions.NoInlining)] private static void WriteTo(object log, string m) => ((GreensUtil.PluginLog)log).Write(m);
    [MethodImpl(MethodImplOptions.NoInlining)] private static void FlushTo(object log) => ((GreensUtil.PluginLog)log).Flush();

    /// <summary>Same file greensutil would use, written over (one log per plugin).</summary>
    private static void OpenFallback()
    {
        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", Short);
            Directory.CreateDirectory(dir);
            Path = System.IO.Path.Combine(dir, Short + ".log");
            var stream = new FileStream(Path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            lock (FallbackGate)
                _fallbackWriter = new StreamWriter(stream) { AutoFlush = true };
            Fallback.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [{Short}] GreensUtil.dll couldn't be loaded; logging without greensutil.");
        }
        catch
        {
            _fallbackWriter = null; // logging is best-effort; never take down the game
        }
    }
}
