using System.Windows;
using System.Windows.Controls;
using Vox.Core;

namespace Vox.App;

/// <summary>The kept conversations of the project, as menu items: back to one, or take it off the list.</summary>
internal static class ProjectConversationMenu
{
    public static void AddTo(ItemsControl menu, VoxSession session, Action<string> error, Action? switched = null)
    {
        var list = session.ProjectConversations();
        if (list.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "Nog geen bewaarde gesprekken", IsEnabled = false });
            return;
        }
        foreach (var c in list)
        {
            var mi = new MenuItem
            {
                Header = Label(c.Title),
                InputGestureText = When(c.LastUsedUtc),
                IsCheckable = true,
                IsChecked = c.Current,
                ToolTip = c.Current ? "Het gesprek dat nu open is" : "Terug naar dit gesprek; Claude gaat verder waar het bleef",
            };
            var id = c.Id;
            mi.Click += async (_, _) =>
            {
                mi.IsChecked = c.Current;
                if (c.Current) return;
                if (session.ProjectTranscript.Busy) { error("Claude is nog bezig; wacht tot hij klaar is of stop hem eerst."); return; }
                try { await session.SwitchProjectConversationAsync(id); switched?.Invoke(); }
                catch (Exception ex) { error("Gesprek openen: " + ex.Message); }
            };
            menu.Items.Add(mi);
        }
        var remove = new MenuItem { Header = "Uit de lijst halen" };
        foreach (var c in list)
        {
            var r = new MenuItem { Header = Label(c.Title), InputGestureText = When(c.LastUsedUtc) };
            var id = c.Id;
            r.Click += async (_, _) =>
            {
                if (c.Current && session.ProjectTranscript.Busy) { error("Claude is nog bezig met dit gesprek; stop hem eerst."); return; }
                try { await session.RemoveProjectConversationAsync(id); switched?.Invoke(); }
                catch (Exception ex) { error("Uit de lijst halen: " + ex.Message); }
            };
            remove.Items.Add(r);
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(remove);
    }

    // A TextBlock: a plain string header would turn "_" into an access key.
    private static TextBlock Label(string text) => new() { Text = text, MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis };

    public static string When(DateTime utc)
    {
        if (utc == DateTime.MinValue) return "";
        var local = utc.ToLocalTime();
        var today = DateTime.Today;
        return local.Date == today ? local.ToString("HH:mm")
            : local.Date == today.AddDays(-1) ? "gisteren " + local.ToString("HH:mm")
            : local.ToString(local.Year == today.Year ? "d MMM" : "d MMM yyyy", new System.Globalization.CultureInfo("nl-NL"));
    }
}
