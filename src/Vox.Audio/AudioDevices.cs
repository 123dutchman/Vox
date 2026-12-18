using NAudio.CoreAudioApi;

namespace Vox.Audio;

public static class AudioDevices
{
    public static MMDevice DefaultCapture()
    {
        using var e = new MMDeviceEnumerator();
        return e.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
    }

    public static MMDevice DefaultRender()
    {
        using var e = new MMDeviceEnumerator();
        return e.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
    }

    /// <summary>Index of a device in the active-endpoint enumeration (used by the Voice Capture DSP).</summary>
    public static int IndexOf(DataFlow flow, MMDevice device)
    {
        using var e = new MMDeviceEnumerator();
        var all = e.EnumerateAudioEndPoints(flow, DeviceState.Active);
        for (int i = 0; i < all.Count; i++)
            if (all[i].ID == device.ID) return i;
        return -1;
    }

    /// <summary>Rough guess whether the device is a headset/headphones (no echo risk) or speakers.</summary>
    public static bool LooksLikeHeadset(MMDevice device)
    {
        var name = device.FriendlyName.ToLowerInvariant();
        string[] hints = ["headset", "headphone", "hoofdtelefoon", "koptelefoon", "earbuds", "airpods", "buds", "hands-free", "handsfree"];
        return hints.Any(name.Contains);
    }
}
