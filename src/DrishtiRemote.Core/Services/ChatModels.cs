namespace DrishtiRemote.Core.Services;

/// <summary>Outcome of sending an encrypted in-session chat message.</summary>
public sealed record ChatSendResult(bool Success, string? ErrorMessage = null)
{
    public static ChatSendResult Ok() => new(true);

    public static ChatSendResult Fail(string errorMessage) => new(false, errorMessage);
}

/// <summary>A chat message received from the remote peer over an encrypted session.</summary>
public sealed record ChatMessage(string Text, DateTimeOffset ReceivedAtUtc);

/// <summary>One line in a host session's ephemeral chat transcript.</summary>
public sealed record HostChatMessage(bool FromController, string Text, DateTimeOffset TimestampUtc);
