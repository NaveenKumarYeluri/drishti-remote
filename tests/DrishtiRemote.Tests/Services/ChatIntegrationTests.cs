using System.Collections.Concurrent;
using System.Net;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Services;

namespace DrishtiRemote.Tests.Services;

public class ChatIntegrationTests
{
    private static HostOptions BaseOptions(int port) => new()
    {
        DeviceId = "123456789",
        DisplayName = "Chat Host",
        ListenAddress = IPAddress.Loopback,
        DirectPort = port,
        EnableRelay = false,
        EnableLanDiscovery = false,
        EnableDirectListener = true,
        AllowIncoming = true,
        AllowAttended = true,
        DefaultJpegQuality = 70,
        DefaultMaxFps = 30,
        DefaultScale = 1.0,
        ApprovalTimeout = TimeSpan.FromSeconds(5),
        CodeRotationInterval = TimeSpan.FromMinutes(10),
    };

    private static async Task<HostService> StartHostAsync(HostOptions options)
    {
        var host = new HostService(new FakeScreenCapture(), new FakeInputSink(), new FakeClipboard { Text = "host" });
        host.ConsentRequested += prompt => prompt.Allow();
        await host.StartAsync(options);
        await TestPorts.WaitUntilAsync(() => host.Status.DirectListening, what: "direct listener started");
        return host;
    }

    private static async Task<ControllerService> ConnectAsync(HostService host, int port, bool viewOnly = false)
    {
        var controller = new ControllerService();
        controller.VideoFrameReceived += _ => { };
        var result = await controller.ConnectAsync(new ControllerConnectRequest
        {
            Mode = ConnectionMode.Direct,
            Target = $"127.0.0.1:{port}",
            Secret = host.CurrentCode,
            AuthMode = ControlTypes.AuthCode,
            ControllerName = "Chat Controller",
            ViewOnly = viewOnly,
        });

        Assert.True(result.Success, result.ErrorMessage);
        return controller;
    }

    private static async Task<Guid> WaitForSessionAsync(HostService host)
    {
        await TestPorts.WaitUntilAsync(() => host.Status.Sessions.Count == 1, what: "host session active");
        return host.Status.Sessions[0].Id;
    }

