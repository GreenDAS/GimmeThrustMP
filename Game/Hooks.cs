// The list of game hooks this plugin uses, grouped into features. SE2Core checks each feature's
// hooks against the installed game when the plugin starts: if a game update removed or renamed
// something, only that feature is switched off (with a line in the log) instead of crashing.
using Keen.Game2.Client.UI.TerminalScreen.ControlPanel;
using Keen.VRage.DCS.Scenes;
using GreensUtil;
using SE2Core;

namespace GimmeThrustMP.Game;

/// <summary>
/// Features:
///  - Terminal: rated max thrust of the selected thruster(s) under the block description in the
///    terminal Control Panel (UI thread, client-side definitions only).
///  - Live:     adds "Available here" (power/fuel, on/off, atmosphere efficiency), read on the
///              in-process server in single player and when hosting, refreshed about once a second.
///  - Guest:    the same "Available here" for a multiplayer guest, worked out from the guest's own
///              game (the selected blocks' status in the Control Panel + the grid's air density).
///              Since 2026-12-15 the plugin sends nothing over the network: the host doesn't need it.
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
        Live = Feature.Define("Available thrust here (single player and host)", f =>
        {
            // Runs after every game simulation tick, on every scene (client and server).
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(SceneTickPostfix));
        }, Terminal);

        // Multiplayer guest (no server in this process). Depends on Terminal: it only adds to its text.
        // (Replaced the host-guest link and its host request on 2026-12-15.)
        Guest = Feature.Define("Available thrust here (multiplayer guest)", f =>
        {
            // A terminal screen was opened: remember it, so a selection can find the block the
            // terminal was opened on (its grid's air density). ".ctor" is Harmony's name for a constructor.
            f.Postfix(typeof(Keen.Game2.Client.UI.TerminalScreen.TerminalScreenViewModel), ".ctor", typeof(Hooks), nameof(TerminalCtorPostfix));
            // Every simulation tick, every scene: the client scene's tick reads the air density.
            f.Postfix(typeof(Scene), "Tick", typeof(Hooks), nameof(GuestTickPostfix));
        }, Terminal);
    }

    // Guest feature (see Declare). ON only if every hook it needs exists in this game build.
    public static Feature Guest = null!;

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick()
    {
        Terminal.Run(() =>
        {
            // No client session means no world is loaded: forget any selection.
            var client = Greens.Client;   // kept current by greensutil
            if (client == null)
                ThrustGame.Reset();
            else
                ThrustGame.CheckTerminalOpen(client);
        });
    }

    // Harmony postfix on the TerminalScreenViewModel constructor (guest feature).
    private static void TerminalCtorPostfix(Keen.Game2.Client.UI.TerminalScreen.TerminalScreenViewModel __instance) =>
        Guest.Run(() => ThrustGame.OnTerminalBuilt(__instance));

    // Harmony postfix on Scene.Tick (guest feature): reads on the guest's client scene.
    private static void GuestTickPostfix(Scene __instance) =>
        Guest.Run(() => ThrustGame.OnClientSceneTick(__instance));

    // Harmony postfix: runs right after ControlPanelViewModel.UpdateBlockDetailsInfo.
    // "__instance" is Harmony's name for the object the original method ran on.
    private static void UpdateBlockDetailsInfoPostfix(ControlPanelViewModel __instance) =>
        Terminal.Run(() => ThrustGame.OnDetailsInfoUpdated(__instance));

    // Harmony postfix: runs right after Scene.Tick (every simulation frame).
    private static void SceneTickPostfix(Scene __instance) =>
        Live.Run(() => ThrustGame.OnSceneTick(__instance));
}
