using System.Collections.Concurrent;
using System.Globalization;
using DrishtiRemote.App.ViewModels;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;
using DrishtiRemote.Tests.Services;
using static DrishtiRemote.Tests.App.ViewModelTestHarness;

namespace DrishtiRemote.Tests.App;

/// <summary>Headless tests for <see cref="HostChatViewModel"/> backed by a real host session.</summary>
public class HostChatViewModelTests
{
    private const string ActiveSubtitle = "End-to-end encrypted session chat. Messages are not saved.";
    private const string EndedSubtitle = "This session has ended.";

    private static async Task<HostService> StartHostAsync(int port)
    {
        return await ViewModelTestHarness.StartHostAsync(
            ViewModelTestHarness.DirectHostOptions(port),
            new FakeClipboard());
    }

    [Fact]
    public async Task Constructor_MarksChatReadAndMirrorsExistingHistory()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port);
        await using var controller = await ConnectDirectAsync(host, port, "Chat Controller");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Chat Controller");

        var sent = await controller.SendChatAsync("hello");
        Assert.True(sent.Success, sent.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => host.GetChatHistory(sessionId).Count == 1 && host.GetUnreadChatCount(sessionId) == 1,
            what: "controller chat stored unread");

        using var chat = new HostChatViewModel(host, host.Status.Sessions[0]);

        Assert.Equal(0, host.GetUnreadChatCount(sessionId));
        Assert.Equal("Chat - Chat Controller", chat.WindowTitle);
        Assert.Equal("Chat Controller", chat.ControllerName);
        Assert.Equal(sessionId, chat.SessionId);
        Assert.Equal(ActiveSubtitle, chat.HeaderSubtitle);
        Assert.True(chat.IsActive);
        Assert.True(chat.HasLines);
        Assert.False(chat.HasNoLines);
        var line = Assert.Single(chat.Lines);
        Assert.Equal("Chat Controller", line.Author);
        Assert.Equal("hello", line.Text);
        Assert.False(line.IsOutgoing);
        var stored = host.GetChatHistory(sessionId)[0];
        Assert.Equal(stored.TimestampUtc.ToLocalTime().ToString("HH:mm"), line.TimeText);
        Assert.Equal(string.Empty, chat.Draft);
        Assert.False(chat.CanSend);
        Assert.Equal(string.Empty, chat.StatusText);
        Assert.False(chat.HasStatusText);
        Assert.False(chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task IncomingMessages_MarkReadOnlyWhileWindowIsActive()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port);
        await using var controller = await ConnectDirectAsync(host, port, "Active Controller");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Active Controller");
        using var chat = new HostChatViewModel(host, host.Status.Sessions[0]);

        chat.SetWindowActive(true);
        var first = await controller.SendChatAsync("one");
        Assert.True(first.Success, first.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => chat.Lines.Count == 1 && host.GetUnreadChatCount(sessionId) == 0,
            what: "active chat window marks message read");
        Assert.Equal("one", chat.Lines[0].Text);

        // Inactive window keeps controller messages unread but still mirrors them.
        chat.SetWindowActive(false);
        var second = await controller.SendChatAsync("two");
        Assert.True(second.Success, second.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(() => chat.Lines.Count == 2, what: "inactive window mirrors message");
        Assert.Equal(1, host.GetUnreadChatCount(sessionId));
        Assert.Equal("Chat (1)", host.Status.Sessions[0].ChatButtonText);
        Assert.True(host.Status.Sessions[0].HasUnreadChat);
        Assert.Equal("two", chat.Lines[1].Text);
        Assert.Equal("Active Controller", chat.Lines[1].Author);

        // Host-sent messages never count as unread and appear as outgoing lines.
        var reply = await host.SendChatAsync(sessionId, "reply");
        Assert.True(reply.Success, reply.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(() => chat.Lines.Count == 3, what: "outgoing line mirrored");
        Assert.Equal("You", chat.Lines[2].Author);
        Assert.Equal("reply", chat.Lines[2].Text);
        Assert.True(chat.Lines[2].IsOutgoing);
        Assert.Equal(1, host.GetUnreadChatCount(sessionId));

        // Re-activating the window clears the unread count.
        chat.SetWindowActive(true);
        Assert.Equal(0, host.GetUnreadChatCount(sessionId));
        Assert.Equal("Chat", host.Status.Sessions[0].ChatButtonText);

        chat.SetWindowActive(false);
        var third = await controller.SendChatAsync("three");
        Assert.True(third.Success, third.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => chat.Lines.Count == 4 && host.GetUnreadChatCount(sessionId) == 1,
            what: "third message mirrored unread");
        Assert.Equal("three", chat.Lines[3].Text);
        Assert.Equal(4, host.GetChatHistory(sessionId).Count);
        chat.SetWindowActive(true);
        Assert.Equal(0, host.GetUnreadChatCount(sessionId));
    }

    [Fact]
    public async Task SendCommand_NormalizesClearsDraftAndReportsValidationErrors()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port);
        await using var controller = await ConnectDirectAsync(host, port, "Send Controller");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Send Controller");
        var received = new ConcurrentQueue<ChatMessage>();
        controller.ChatMessageReceived += message => received.Enqueue(message);
        using var chat = new HostChatViewModel(host, host.Status.Sessions[0]);

        chat.Draft = "  Hello\r\nhost  ";
        Assert.True(chat.CanSend);
        Assert.True(chat.SendCommand.CanExecute(null));
        await ViewModelTestHarness.RunAsync(chat.SendCommand);

        Assert.Equal(string.Empty, chat.Draft);
        Assert.Equal(string.Empty, chat.StatusText);
        Assert.False(chat.HasStatusText);
        Assert.False(chat.CanSend);
        Assert.False(chat.SendCommand.CanExecute(null));

        await ViewModelTestHarness.WaitUntilAsync(() => received.Count == 1, what: "controller received chat");
        Assert.True(received.TryDequeue(out var receivedMessage));
        Assert.Equal("Hello\nhost", receivedMessage!.Text);
        await ViewModelTestHarness.WaitUntilAsync(() => chat.Lines.Count == 1, what: "outgoing line mirrored");
        Assert.Equal("You", chat.Lines[0].Author);
        Assert.Equal("Hello\nhost", chat.Lines[0].Text);
        Assert.True(chat.Lines[0].IsOutgoing);
        Assert.True(TimeSpan.TryParseExact(chat.Lines[0].TimeText, @"hh\:mm", CultureInfo.InvariantCulture, out _));
        await ViewModelTestHarness.WaitUntilAsync(
            () => host.GetChatHistory(sessionId).Count == 1,
            what: "host transcript contains outgoing message");
        Assert.False(host.GetChatHistory(sessionId)[0].FromController);
        Assert.Equal(0, host.GetUnreadChatCount(sessionId));

        // Blank drafts are rejected by the host service and the error is shown.
        chat.Draft = "   ";
        Assert.False(chat.CanSend);
        await ViewModelTestHarness.RunAsync(chat.SendCommand);
        Assert.Equal("Enter a message to send.", chat.StatusText);
        Assert.True(chat.HasStatusText);
        Assert.Equal("   ", chat.Draft);
        Assert.True(chat.IsActive);

        // Editing the draft clears the error.
        chat.Draft = "fixed";
        Assert.Equal(string.Empty, chat.StatusText);
        Assert.False(chat.HasStatusText);

        // Oversized drafts are rejected with the character limit.
        chat.Draft = new string('a', ChatRules.MaxMessageChars + 1);
        await ViewModelTestHarness.RunAsync(chat.SendCommand);
        Assert.Equal("Chat messages are limited to 2000 characters.", chat.StatusText);
        Assert.True(chat.HasStatusText);
        Assert.Equal(new string('a', ChatRules.MaxMessageChars + 1), chat.Draft);
        Assert.True(chat.IsActive);
        Assert.Single(chat.Lines);

        chat.Draft = "ok";
        Assert.False(chat.HasStatusText);
    }

    [Fact]
    public async Task SessionEnd_MarksInactiveAndRejectsSends()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port);
        var controller = await ConnectDirectAsync(host, port, "Ending Controller");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Ending Controller");
        var session = host.Status.Sessions[0];
        using var chat = new HostChatViewModel(host, session);

        var sent = await controller.SendChatAsync("before end");
        Assert.True(sent.Success, sent.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(() => chat.Lines.Count == 1, what: "message mirrored");
        Assert.Equal(1, host.GetUnreadChatCount(sessionId));

        await controller.DisconnectAsync();
        await controller.DisposeAsync();
        await ViewModelTestHarness.WaitUntilAsync(() => !chat.IsActive, what: "chat window becomes inactive");

        Assert.Equal(EndedSubtitle, chat.HeaderSubtitle);
        // Lines are kept after the session ends so the window does not blank out.
        Assert.Single(chat.Lines);
        chat.Draft = "after end";
        Assert.False(chat.CanSend);
        Assert.False(chat.SendCommand.CanExecute(null));
        await ViewModelTestHarness.RunAsync(chat.SendCommand);
        Assert.Equal(EndedSubtitle, chat.StatusText);
        Assert.True(chat.HasStatusText);
        Assert.Equal("after end", chat.Draft);
        Assert.Empty(host.Status.Sessions);
        Assert.Empty(host.GetChatHistory(sessionId));

        // Opening a chat window for an already-ended session starts inactive.
        using var staleChat = new HostChatViewModel(host, session);
        Assert.False(staleChat.IsActive);
        Assert.Equal(EndedSubtitle, staleChat.HeaderSubtitle);
        Assert.False(staleChat.HasLines);
        Assert.True(staleChat.HasNoLines);
        staleChat.Draft = "nothing";
        Assert.False(staleChat.CanSend);
        await ViewModelTestHarness.RunAsync(staleChat.SendCommand);
        Assert.Equal(EndedSubtitle, staleChat.StatusText);
        Assert.Equal("nothing", staleChat.Draft);
    }

    [Fact]
    public async Task Dispose_UnsubscribesFromHostEvents()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port);
        await using var controller = await ConnectDirectAsync(host, port, "Disposed Chat");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "Disposed Chat");
        var chat = new HostChatViewModel(host, host.Status.Sessions[0]);
        chat.Dispose();
        chat.Dispose();

        var sent = await controller.SendChatAsync("after dispose");
        Assert.True(sent.Success, sent.ErrorMessage);
        await ViewModelTestHarness.WaitUntilAsync(
            () => host.GetChatHistory(sessionId).Count == 1,
            what: "host stored chat after window dispose");
        await Task.Delay(150);

        Assert.Empty(chat.Lines);
        Assert.Equal(1, host.GetUnreadChatCount(sessionId));
        Assert.Equal("Chat (1)", host.Status.Sessions[0].ChatButtonText);
    }

    [Fact]
    public async Task Lines_MirrorIncrementallyAndCapAtMaxHistory()
    {
        TestUiDispatcher.WaitReady();

        var port = TestPorts.GetFreeTcpPort();
        await using var host = await StartHostAsync(port);
        await using var controller = await ConnectDirectAsync(host, port, "History Controller");
        var sessionId = await ViewModelTestHarness.WaitForSessionAsync(host, "History Controller");
        using var chat = new HostChatViewModel(host, host.Status.Sessions[0]);

        Assert.True((await controller.SendChatAsync("a")).Success);
        await ViewModelTestHarness.WaitUntilAsync(() => chat.Lines.Count == 1, what: "first line mirrored");
        var firstLine = chat.Lines[0];

        Assert.True((await controller.SendChatAsync("b")).Success);
        await ViewModelTestHarness.WaitUntilAsync(() => chat.Lines.Count == 2, what: "second line mirrored");
        // Incremental reload appends to the existing collection instead of rebuilding it.
        Assert.Same(firstLine, chat.Lines[0]);

        const int extra = ChatRules.MaxHistoryEntries + 5;
        for (var i = 1; i <= extra; i++)
        {
            var sent = await controller.SendChatAsync($"m{i}");
            Assert.True(sent.Success, sent.ErrorMessage);
        }

        await ViewModelTestHarness.WaitUntilAsync(
            () => chat.Lines.Count == ChatRules.MaxHistoryEntries && chat.Lines[^1].Text == $"m{extra}",
            timeoutMs: 15_000,
            what: "history mirrored and trimmed to max entries");

        // Total entries are a, b, m1..m205 (207); the oldest 7 were trimmed so the first is m6.
        Assert.Equal("m6", chat.Lines[0].Text);
        Assert.Equal($"m{extra}", chat.Lines[^1].Text);
        Assert.Equal(ChatRules.MaxHistoryEntries, host.GetChatHistory(sessionId).Count);
        Assert.Equal($"m{extra}", host.GetChatHistory(sessionId)[^1].Text);
    }
}