    [Fact]
    public async Task DirectSession_ChatSyncsBothDirectionsAndTracksUnread()
    {
        HostService? host = null;
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port));
            var hostMessages = new ConcurrentQueue<(Guid SessionId, HostChatMessage Message)>();
            host.ChatMessageAdded += (sessionId, message) => hostMessages.Enqueue((sessionId, message));

            await using var controller = await ConnectAsync(host, port);
            var controllerMessages = new ConcurrentQueue<ChatMessage>();
            controller.ChatMessageReceived += message => controllerMessages.Enqueue(message);

            var sessionId = await WaitForSessionAsync(host);
            var initial = host.Status.Sessions[0];
            Assert.Equal(0, initial.UnreadChatCount);
            Assert.False(initial.HasUnreadChat);
            Assert.Equal("Chat", initial.ChatButtonText);

            // Controller -> host
            var sent = await controller.SendChatAsync("  Hello\r\nhost\u0007!  ");
            Assert.True(sent.Success, sent.ErrorMessage);
            await TestPorts.WaitUntilAsync(() => hostMessages.Count == 1, what: "host chat message delivered");
            Assert.True(hostMessages.TryDequeue(out var incoming));
            Assert.Equal(sessionId, incoming.SessionId);
            Assert.True(incoming.Message.FromController);
            Assert.Equal("Hello\nhost!", incoming.Message.Text);
            Assert.Empty(controllerMessages);

            await TestPorts.WaitUntilAsync(
                () => host.Status.Sessions[0].UnreadChatCount == 1 && host.Status.Sessions[0].HasUnreadChat,
                what: "unread chat counted");
            var unreadSession = host.Status.Sessions[0];
            Assert.Equal("Chat (1)", unreadSession.ChatButtonText);
            var history = host.GetChatHistory(sessionId);
            Assert.Single(history);
            Assert.True(history[0].FromController);
            Assert.Equal("Hello\nhost!", history[0].Text);

            HostService eventHost = host;
            var stateChanged = 0;
            eventHost.StateChanged += () => Interlocked.Increment(ref stateChanged);
            eventHost.MarkChatRead(sessionId);
            Assert.Equal(0, eventHost.GetUnreadChatCount(sessionId));
            Assert.Equal("Chat", eventHost.Status.Sessions[0].ChatButtonText);
            Assert.True(Volatile.Read(ref stateChanged) >= 1);
            Assert.Single(eventHost.GetChatHistory(sessionId));

            // Host -> controller (outgoing host messages never increment host unread)
            var reply = await eventHost.SendChatAsync(sessionId, "  Reply\r\nline 2\t.  ");
            Assert.True(reply.Success, reply.ErrorMessage);
            await TestPorts.WaitUntilAsync(() => controllerMessages.Count == 1, what: "controller chat message delivered");
            Assert.True(controllerMessages.TryDequeue(out var replyMessage));
            Assert.Equal("Reply\nline 2\t.", replyMessage.Text);
            Assert.True((DateTimeOffset.UtcNow - replyMessage.ReceivedAtUtc).Duration() < TimeSpan.FromSeconds(10));

            await TestPorts.WaitUntilAsync(() => hostMessages.Count == 1, what: "outgoing host chat line recorded");
            Assert.True(hostMessages.TryDequeue(out var outgoing));
            Assert.Equal(sessionId, outgoing.SessionId);
            Assert.False(outgoing.Message.FromController);
            Assert.Equal("Reply\nline 2\t.", outgoing.Message.Text);
            Assert.Equal(0, eventHost.GetUnreadChatCount(sessionId));
            Assert.Equal(2, eventHost.GetChatHistory(sessionId).Count);

            // Invalid messages are rejected on both sides before hitting the wire.
            var blankController = await controller.SendChatAsync("   \r\n\t");
            Assert.False(blankController.Success);
            Assert.Equal("Enter a message to send.", blankController.ErrorMessage);

            var longController = await controller.SendChatAsync(new string('a', ChatRules.MaxMessageChars + 1));
            Assert.False(longController.Success);
            Assert.Contains(ChatRules.MaxMessageChars.ToString(), longController.ErrorMessage ?? string.Empty);

            var blankHost = await eventHost.SendChatAsync(sessionId, "  ");
            Assert.False(blankHost.Success);
            Assert.Equal("Enter a message to send.", blankHost.ErrorMessage);

            var longHost = await eventHost.SendChatAsync(sessionId, new string('b', ChatRules.MaxMessageChars + 1));
            Assert.False(longHost.Success);
            Assert.Contains(ChatRules.MaxMessageChars.ToString(), longHost.ErrorMessage ?? string.Empty);

            var missingHost = await eventHost.SendChatAsync(Guid.NewGuid(), "hello?");
            Assert.False(missingHost.Success);
            Assert.Contains("no longer active", missingHost.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Raw malformed chat controls from a modified peer are ignored by the host receiver.
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Chat, ChatText = "   " }));
            Assert.True(await controller.SendControlAsync(new ControlMessage
            {
                Type = ControlTypes.Chat,
                ChatText = new string('x', ChatRules.MaxMessageChars + 1),
            }));
            Assert.True(await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Chat, ChatText = "raw message" }));
            await TestPorts.WaitUntilAsync(() => hostMessages.Count == 1, what: "raw valid chat delivered after invalid ones");
            Assert.True(hostMessages.TryDequeue(out var rawIncoming));
            Assert.True(rawIncoming.Message.FromController);
            Assert.Equal("raw message", rawIncoming.Message.Text);
            Assert.Equal(3, eventHost.GetChatHistory(sessionId).Count);
            Assert.Equal(1, eventHost.GetUnreadChatCount(sessionId));
            Assert.Empty(hostMessages);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task DirectViewOnlySession_ChatRemainsAvailableBothWays()
    {
        HostService? host = null;
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port));
            var hostMessages = new ConcurrentQueue<HostChatMessage>();
            host.ChatMessageAdded += (_, message) => hostMessages.Enqueue(message);

            await using var controller = await ConnectAsync(host, port, viewOnly: true);
            var controllerMessages = new ConcurrentQueue<ChatMessage>();
            controller.ChatMessageReceived += message => controllerMessages.Enqueue(message);

            var sessionId = await WaitForSessionAsync(host);
            Assert.True(controller.IsViewOnly);
            Assert.True(host.Status.Sessions[0].ViewOnly);

            var sent = await controller.SendChatAsync("view-only hello");
            Assert.True(sent.Success, sent.ErrorMessage);
            await TestPorts.WaitUntilAsync(() => hostMessages.Count == 1, what: "view-only controller chat delivered");
            Assert.True(hostMessages.TryDequeue(out var incoming));
            Assert.True(incoming.FromController);
            Assert.Equal("view-only hello", incoming.Text);
            await TestPorts.WaitUntilAsync(() => host.Status.Sessions[0].UnreadChatCount == 1, what: "view-only unread counted");

            var reply = await host.SendChatAsync(sessionId, "view-only reply");
            Assert.True(reply.Success, reply.ErrorMessage);
            await TestPorts.WaitUntilAsync(() => controllerMessages.Count == 1, what: "view-only host chat delivered");
            Assert.True(controllerMessages.TryDequeue(out var replyMessage));
            Assert.Equal("view-only reply", replyMessage.Text);

            // View-only still blocks remote input.
            Assert.False(await controller.MouseMoveAsync(0.5, 0.5));
            Assert.False(await controller.TextAsync("blocked"));
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task DisconnectingSession_ClearsChatHistoryAndRejectsFurtherSends()
    {
        HostService? host = null;
        try
        {
            var port = TestPorts.GetFreeTcpPort();
            host = await StartHostAsync(BaseOptions(port));
            var hostMessageCount = 0;
            host.ChatMessageAdded += (_, _) => Interlocked.Increment(ref hostMessageCount);

            var controller = await ConnectAsync(host, port);
            var controllerMessages = new ConcurrentQueue<ChatMessage>();
            controller.ChatMessageReceived += message => controllerMessages.Enqueue(message);
            var sessionId = await WaitForSessionAsync(host);

            Assert.True((await controller.SendChatAsync("before disconnect")).Success);
            await TestPorts.WaitUntilAsync(
                () => host.GetChatHistory(sessionId).Count == 1 && host.GetUnreadChatCount(sessionId) == 1,
                what: "chat and unread stored");

            await controller.DisconnectAsync();
            await controller.DisposeAsync();
            await TestPorts.WaitUntilAsync(
                () => host.Status.Sessions.Count == 0 &&
                      host.GetChatHistory(sessionId).Count == 0 &&
                      host.GetUnreadChatCount(sessionId) == 0,
                what: "chat transcript cleared on session end");

            var countBefore = Volatile.Read(ref hostMessageCount);
            var afterEnd = await host.SendChatAsync(sessionId, "after end");
            Assert.False(afterEnd.Success);
            Assert.Contains("no longer active", afterEnd.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(countBefore, Volatile.Read(ref hostMessageCount));

            var disconnectedSend = await controller.SendChatAsync("after disconnect");
            Assert.False(disconnectedSend.Success);
            Assert.Equal("The session is not connected.", disconnectedSend.ErrorMessage);
            Assert.Empty(controllerMessages);
        }
        finally
        {
            if (host is not null)
            {
                await host.DisposeAsync();
            }
        }
    }
}
