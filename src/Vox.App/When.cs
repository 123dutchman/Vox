namespace Vox.App;

/// <summary>A moment in a few words, as in a list of conversations: "14:05", "gisteren 14:05", "3 dec".</summary>
internal static class When
{
    public static string Short(DateTime utc)
    {
        if (utc == DateTime.MinValue) return "";
        var local = utc.ToLocalTime();
        var today = DateTime.Today;
        return local.Date == today ? local.ToString("HH:mm")
            : local.Date == today.AddDays(-1) ? "gisteren " + local.ToString("HH:mm")
            : local.ToString(local.Year == today.Year ? "d MMM" : "d MMM yyyy", new System.Globalization.CultureInfo("nl-NL"));
    }
}
