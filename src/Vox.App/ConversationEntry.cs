using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace Vox.App;

public enum EntryRole { UserVoice, UserText, Assistant, Action, System }

public sealed class ConversationEntry(EntryRole role) : INotifyPropertyChanged
{
    private static readonly Brush UserBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0xCC, 0xD6)));
    private static readonly Brush AssistantBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF5)));
    private static readonly Brush ActionBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9F, 0xE7, 0xDA)));
    private static readonly Brush SystemBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0x9B, 0x9F)));

    private string _text = "";
    private int? _latencyMs;

    public EntryRole Role { get; } = role;
    public DateTime Time { get; } = DateTime.Now;

    public string Text
    {
        get => _text;
        set { _text = value; OnChanged(); }
    }

    public int? LatencyMs
    {
        get => _latencyMs;
        set { _latencyMs = value; OnChanged(nameof(Header)); }
    }

    public string Header => Role switch
    {
        EntryRole.UserVoice => $"Jij (gesproken) · {Time:HH:mm}",
        EntryRole.UserText => $"Jij (getypt) · {Time:HH:mm}",
        EntryRole.Assistant => $"Vox · {Time:HH:mm}" + (LatencyMs is { } ms ? $" · {ms} ms" : ""),
        EntryRole.Action => $"Actie · {Time:HH:mm}" + (LatencyMs is { } ams ? $" · {ams} ms" : ""),
        _ => $"Melding · {Time:HH:mm}",
    };

    public Brush Foreground => Role switch
    {
        EntryRole.Assistant => AssistantBrush,
        EntryRole.System => SystemBrush,
        EntryRole.Action => ActionBrush,
        _ => UserBrush,
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }
}
