namespace DrishtiRemote.App.ViewModels;

/// <summary>One rendered line in a chat panel or chat window.</summary>
public sealed class ChatDisplayLine
{
    public string Author { get; init; } = string.Empty;

    public string Text { get; init; } = string.Empty;

    public string TimeText { get; init; } = string.Empty;

    /// <summary>True when this client sent the message.</summary>
    public bool IsOutgoing { get; init; }
}
