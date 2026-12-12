using System.Collections.Concurrent;
using System.Reflection;
using Keen.Game2.Client.GameSystems.UserMessages;
using Keen.Game2.Simulation.GameSystems.Identities;
using Keen.Game2.Simulation.GameSystems.Ownership;
using Keen.Game2.Simulation.GameSystems.UI;
using Keen.Game2.Simulation.GameSystems.UserMessages;
using Keen.Game2.Simulation.WorldObjects.SafeZones;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Localization;
using Keen.VRage.Multiplayer;
using Keen.VRage.Multiplayer.NetworkStories;
using SE2Core;

namespace GimmeThrustMP.Game;

/// <summary>
/// TEST: host <-> guest plugin handshake over two existing game calls that carry a free string.
/// Both sides run the same DLL. Messages are tiny text lines: "PEMP1|&lt;kind&gt;|&lt;plugin&gt;|&lt;version&gt;".
///
///   guest -> host : ScreenOpeningSessionComponent.ReportScreenOpened(clientSession, text)  (public game call)
///                   host side: prefix on ScreenOpeningSessionComponent.ScreenOpenedByPlayer(text, player)
///                   swallows every "PEMP1|" line (the game never sees it) and knows the sender's IdentityId.
///   host -> guest : SafeZoneNotificationServerSessionComponent.NotifyClient(serverSession, clientId, text) (private, reflection)
///                   guest side: prefix on SafeZonesNotificationSessionComponent.NotifyActionRejected(text)
///                   swallows every "PEMP1|" line (no safe-zone popup).
///
/// Guest: ~5 s after a world loads, sends hello (up to 3 tries, 10 s apart). A welcome marks the host as
/// having the plugin. No answer -> one-time notice, HostHasPlugin stays false.
/// Host: on hello, remembers the player and answers welcome to that player only. Replies are sent from the
/// server scene tick. The host's own client goes through the same path (in-process).
/// Every message sent or received is logged with the player id.
/// </summary>
internal static class Handshake
{
    // Every plugin message starts with this marker, so both sides can tell it from real game text.
    // The "1" is a protocol version: change it if the message format ever changes.
    public const string Prefix = "PEMP1|";
    private const string PluginName = "GimmeThrustMP";
    // This DLL's version, sent along so the log shows which build each side runs.
    private static readonly string Version = typeof(Handshake).Assembly.GetName().Version?.ToString() ?? "0";

    internal static MethodInfo? NotifyClientMethod;   // SafeZoneNotificationServerSessionComponent.NotifyClient (private static)

    // ---------------- guest (client) state ----------------
    // Idle: nothing sent yet. Waiting: hello sent, no answer yet.
    // HostHasIt: the host answered. HostLacksIt: gave up after 3 tries.
    private enum GuestState { Idle, Waiting, HostHasIt, HostLacksIt }
    private static GuestState _state;
    private static Session? _clientSession;   // the world we're in; a change means we joined or left one
    private static DateTime _nextSend;        // when to send the next hello
    private static int _tries;                // hellos sent in this world so far
    // Flags set on the 1 Hz engine tick and acted on in the client scene tick (where sending is safe).
    private static volatile bool _sendHelloNow;
    private static volatile bool _showNotice;
    // True once the host has answered: host-dependent features may be used.
    public static volatile bool HostHasPlugin;

    // ---------------- host (server) state ----------------
    // Replies waiting to be sent from the server scene tick.
    private static readonly ConcurrentQueue<(IdentityId Player, string Text)> Outbox = new();
    // Players who said hello, so the host only talks to players who can understand it.
    private static readonly HashSet<IdentityId> PlayersWithPlugin = new();
    private static readonly object HostGate = new();

    // Builds a message line, such as "PEMP1|hello|GimmeThrustMP|1.0.0.0".
    private static string Line(string kind) => $"{Prefix}{kind}|{PluginName}|{Version}";

    // ================= engine thread, 1 Hz =================

    /// <summary>Guest side timing: notices joining/leaving a world, schedules hellos and gives up after 3.</summary>
    public static void Tick()
    {
        var client = Sessions.Client;
        if (!ReferenceEquals(client, _clientSession))
        {
            // Joined, left or switched worlds: start the handshake over.
            _clientSession = client;
            _state = GuestState.Idle;
            _tries = 0;
            HostHasPlugin = false;
            if (client != null)
            {
                _nextSend = DateTime.UtcNow.AddSeconds(5);
                Log.Write("Handshake: world joined, will say hello to the host in 5 s.");
            }
            if (Sessions.Server == null)
                lock (HostGate)
                    PlayersWithPlugin.Clear();
        }
        if (client == null)
            return;

        // Still waiting for the host and the next hello is due: send it, or give up after 3.
        if ((_state == GuestState.Idle || _state == GuestState.Waiting) && DateTime.UtcNow >= _nextSend)
        {
            if (_tries >= 3)
            {
                _state = GuestState.HostLacksIt;
                _showNotice = true;
                Log.Write("Handshake: no answer after 3 hellos - the host does not run GimmeThrustMP. Host-side features stay off.");
                return;
            }
            _tries++;
            _state = GuestState.Waiting;
            _nextSend = DateTime.UtcNow.AddSeconds(10);
            _sendHelloNow = true;   // sent from the client scene tick
        }
    }

    // ================= Scene.Tick postfix (client and server scenes) =================

