using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

/// <summary>An image the user adds to a request (a pasted screenshot, a dropped or chosen file).</summary>
public sealed record AttachedImage(byte[] Data, string MediaType)
{
    /// <summary>For one request. All images of a conversation go to Claude again at every step, and a request has a size limit.</summary>
    public const int MaxPerRequest = 10;

    /// <summary>Longest side in pixels: what Claude accepts in a conversation with many images.</summary>
    public const int MaxSide = 2000;

    /// <summary>A bigger file goes as JPEG.</summary>
    public const int MaxPngBytes = 1_000_000;

    /// <summary>Above the images in a request: tells Claude (and Vox, reading the conversation back) which images are the user's.</summary>
    internal const string Marker = "<system-reminder>Bijgevoegd door de gebruiker";

    internal static string Note(int count) =>
        $"{Marker}: {(count == 1 ? "de afbeelding" : $"de {count} afbeeldingen")} hieronder. Een beeld hierboven is het automatische schermbeeld van Vox.</system-reminder>";

    /// <summary>What a request is called when it has no text.</summary>
    public static string Label(int count) => count == 1 ? "Afbeelding" : $"{count} afbeeldingen";

    internal JsonObject Block() => new()
    {
        ["type"] = "image",
        ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = MediaType, ["data"] = Convert.ToBase64String(Data) },
    };

    /// <summary>
    /// The user's images in a kept request. Vox itself adds the screen to a request, so there only what comes after
    /// <see cref="Marker"/> counts; in a conversation of Claude Code every image is the user's.
    /// </summary>
    /// <param name="message">A line of the CLI's file: a request, or one sent while Claude worked.</param>
    internal static IReadOnlyList<AttachedImage> In(JsonObject message)
    {
        if ((message["message"]?["content"] ?? message["attachment"]?["prompt"]) is not JsonArray content) return [];
        bool theirs = !IsFromVox(message);
        List<AttachedImage>? found = null;
        foreach (var block in content.OfType<JsonObject>())
        {
            if ((string?)block["type"] == "text" && ((string?)block["text"])?.StartsWith(Marker, StringComparison.Ordinal) == true) theirs = true;
            if (!theirs || (string?)block["type"] != "image" || (string?)block["source"]?["data"] is not { Length: > 0 } data) continue;
            try { (found ??= []).Add(new AttachedImage(Convert.FromBase64String(data), (string?)block["source"]?["media_type"] ?? "image/png")); }
            catch (FormatException) { }
        }
        return found ?? [];
    }

    /// <summary>The CLI notes in each line which program ran it; Vox runs it through the SDK way of working.</summary>
    private static bool IsFromVox(JsonObject message) => ((string?)message["entrypoint"])?.StartsWith("sdk", StringComparison.Ordinal) != false;
}
