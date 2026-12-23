using System.Text.Json.Nodes;

namespace Vox.Gemini;

/// <summary>Base type for everything the Live API server sends back.</summary>
public abstract record LiveEvent;

public sealed record SetupCompleteEvent : LiveEvent;

/// <summary>A chunk of model audio: 16-bit little-endian mono PCM at 24 kHz.</summary>
public sealed record AudioChunkEvent(byte[] Pcm) : LiveEvent;

/// <summary>A text part in the model turn (only for text-modality models).</summary>
public sealed record ModelTextEvent(string Text) : LiveEvent;

/// <summary>Incremental transcription of what the user said.</summary>
public sealed record InputTranscriptEvent(string Text) : LiveEvent;

/// <summary>Incremental transcription of what the model says.</summary>
public sealed record OutputTranscriptEvent(string Text) : LiveEvent;

public sealed record GenerationCompleteEvent : LiveEvent;

public sealed record TurnCompleteEvent : LiveEvent;

/// <summary>The user barged in; the client must stop playback immediately.</summary>
public sealed record InterruptedEvent : LiveEvent;

public sealed record FunctionCall(string Id, string Name, JsonObject Args);

public sealed record ToolCallEvent(IReadOnlyList<FunctionCall> Calls) : LiveEvent;

public sealed record ToolCallCancellationEvent(IReadOnlyList<string> Ids) : LiveEvent;

/// <summary>
/// A step the model takes with its own tools (Claude Code in the projectmodus: a command, a file it edits): Vox does
/// not run it, only shows it. Ok is null when the step starts, true or false when it is done.
/// </summary>
/// <summary>A short line about long-running work (e.g. "Claude werkt aan Proef (2 min, 14 stappen)"): shown, not spoken.</summary>
public sealed record ProgressEvent(string Text) : LiveEvent;

public sealed record ExternalStepEvent(string Id, string Name, string Display, bool? Ok = null, string? Message = null) : LiveEvent;

public sealed record GoAwayEvent(string? TimeLeft) : LiveEvent;

public sealed record ResumptionUpdateEvent(string? NewHandle, bool Resumable) : LiveEvent;

public sealed record UsageEvent(int TotalTokens) : LiveEvent;
