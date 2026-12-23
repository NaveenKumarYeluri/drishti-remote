using DrishtiRemote.Core.Protocol;

namespace DrishtiRemote.Tests.Protocol;

public class ChatRulesTests
{
    [Fact]
    public void TryNormalize_TrimsFlattensControlCharactersAndKeepsLineBreaks()
    {
        Assert.True(ChatRules.TryNormalize("  Hello\r\nworld\rnext\u0007\tline  ", out var message, out var error));
        Assert.Null(error);
        Assert.Equal("Hello\nworld\nnext\tline", message);

        Assert.True(ChatRules.TryNormalize("no changes", out var unchanged, out var unchangedError));
        Assert.Null(unchangedError);
        Assert.Equal("no changes", unchanged);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t ")]
    [InlineData("\u0000\u0001\u0007\u001B")]
    public void TryNormalize_RejectsEmptyWhitespaceOrControlOnlyMessages(string? raw)
    {
        Assert.False(ChatRules.TryNormalize(raw, out var message, out var error));
        Assert.Equal(string.Empty, message);
        Assert.Equal("Enter a message to send.", error);
    }

    [Fact]
    public void TryNormalize_EnforcesMaximumMessageLengthAfterNormalization()
    {
        var atLimit = new string('a', ChatRules.MaxMessageChars);
        Assert.True(ChatRules.TryNormalize(atLimit, out var accepted, out var error));
        Assert.Null(error);
        Assert.Equal(atLimit, accepted);

        var tooLong = new string('a', ChatRules.MaxMessageChars + 1);
        Assert.False(ChatRules.TryNormalize(tooLong, out var rejected, out var longError));
        Assert.Equal(string.Empty, rejected);
        Assert.Contains(ChatRules.MaxMessageChars.ToString(), longError);

        // Surrounding whitespace is trimmed before the length check.
        Assert.True(ChatRules.TryNormalize("  " + atLimit + "  ", out var padded, out _));
        Assert.Equal(atLimit, padded);
    }

    [Fact]
    public void ControlMessageSerializer_RoundTripsChatTextAndOmitsNullFields()
    {
        var serialized = ControlMessageSerializer.Serialize(new ControlMessage
        {
            Type = ControlTypes.Chat,
            ChatText = "line 1\nline 2\t\"quoted\"",
            TimestampMs = 1234,
        });
        Assert.Contains("\"type\":\"chat\"", serialized);
        Assert.Contains("\"chatText\":\"line 1\\nline 2\\t\\\"quoted\\\"\"", serialized);

        var roundTripped = ControlMessageSerializer.Deserialize(serialized);
        Assert.NotNull(roundTripped);
        Assert.Equal(ControlTypes.Chat, roundTripped!.Type);
        Assert.Equal("line 1\nline 2\t\"quoted\"", roundTripped.ChatText);
        Assert.Equal(1234, roundTripped.TimestampMs);

        var withoutChat = ControlMessageSerializer.Serialize(new ControlMessage { Type = ControlTypes.Ping, Id = 7 });
        Assert.DoesNotContain("chatText", withoutChat);
    }

    [Fact]
    public void ControlMessageSerializer_DeserializesLegacyChatPayloadWithoutChatText()
    {
        var legacy = ControlMessageSerializer.Deserialize("{\"type\":\"chat\",\"id\":7}");
        Assert.NotNull(legacy);
        Assert.Equal(ControlTypes.Chat, legacy!.Type);
        Assert.Null(legacy.ChatText);
        Assert.False(ChatRules.TryNormalize(legacy.ChatText, out _, out _));
    }
}
