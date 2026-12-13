// Turns thruster numbers into the text shown in the terminal. Pure logic on plain data: nothing
// here touches the game, so it never needs fixing after a game update.
using System.Globalization;
using System.Text;

namespace GimmeThrustMP;

/// <summary>One selected thruster, as plain numbers (no game types).</summary>
internal struct ThrusterReading
{
    /// <summary>Rated maximum thrust from the block definition, in newtons.</summary>
    public float RatedN;
    /// <summary>Thrust it can give right now, here (power/fuel, on/off, air density), in newtons. Null = unknown.</summary>
    public float? AvailableN;
    /// <summary>0..1 efficiency of its thrust class at the grid's current air density / water.</summary>
    public float Efficiency;
    /// <summary>False when the thruster has no power (ion/atmospheric) or no fuel (hydrogen).</summary>
    public bool Powered;
    /// <summary>False when the block is switched off in the terminal.</summary>
    public bool Enabled;
    /// <summary>The game's thrust class name, such as Ion, Atmospheric or Hydrogen (used in the log).</summary>
    public string ThrustClass;
}

/// <summary>Builds the text shown under the block description in the terminal.</summary>
internal static class ThrustText
{
    /// <summary>
    /// Example output for one thruster:
    ///   Max thrust: 40.0 kN
    ///   Available here: 32.0 kN (80% efficiency here)
    /// The second line only appears when every thruster's live value is known (single player).
    /// </summary>
    /// <param name="thrusters">The thrusters in the selection.</param>
    /// <param name="selectedBlocks">How many blocks are selected in total, thrusters or not.</param>
    public static string Format(IReadOnlyList<ThrusterReading> thrusters, int selectedBlocks)
    {
        if (thrusters.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        // Total rated thrust of everything selected.
        float rated = 0f;
        foreach (var t in thrusters)
            rated += t.RatedN;

        // Line 1: rated max thrust (and, for a multi-selection, how many thrusters it covers).
        if (thrusters.Count == 1)
            sb.Append("Max thrust: ").Append(Force(rated));
        else
        {
            sb.Append("Max thrust: ").Append(Force(rated)).Append(" total, ").Append(thrusters.Count).Append(" thrusters");
            if (selectedBlocks > thrusters.Count)
                sb.Append(" of ").Append(selectedBlocks).Append(" selected blocks");
        }

        // Line 2 needs a live value for every thruster; as a multiplayer client we don't have one.
        bool allKnown = thrusters.All(t => t.AvailableN.HasValue);
        if (!allKnown)
            return sb.ToString();

        float available = thrusters.Sum(t => t.AvailableN!.Value);
        sb.Append('\n').Append("Available here: ").Append(Force(available));

        if (thrusters.Count == 1)
        {
            // One thruster: give the single most useful reason it's below max, if any.
            var t = thrusters[0];
            if (!t.Enabled)
                sb.Append(" (block is off)");
            else if (!t.Powered)
                sb.Append(" (no power or fuel)");
            else if (t.Efficiency < 0.999f)
                sb.Append(" (").Append(Percent(t.Efficiency)).Append(" efficiency here)");
        }
        else
        {
            // Several thrusters: summarise as "(80% of max, 2 off, 1 without power or fuel)".
            int off = thrusters.Count(t => !t.Enabled);
            int unpowered = thrusters.Count(t => t.Enabled && !t.Powered);
            var notes = new List<string>();
            if (rated > 0f && available < rated * 0.999f)
                notes.Add(Percent(available / rated) + " of max");
            if (off > 0) notes.Add(off + " off");
            if (unpowered > 0) notes.Add(unpowered + " without power or fuel");
            if (notes.Count > 0)
                sb.Append(" (").Append(string.Join(", ", notes)).Append(')');
        }
        return sb.ToString();
    }

    // Multiplayer guest: second line while the host is asked, or when it can't answer.
    public const string AskingHost = "Available here: asking the host...";
    public const string HostLacksPlugin = "Available here: Host doesn't run Gimme Thrust MP.";
    public const string HostNotFound = "Available here: the host couldn't find these thrusters.";

    /// <summary>Rated line plus a status line (guest waiting for the host).</summary>
    public static string WithStatus(IReadOnlyList<ThrusterReading> thrusters, int selectedBlocks, string status)
    {
        var s = Format(thrusters, selectedBlocks);
        return s.Length == 0 ? s : s + "\n" + status;
    }

    // ---------------- host -> guest reply ----------------
    // One "avail,eff,enabled,powered" per thruster (newtons rounded, efficiency 0.00, 1/0 flags), joined
    // with ';'. "?" = that thruster wasn't found.

    public static string EncodeLive(IReadOnlyList<ThrusterReading> list)
    {
        var ci = CultureInfo.InvariantCulture;
        return string.Join(";", list.Select(t => t.AvailableN is float a
            ? string.Create(ci, $"{MathF.Round(a):0},{t.Efficiency:0.00},{(t.Enabled ? 1 : 0)},{(t.Powered ? 1 : 0)}")
            : "?"));
    }

    /// <summary>Fills in live values on the guest's rated list. False if the reply doesn't fit.</summary>
    public static bool DecodeLive(string s, List<ThrusterReading> rated)
    {
        var ci = CultureInfo.InvariantCulture;
        var parts = s.Split(';');
        if (parts.Length != rated.Count)
            return false;
        for (int i = 0; i < parts.Length; i++)
        {
            var r = rated[i];
            var f = parts[i].Split(',');
            if (f.Length == 4 && float.TryParse(f[0], NumberStyles.Float, ci, out var a) && float.TryParse(f[1], NumberStyles.Float, ci, out var e))
            {
                r.AvailableN = a;
                r.Efficiency = e;
                r.Enabled = f[2] == "1";
                r.Powered = f[3] == "1";
            }
            else
                r.AvailableN = null;
            rated[i] = r;
        }
        return true;
    }

    /// <summary>Formats a force with a sensible unit: N, kN or MN, with fewer decimals for bigger numbers.</summary>
    public static string Force(float newtons)
    {
        // Invariant culture so the decimal point is always "." whatever the PC's region settings.
        var ci = CultureInfo.InvariantCulture;
        float a = Math.Abs(newtons);
        if (a >= 1_000_000f) return (newtons / 1_000_000f).ToString(a >= 10_000_000f ? "0.0" : "0.00", ci) + " MN";
        if (a >= 1_000f) return (newtons / 1_000f).ToString(a >= 100_000f ? "0" : "0.0", ci) + " kN";
        return newtons.ToString("0", ci) + " N";
    }

    /// <summary>0..1 as a whole percentage, such as 0.8 -> "80%".</summary>
    private static string Percent(float f) => Math.Round(Math.Clamp(f, 0f, 1f) * 100f).ToString(CultureInfo.InvariantCulture) + "%";
}
