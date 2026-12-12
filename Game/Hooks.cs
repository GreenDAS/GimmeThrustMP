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
    public static Feature Terminal = null!, Live = null!;

    public static void Declare()
    {
        Terminal = Feature.Define("Max thrust in terminal", f =>
        {
            f.Postfix(typeof(ControlPanelViewModel), "UpdateBlockDetailsInfo", typeof(Hooks), nameof(UpdateBlockDetailsInfoPostfix));
            ThrustGame.InspectedBlocksField = f.NeedField(typeof(ControlPanelViewModel), "_inspectedBlocks");
            // Optional: lets live refresh stop as soon as the terminal closes (else after 15 min).
            ThrustGame.TerminalScreenField = Bind.Field(typeof(Keen.Game2.Client.UI.InGame.SessionInGameUISessionComponent), "_terminalScreen", out var why);
            if (ThrustGame.TerminalScreenField == null)
                Log.Write($"Terminal-closed detection off ({why}); live refresh stops after 15 minutes instead.");
        });

        Live = Feature.Define("Available thrust here (single player)", f =>
        {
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

    public static Feature Link = null!;

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Terminal.Run(() =>
        {
            var client = Sessions.Client;
            if (client == null)
                ThrustGame.Reset();
            else
                ThrustGame.CheckTerminalOpen(client);
        });
        Link.Run(Handshake.Tick);
    }

    private static bool ScreenOpenedPrefix(string screenName, Keen.Game2.Simulation.GameSystems.Ownership.IdentityId player)
    {
        bool runOriginal = true;
        Link.Run(() => runOriginal = Handshake.OnScreenOpenedByPlayer(screenName, player));
        return runOriginal;
    }

    private static bool SafeZoneNotifyPrefix(string rejectMessage)
    {
        bool runOriginal = true;
        Link.Run(() => runOriginal = Handshake.OnSafeZoneNotification(rejectMessage));
        return runOriginal;
    }

    private static void LinkTickPostfix(Scene __instance) =>
        Link.Run(() => Handshake.OnSceneTick(__instance));

    private static void UpdateBlockDetailsInfoPostfix(ControlPanelViewModel __instance) =>
        Terminal.Run(() => ThrustGame.OnDetailsInfoUpdated(__instance));

    private static void SceneTickPostfix(Scene __instance) =>
        Live.Run(() => ThrustGame.OnSceneTick(__instance));
}
