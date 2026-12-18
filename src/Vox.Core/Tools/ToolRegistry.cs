using System.Text.Json.Nodes;

namespace Vox.Core.Tools;

public sealed record ToolResult(bool Ok, string Message, JsonObject? Data = null)
{
    /// <summary>A screenshot (JPEG) to attach to the response.</summary>
    public byte[]? Image { get; init; }

    public static ToolResult Success(string message, JsonObject? data = null) => new(true, message, data);
    public static ToolResult Fail(string message, JsonObject? data = null) => new(false, message, data);
}

/// <summary>A function the model can call.</summary>
public sealed class ToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    /// <summary>Parameter schema (OpenAPI subset, uppercase types), or null for no parameters.</summary>
    public JsonObject? Parameters { get; init; }
    public required Func<JsonObject, CancellationToken, Task<ToolResult>> Handler { get; init; }
    /// <summary>Short human-readable description of a call, for the overlay (e.g. "Kladblok openen").</summary>
    public Func<JsonObject, string>? Display { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>
    /// A shortcut that does something a person would do with mouse and keyboard directly (start a program, open a web address,
    /// switch windows). Only offered when "Snelle commando's" is on; otherwise Vox clicks and types like the user.
    /// </summary>
    public bool IsCommand { get; init; }
    /// <summary>Attach a fresh screenshot to the response when the screen changed (false for tools that change nothing visible).</summary>
    public bool RefreshScreen { get; init; } = true;
    /// <summary>How long to let the UI repaint before that screenshot (menus and pages animate after a click).</summary>
    public int ScreenSettleMs { get; init; } = 120;
    /// <summary>Always send that screenshot, also when the change detection sees nothing (thin drawn lines fall under its threshold).</summary>
    public bool AlwaysSendScreen { get; init; }
    /// <summary>When the screen looks unchanged after the action, keep watching this long (a dialog that opens after a delay).</summary>
    public int WaitForChangeMs { get; init; }
    /// <summary>
    /// Runs next to the queue instead of in it (a long task such as a Computer Use run), declared NON_BLOCKING so
    /// the model keeps talking; its result arrives when it is done.
    /// </summary>
    public bool Background { get; init; }
}

/// <summary>What the screen hook adds to a tool response: an image and/or a short note for the model.</summary>
public sealed record ToolScreen(byte[]? Image, string? Note, string? Ui = null);

public sealed class ToolRegistry
{
    private readonly Dictionary<string, ToolDefinition> _tools = new(StringComparer.Ordinal);

    public void Add(ToolDefinition tool) => _tools[tool.Name] = tool;

    public bool TryGet(string name, out ToolDefinition tool) => _tools.TryGetValue(name, out tool!);

    public IReadOnlyCollection<ToolDefinition> All => _tools.Values;

    /// <param name="behavior">"BLOCKING", "NON_BLOCKING" or null/empty to omit.</param>
    public List<JsonObject> Declarations(string? behavior, Func<ToolDefinition, bool>? where = null)
    {
        var list = new List<JsonObject>();
        foreach (var t in _tools.Values)
        {
            if (where is not null && !where(t)) continue;
            var d = new JsonObject { ["name"] = t.Name, ["description"] = t.Description };
            if (t.Parameters is not null) d["parameters"] = t.Parameters.DeepClone();
            if (t.Background) d["behavior"] = "NON_BLOCKING";
            else if (!string.IsNullOrWhiteSpace(behavior)) d["behavior"] = behavior;
            list.Add(d);
        }
        return list;
    }

    // ------------------------------------------------------------------ schema helpers

    public static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] props)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, type, desc, req) in props)
        {
            properties[name] = new JsonObject { ["type"] = type, ["description"] = desc };
            if (req) required.Add(name);
        }
        var schema = new JsonObject { ["type"] = "OBJECT", ["properties"] = properties };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    public static string Str(JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var v) && v is JsonValue jv && jv.TryGetValue(out string? s) ? s ?? "" : "";

    public static int Int(JsonObject args, string name, int fallback)
    {
        if (!args.TryGetPropertyValue(name, out var v) || v is not JsonValue jv) return fallback;
        if (jv.TryGetValue(out int i)) return i;
        if (jv.TryGetValue(out double d)) return (int)d;
        if (jv.TryGetValue(out string? s) && int.TryParse(s, out i)) return i;
        return fallback;
    }

    public static bool Bool(JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var v) && v is JsonValue jv
        && ((jv.TryGetValue(out bool b) && b) || (jv.TryGetValue(out string? s) && s == "true"));
}
