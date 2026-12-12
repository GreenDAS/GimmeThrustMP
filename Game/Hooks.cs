// The list of game hooks this plugin uses, grouped into features. SE2Core checks each feature's
// hooks against the installed game when the plugin starts: if a game update removed or renamed
// something, only that feature is switched off (with a line in the log) instead of crashing.
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.VRage.DCS.Scenes;
using SE2Core;

namespace GimmeThrustMP.Game;

/// <summary>
/// Features:
///  - Terminal: rated max thrust of the selected thruster(s) under the block description in the
///    terminal Control Panel (UI thread, client-side definitions only).
///  - Live:     adds "Available here" (power/fuel, on/off, atmosphere efficiency), read on the
///              in-process server in single player and refreshed about once a second.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    // Set by Declare(). Each Feature knows whether it is ON, and Run() only runs code while it is.
    public static Feature Terminal = null!, Live = null!;

    /// <summary>Called once by SE2Core at install time to declare the features and their hooks.</summary>
    public static void Declare()
    {
        Terminal = Feature.Define("Max thrust in terminal", f =>
        {
            // After the game fills in the Control Panel's block details, add our text (UpdateBlockDetailsInfoPostfix below).
            f.Postfix(typeof(ControlPanelViewModel), "UpdateBlockDetailsInfo", typeof(Hooks), nameof(UpdateBlockDetailsInfoPostfix));
            // The private list of blocks currently selected in the Control Panel. Required.
            ThrustGame.InspectedBlocksField = f.NeedField(typeof(ControlPanelViewModel), "_inspectedBlocks");
            // Optional: lets live refresh stop as soon as the terminal closes (else after 15 min).
            ThrustGame.TerminalScreenField = Bind.Field(typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent), "_terminalScreen", out var why);
            if (ThrustGame.TerminalScreenField == null)
                Log.Write($"Terminal-closed detection off ({why}); live refresh stops after 15 minutes instead.");
        });

        // Depends on Terminal (last argument): it only adds to the text Terminal shows.
        Live = Feature.Define("Available thrust here (single player)", f =>
        {
            // Runs after every game simulation tick, on every scene (client and server).
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
        }, Terminal);

        // TEST: host <-> guest handshake over two borrowed game calls (see Handshake.cs).
        // If any member is missing in this game build the feature is simply OFF.
        Link = Feature.Define("Host-guest link (handshake test)", f =>
        {
            f.NeedMethod(typeof(Keen.Game2.Simulation.GameSystems.UI.ScreenOpeningSessionComponent), "ReportScreenOpened");
            f.Prefix(typeof(Keen.Game2.Simulation.GameSystems.UI.ScreenOpeningSessionComponent), "ScreenOpenedByPlayer", typeof(Hooks), nameof(ScreenOpenedPrefix));
            f.Prefix(typeof(Keen.Game2.Client.WorldObjects.SafeZones.SafeZonesNotificationSessionComponent), "NotifyActionRejected", typeof(Hooks), nameof(SafeZoneNotifyPrefix));
            Handshake.NotifyClientMethod = f.NeedMethod(typeof(Keen.Game2.Simulation.WorldObjects.SafeZones.SafeZoneNotificationServerSessionComponent), "NotifyClient") as System.Reflection.MethodInfo;
            f.NeedMethod(typeof(Keen.Game2.Simulation.GameSystems.Identities.IdentitiesSessionComponent), "TryGetClientFromIdentity");
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(LinkTickPostfix));
        });
    }

    // The host/guest message link (see Handshake.cs). ON only if every member above exists.
    public static Feature Link = null!;

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Terminal.Run(() =>
        {
            // No client session means no world is loaded: forget any selection.
            var client = Sessions.Client;
            if (client == null)
                ThrustGame.Reset();
            else
                ThrustGame.CheckTerminalOpen(client);
        });
        // Handshake housekeeping: say hello to the host, retry, time out.
        Link.Run(Handshake.Tick);
    }

    // Harmony prefix on the host's "player opened a screen" handler. A prefix runs BEFORE the
    // original method; returning false skips the original. Our hidden messages ride on the screen
    // name, so Handshake swallows them (false) and lets real screen names through (true).
    private static bool ScreenOpenedPrefix(string screenName, Keen.Game2.Simulation.GameSystems.Ownership.IdentityId player)
    {
        bool runOriginal = true;
        Link.Run(() => runOriginal = Handshake.OnScreenOpenedByPlayer(screenName, player));
        return runOriginal;
    }

    // Harmony prefix on the guest's safe-zone "action rejected" notification. The host's replies
    // ride on its message text; Handshake swallows those so the player never sees them.
    private static bool SafeZoneNotifyPrefix(string rejectMessage)
    {
        bool runOriginal = true;
        Link.Run(() => runOriginal = Handshake.OnSafeZoneNotification(rejectMessage));
        return runOriginal;
    }

    // Harmony postfix on Scene.Tick for the link: lets Handshake send queued messages on the right thread.
    private static void LinkTickPostfix(Scene __instance) =>
        Link.Run(() => Handshake.OnSceneTick(__instance));

    // Harmony postfix: runs right after ControlPanelViewModel.UpdateBlockDetailsInfo.
    // "__instance" is Harmony's name for the object the original method ran on.
    private static void UpdateBlockDetailsInfoPostfix(ControlPanelViewModel __instance) =>
        Terminal.Run(() => ThrustGame.OnDetailsInfoUpdated(__instance));

    // Harmony postfix: runs right after Scene.Tick (every simulation frame).
    private static void SceneTickPostfix(Scene __instance) =>
        Live.Run(() => ThrustGame.OnSceneTick(__instance));
}
