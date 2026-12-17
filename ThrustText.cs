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
    /// <summary>True when the whole grid is switched off (multiplayer guest reading only).</summary>
    public bool GridOff;
    /// <summary>True when the block is damaged or not fully built (multiplayer guest reading only).</summary>
    public bool Broken;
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
    /// The second line only appears when every thruster's live value is known.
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

        // Line 2 needs a live value for every thruster (not known yet, or not readable).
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
            else if (t.GridOff)
                sb.Append(" (grid is off)");
            else if (t.Broken)
                sb.Append(" (damaged or not finished)");
            else if (!t.Powered)
                sb.Append(" (no power or fuel)");
            else if (t.Efficiency < 0.999f)
                sb.Append(" (").Append(Percent(t.Efficiency)).Append(" efficiency here)");
        }
        else
        {
            // Several thrusters: summarise as "(80% of max, 2 off, 1 without power or fuel)".
            int off = thrusters.Count(t => !t.Enabled);
            int gridOff = thrusters.Count(t => t.Enabled && t.GridOff);
            int broken = thrusters.Count(t => t.Enabled && !t.GridOff && t.Broken);
            int unpowered = thrusters.Count(t => t.Enabled && !t.GridOff && !t.Broken && !t.Powered);
            var notes = new List<string>();
            if (rated > 0f && available < rated * 0.999f)
                notes.Add(Percent(available / rated) + " of max");
            if (off > 0) notes.Add(off + " off");
            if (gridOff > 0) notes.Add(gridOff + " on a grid that is off");
            if (broken > 0) notes.Add(broken + " damaged or not finished");
            if (unpowered > 0) notes.Add(unpowered + " without power or fuel");
            if (notes.Count > 0)
                sb.Append(" (").Append(string.Join(", ", notes)).Append(')');
        }
        return sb.ToString();
    }

    // Multiplayer guest: second line when the air density where the ship is can't be read.
    public const string NoAirData = "Available here: couldn't read the air density here.";

    /// <summary>Rated line plus a status line (used when "Available here" can't be worked out).</summary>
    public static string WithStatus(IReadOnlyList<ThrusterReading> thrusters, int selectedBlocks, string status)
    {
        var s = Format(thrusters, selectedBlocks);
        return s.Length == 0 ? s : s + "\n" + status;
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
