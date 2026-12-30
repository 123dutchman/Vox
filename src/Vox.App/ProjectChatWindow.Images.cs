using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Vox.Core.Claude;
using Vox.Vision;

namespace Vox.App;

/// <summary>Images with a request: pasted in the input box, dropped on the window or chosen, and shown in the conversation.</summary>
public partial class ProjectChatWindow
{
    private Window? _picture;
    private (FrameworkElement Editor, ImageTray Tray)? _editing; // a request being changed

    private void AttachImages()
    {
        Prepare(Tray, InputBox);
        AttachButton.Click += (_, _) => ChooseImages();
        PreviewDragOver += (_, e) =>
        {
            if (!Pictures.IsIn(e.Data)) return; // text goes in the box as usual
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        };
        PreviewDrop += (_, e) =>
        {
            if (!Pictures.IsIn(e.Data)) return;
            e.Handled = true;
            bool inEditor = _editing is { } open && e.OriginalSource is DependencyObject at && open.Editor.IsAncestorOf(at);
            (inEditor ? _editing!.Value.Tray : Tray).Add(e.Data);
            Activate();
            if (!inEditor) InputBox.Focus();
        };
    }

    private void Prepare(ImageTray tray, TextBox box)
    {
        tray.PasteFrom(box);
        tray.Opened += ShowPicture;
        tray.Problem += Notice;
    }

    private void ChooseImages()
    {
        var dialog = new OpenFileDialog { Title = "Afbeeldingen toevoegen", Filter = Pictures.FileFilter, Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        Tray.Add(dialog.FileNames);
        InputBox.Focus();
    }

    /// <summary>A request in the conversation: its images above its text.</summary>
    private FrameworkElement RequestBody(ProjectEntry e)
    {
        if (e.Images.Count == 0) return RequestText(e.Text);
        var body = new StackPanel();
        var images = new WrapPanel { Margin = new Thickness(0, 3, -8, e.Text.Length > 0 ? 2 : -4) };
        foreach (var image in e.Images)
        {
            var thumb = ImageTray.Thumb(image, e.Images.Count == 1 ? 320 : 180, e.Images.Count == 1 ? 150 : 96, () => ShowPicture(image));
            thumb.Margin = new Thickness(0, 0, 8, 6);
            images.Children.Add(thumb);
        }
        body.Children.Add(images);
        if (e.Text.Length > 0) body.Children.Add(RequestText(e.Text));
        return body;
    }

    /// <summary>The whole image in a window of its own, until a click, Esc or another window.</summary>
    private void ShowPicture(AttachedImage image)
    {
        _picture?.Close();
        if (Pictures.Load(image) is not { } source) { Notice("Deze afbeelding is niet te tonen."); return; }
        var area = SystemParameters.WorkArea;
        var window = new Window
        {
            Title = "Vox: afbeelding", Owner = this, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = Topmost,
            SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterScreen, Background = new SolidColorBrush(Color.FromRgb(0x19, 0x1A, 0x20)),
            Content = new Image
            {
                Source = source, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, MaxWidth = area.Width * 0.9, MaxHeight = area.Height * 0.9,
                Margin = new Thickness(8), ToolTip = "Klik of Esc om te sluiten",
            },
        };
        bool closing = false;
        IntPtr handle = IntPtr.Zero;
        window.SourceInitialized += (_, _) => CaptureShield.Add(handle = new WindowInteropHelper(window).Handle); // like this window
        window.Closing += (_, _) => closing = true;
        window.Closed += (_, _) => { CaptureShield.Remove(handle); if (_picture == window) _picture = null; };
        window.Deactivated += (_, _) => { if (!closing) window.Close(); };
        window.MouseLeftButtonUp += (_, _) => window.Close();
        window.PreviewKeyDown += (_, k) => { if (k.Key == Key.Escape) { k.Handled = true; window.Close(); } };
        _picture = window;
        window.Show();
        window.Activate();
    }

    private static bool CopyPicture(AttachedImage image)
    {
        if (Pictures.Load(image) is not { } source) return false;
        try { Clipboard.SetImage(source); return true; }
        catch (ExternalException) { return false; }
    }
}
