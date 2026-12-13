using Keen.Game2.Client.GameSystems.UserMessages;
using Keen.Game2.Simulation.GameSystems.UserMessages;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Localization;
using SE2Core;

namespace GimmeThrustMP.Game;

/// <summary>
/// GimmeThrustMP's use of the shared host-guest link (PeLink.cs, tag "GT"). So far only the
/// hello/welcome check: when the host doesn't answer, the guest gets a one-time on-screen notice.
/// </summary>
internal static class Handshake
{
    private static volatile bool _showNotice;

    /// <summary>Called from Hooks.Declare after PeLink.Define.</summary>
    public static void Setup() => GuestAvail.Setup(OnHostState);

    private static void OnHostState(HostState s)
    {
        if (s == HostState.No)
            _showNotice = true;   // shown from the client scene tick
    }

    /// <summary>Scene.Tick postfix (client scene): shows the notice on the right thread.</summary>
    public static void OnSceneTick(Scene scene)
    {
        if (!_showNotice)
            return;
        var client = Sessions.Client;
        if (client == null || !ReferenceEquals(scene, client.Scene))
            return;
        _showNotice = false;
        ShowNotice(client, "The host is not running GimmeThrustMP, so 'available thrust' needs single player or a host with the plugin.");
    }

    /// <summary>Guest: shows a 10-second on-screen message through the game's own message system.</summary>
    private static void ShowNotice(Session client, string text)
    {
        try
        {
            foreach (var sc in client.SessionComponents.Components)
                if (sc is UserMessagesSystemSessionComponent um)
                {
                    um.DisplayMessage(new UserMessage { TitleId = LocKey.FromString("GimmeThrustMP"), ContentId = LocKey.FromString(text), TextTimeout = TimeSpan.FromSeconds(10) });
                    Log.Write("Link: notice shown to the player.");
                    return;
                }
            Log.Write("Link: no message system found for the notice (log only).");
        }
        catch (Exception ex)
        {
            Log.Write($"Link: notice failed ({ex.GetType().Name}: {ex.Message}); log only.");
        }
    }
}
