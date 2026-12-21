#if DEBUG
using Android.Content;

namespace Vox.Android.Control;

/// <summary>
/// Debug builds only: runs a <see cref="DebugCommands"/> command sent from the PC with
/// <c>adb shell am broadcast -n nl.vox.proef/.Control.DebugReceiver --es cmd "..."</c>.
/// The sender must hold android.permission.DUMP: adb has it, ordinary apps cannot get it, so no other app can make Vox tap.
/// </summary>
[BroadcastReceiver(Name = "nl.vox.proef.Control.DebugReceiver", Exported = true, Permission = "android.permission.DUMP")]
public sealed class DebugReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        var cmd = intent?.GetStringExtra("cmd");
        if (context is null || string.IsNullOrWhiteSpace(cmd)) return;
        var app = context.ApplicationContext!;
        _ = Task.Run(() => DebugCommands.RunAsync(app, cmd));
    }
}
#endif
