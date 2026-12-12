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
    public bool Powered;
    public bool Enabled;
    public string ThrustClass;
}

/// <summary>Builds the text shown under the block description in the terminal.</summary>
internal static class ThrustText
{
    public static string Format(IReadOnlyList<ThrusterReading> thrusters, int selectedBlocks)
    {
        if (thrusters.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        float rated = 0f;
        foreach (var t in thrusters)
            rated += t.RatedN;

        if (thrusters.Count == 1)
            sb.Append("Max thrust: ").Append(Force(rated));
        else
        {
            sb.Append("Max thrust: ").Append(Force(rated)).Append(" total, ").Append(thrusters.Count).Append(" thrusters");
            if (selectedBlocks > thrusters.Count)
                sb.Append(" of ").Append(selectedBlocks).Append(" selected blocks");
        }

        bool allKnown = thrusters.All(t => t.AvailableN.HasValue);
        if (!allKnown)
            return sb.ToString();

        float available = thrusters.Sum(t => t.AvailableN!.Value);
        sb.Append('\n').Append("Available here: ").Append(Force(available));

        if (thrusters.Count == 1)
        {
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

    public static string Force(float newtons)
    {
        var ci = CultureInfo.InvariantCulture;
        float a = Math.Abs(newtons);
        if (a >= 1_000_000f) return (newtons / 1_000_000f).ToString(a >= 10_000_000f ? "0.0" : "0.00", ci) + " MN";
        if (a >= 1_000f) return (newtons / 1_000f).ToString(a >= 100_000f ? "0" : "0.0", ci) + " kN";
        return newtons.ToString("0", ci) + " N";
    }

    private static string Percent(float f) => Math.Round(Math.Clamp(f, 0f, 1f) * 100f).ToString(CultureInfo.InvariantCulture) + "%";
}