    /// <summary>Does the actual sending, on the thread that owns each world: the client scene
    /// sends hellos and shows the notice, the server scene sends queued replies.</summary>
    public static void OnSceneTick(Scene scene)
    {
        var client = Sessions.Client;
        if (client != null && ReferenceEquals(scene, client.Scene))
        {
            if (_sendHelloNow)
            {
                _sendHelloNow = false;
                SendToHost(client, Line("hello"));
            }
            if (_showNotice)
            {
                _showNotice = false;
                ShowNotice(client, "The host is not running GimmeThrustMP, so 'available thrust' needs single player or a host with the plugin.");
            }
            return;
        }
        var server = Sessions.Server;
        if (server != null && ReferenceEquals(scene, server.Scene))
        {
            while (Outbox.TryDequeue(out var msg))
                SendToPlayer(server, msg.Player, msg.Text);
        }
    }

    // ================= guest -> host =================

    /// <summary>Guest: sends a line to the host disguised as a "player opened a screen" report.
    /// SkipWait() fires the network call without waiting for it to finish.</summary>
    private static void SendToHost(Session client, string text)
    {
        try
        {
            ScreenOpeningSessionComponent.ReportScreenOpened(client, text).SkipWait();
            Log.Write($"Handshake SEND to host: '{text}' (try {_tries}).");
        }
        catch (Exception ex)
        {
            Log.Write($"Handshake: sending to the host failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Host, server thread: prefix on ScreenOpeningSessionComponent.ScreenOpenedByPlayer.
    /// Returns false (skip the game's handling) for every plugin line, ours or another MP plugin's.</summary>
    public static bool OnScreenOpenedByPlayer(string screenName, IdentityId player)
    {
        if (screenName == null || !screenName.StartsWith(Prefix, StringComparison.Ordinal))
            return true;
        Log.Write($"Handshake RECV on host from player {player}: '{screenName}'.");
        // parts: [0] "PEMP1", [1] kind, [2] plugin name, [3] version.
        var parts = screenName.Split('|');
        if (parts.Length >= 4 && parts[1] == "hello" && parts[2] == PluginName)
        {
            bool first;
            lock (HostGate)
                first = PlayersWithPlugin.Add(player);
            Log.Write($"Handshake: player {player} runs {PluginName} {parts[3]}{(first ? "" : " (again)")}; {PlayersWithPlugin.Count} player(s) with the plugin.");
            Outbox.Enqueue((player, Line("welcome")));
        }
        return false;
    }

    /// <summary>Host: has this player said hello (so runs the plugin)?</summary>
    public static bool PlayerHasPlugin(IdentityId player)
    {
        lock (HostGate)
            return PlayersWithPlugin.Contains(player);
    }

    // ================= host -> guest =================

    /// <summary>Host: sends a line to one player disguised as a safe-zone notification.
    /// The game addresses network messages by connection (ClientId), so first look up which
    /// connection belongs to the player's identity.</summary>
    private static void SendToPlayer(Session server, IdentityId player, string text)
    {
        try
        {
            ClientId? clientId = null;
            foreach (var sc in server.SessionComponents.Components)
                if (sc is IdentitiesSessionComponent ids)
                {
                    clientId = ids.TryGetClientFromIdentity(player);
                    break;
                }
            if (clientId == null)
            {
                Log.Write($"Handshake: no connection found for player {player}; reply dropped.");
                return;
            }
            // NotifyClient is private, so it is called through reflection (static: no object, hence null).
            if (NotifyClientMethod?.Invoke(null, new object[] { server, clientId.Value, text }) is NetworkStory story)
                story.SkipWait();
            Log.Write($"Handshake SEND to player {player} (client {clientId.Value}): '{text}'.");
        }
        catch (Exception ex)
        {
            Log.Write($"Handshake: reply to player {player} failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Guest, client thread: prefix on SafeZonesNotificationSessionComponent.NotifyActionRejected.
    /// Returns false (no safe-zone popup) for every plugin line.</summary>
    public static bool OnSafeZoneNotification(string rejectMessage)
    {
        if (rejectMessage == null || !rejectMessage.StartsWith(Prefix, StringComparison.Ordinal))
            return true;
        Log.Write($"Handshake RECV from host: '{rejectMessage}'.");
        var parts = rejectMessage.Split('|');
        if (parts.Length >= 4 && parts[1] == "welcome" && parts[2] == PluginName)
        {
            _state = GuestState.HostHasIt;
            HostHasPlugin = true;
            Log.Write($"Handshake OK: the host runs {PluginName} {parts[3]}. Host-side features can be used.");
        }
        return false;
    }

    // ================= notice =================

    /// <summary>Guest: shows a 10-second on-screen message through the game's own message system.</summary>
    private static void ShowNotice(Session client, string text)
    {
        try
        {
            foreach (var sc in client.SessionComponents.Components)
                if (sc is UserMessagesSystemSessionComponent um)
                {
                    um.DisplayMessage(new UserMessage { TitleId = LocKey.FromString("GimmeThrustMP"), ContentId = LocKey.FromString(text), TextTimeout = TimeSpan.FromSeconds(10) });
                    Log.Write("Handshake: notice shown to the player.");
                    return;
                }
            Log.Write("Handshake: no message system found for the notice (log only).");
        }
        catch (Exception ex)
        {
            Log.Write($"Handshake: notice failed ({ex.GetType().Name}: {ex.Message}); log only.");
        }
    }

    /// <summary>Forget the guest-side handshake state.</summary>
    public static void Reset()
    {
        _clientSession = null;
        _state = GuestState.Idle;
        HostHasPlugin = false;
    }
}
