using System.Net;
using System.Net.Sockets;
using DrishtiRemote.Core.Protocol;
using DrishtiRemote.Core.Security;
using DrishtiRemote.Core.Session;
using DrishtiRemote.Core.Transport;

namespace DrishtiRemote.Tests.Session;

public class SessionHandshakeTests
{
    private const string Otp = "ABCD-2345";

    private sealed record HandshakePair(
        ControllerHandshakeResult Controller,
        HostHandshakeResult Host,
        TcpTransport ClientTransport,
        TcpTransport ServerTransport);

    private static async Task<HandshakePair> RunAsync(
        HostAuthOptions options,
        string controllerSecret,
        string authMode = ControlTypes.AuthCode,
        Func<AuthContext, CancellationToken, Task<bool>>? approve = null,
        string controllerName = "Test Controller",
        bool viewOnly = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var clientTask = TcpTransport.ConnectAsync("127.0.0.1", port);
        var accepted = await listener.AcceptTcpClientAsync();
        listener.Stop();
        var serverTransport = TcpTransport.FromConnectedClient(accepted);
        var clientTransport = await clientTask;

        approve ??= (_, _) => Task.FromResult(true);

        var hostTask = SessionHandshake.AcceptAsHostAsync(serverTransport, options, approve, approvalTimeout: TimeSpan.FromSeconds(5));
        var controllerTask = SessionHandshake.ConnectAsControllerAsync(
            clientTransport,
            controllerSecret,
            authMode,
            controllerName,
            approvalTimeout: TimeSpan.FromSeconds(5),
            viewOnly: viewOnly);

        await Task.WhenAll(hostTask, controllerTask);
        return new HandshakePair(await controllerTask, await hostTask, clientTransport, serverTransport);
    }

    [Fact]
    public async Task AttendedSession_WithCorrectCode_IsAcceptedAndEncrypted()
    {
        AuthContext? capturedContext = null;
        var pair = await RunAsync(
            new HostAuthOptions { AllowAttended = true, OneTimeCodeProvider = () => Otp },
            controllerSecret: "abcd 2345",
            approve: (ctx, _) =>
            {
                capturedContext = ctx;
                return Task.FromResult(true);
            });

        try
        {
            Assert.True(pair.Controller.Success, pair.Controller.ErrorMessage);
            Assert.True(pair.Host.Success, pair.Host.ErrorMessage);
            Assert.NotNull(pair.Controller.Session);
            Assert.NotNull(pair.Host.Session);
            Assert.Equal(ControlTypes.AuthCode, pair.Host.AuthMode);
            Assert.False(pair.Host.IsUnattended);
            Assert.Equal("Test Controller", pair.Host.ControllerName);
            Assert.False(pair.Host.ViewOnly);
            Assert.False(pair.Controller.ViewOnly);
            Assert.NotNull(capturedContext);
            Assert.Equal("Test Controller", capturedContext!.ControllerName);
            Assert.Equal(TransportKind.DirectTcp, capturedContext.TransportKind);
            Assert.False(capturedContext.IsUnattended);
            Assert.False(capturedContext.ViewOnly);

            var controller = pair.Controller.Session!;
            var host = pair.Host.Session!;

            await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Hello, Name = "controller-app", Version = "0.1.0" });
            var hello = await host.ReceiveAsync();
            var helloMessage = Assert.IsType<SessionPacket.Control>(hello).Message;
            Assert.Equal(ControlTypes.Hello, helloMessage.Type);
            Assert.Equal("controller-app", helloMessage.Name);

            await host.SendControlAsync(new ControlMessage { Type = ControlTypes.SessionInfo, HostName = "Host PC", ProtocolVersion = 1 });
            var info = Assert.IsType<SessionPacket.Control>(await controller.ReceiveAsync());
            Assert.Equal("Host PC", info.Message.HostName);

            await controller.SendClipboardAsync("hello clipboard");
            var clipboard = Assert.IsType<SessionPacket.ClipboardText>(await host.ReceiveAsync());
            Assert.Equal("hello clipboard", clipboard.Text);
        }
        finally
        {
            if (pair.Controller.Session is not null) await pair.Controller.Session.DisposeAsync();
            if (pair.Host.Session is not null) await pair.Host.Session.DisposeAsync();
            await pair.ClientTransport.DisposeAsync();
            await pair.ServerTransport.DisposeAsync();
        }
    }

    [Fact]
    public async Task AttendedSession_WithWrongCode_IsRejectedBeforeApprovalPrompt()
    {
        var approvalCalled = false;
        var pair = await RunAsync(
            new HostAuthOptions { AllowAttended = true, OneTimeCodeProvider = () => Otp },
            controllerSecret: "WXYZ-9876",
            approve: (_, _) =>
            {
                approvalCalled = true;
                return Task.FromResult(true);
            });

        await CleanupAsync(pair);

        Assert.False(pair.Controller.Success);
        Assert.False(pair.Host.Success);
        Assert.Equal(HandshakeErrors.AuthFailed, pair.Controller.ErrorCode);
        Assert.Equal(HandshakeErrors.AuthFailed, pair.Host.ErrorCode);
        Assert.False(approvalCalled);
        Assert.Null(pair.Controller.Session);
        Assert.Null(pair.Host.Session);
    }

    [Fact]
    public async Task AttendedViewOnlySession_IsNegotiatedToApprovalAndBothSides()
    {
        AuthContext? capturedContext = null;
        var pair = await RunAsync(
            new HostAuthOptions { AllowAttended = true, OneTimeCodeProvider = () => Otp },
            controllerSecret: Otp,
            approve: (ctx, _) =>
            {
                capturedContext = ctx;
                return Task.FromResult(true);
            },
            viewOnly: true);

        try
        {
            Assert.True(pair.Controller.Success, pair.Controller.ErrorMessage);
            Assert.True(pair.Host.Success, pair.Host.ErrorMessage);
            Assert.True(pair.Host.ViewOnly);
            Assert.True(pair.Controller.ViewOnly);
            Assert.NotNull(capturedContext);
            Assert.True(capturedContext!.ViewOnly);
        }
        finally
        {
            await CleanupAsync(pair);
        }
    }

    [Fact]
    public async Task UnattendedViewOnlySession_IsAcceptedWithoutPrompt()
    {
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, "view-only-password");
        var approvalCalled = false;
        var pair = await RunAsync(
            new HostAuthOptions { AllowUnattended = true, UnattendedVerifier = verifier },
            controllerSecret: "view-only-password",
            authMode: ControlTypes.AuthPassword,
            approve: (_, _) =>
            {
                approvalCalled = true;
                return Task.FromResult(true);
            },
            viewOnly: true);

        try
        {
            Assert.True(pair.Controller.Success, pair.Controller.ErrorMessage);
            Assert.True(pair.Host.Success, pair.Host.ErrorMessage);
            Assert.True(pair.Host.ViewOnly);
            Assert.True(pair.Controller.ViewOnly);
            Assert.True(pair.Host.IsUnattended);
            Assert.False(approvalCalled);
        }
        finally
        {
            await CleanupAsync(pair);
        }
    }

    [Fact]
    public async Task AttendedSession_WhenHostDenies_ControllerReceivesRejected()
    {
        var approvalCount = 0;
        var pair = await RunAsync(
            new HostAuthOptions { AllowAttended = true, OneTimeCodeProvider = () => Otp },
            controllerSecret: Otp,
            approve: (_, _) =>
            {
                approvalCount++;
                return Task.FromResult(false);
            });

        await CleanupAsync(pair);

        Assert.Equal(1, approvalCount);
        Assert.False(pair.Controller.Success);
        Assert.False(pair.Host.Success);
        Assert.Equal(HandshakeErrors.Rejected, pair.Controller.ErrorCode);
        Assert.Equal(HandshakeErrors.Rejected, pair.Host.ErrorCode);
        Assert.Null(pair.Controller.Session);
        Assert.Null(pair.Host.Session);
    }

    [Fact]
    public async Task UnattendedSession_WithStoredVerifier_IsAcceptedWithoutPrompt()
    {
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, "correct horse battery staple");
        var approvalCalled = false;
        var pair = await RunAsync(
            new HostAuthOptions { AllowUnattended = true, UnattendedVerifier = verifier },
            controllerSecret: "correct horse battery staple",
            authMode: ControlTypes.AuthPassword,
            approve: (_, _) =>
            {
                approvalCalled = true;
                return Task.FromResult(true);
            });

        try
        {
            Assert.True(pair.Controller.Success, pair.Controller.ErrorMessage);
            Assert.True(pair.Host.Success, pair.Host.ErrorMessage);
            Assert.True(pair.Host.IsUnattended);
            Assert.Equal(ControlTypes.AuthPassword, pair.Host.AuthMode);
            Assert.False(approvalCalled);

            var controller = pair.Controller.Session!;
            var host = pair.Host.Session!;
            await controller.SendControlAsync(new ControlMessage { Type = ControlTypes.Ping, Id = 5, TimestampMs = 123 });
            var ping = Assert.IsType<SessionPacket.Control>(await host.ReceiveAsync());
            Assert.Equal(5, ping.Message.Id);
        }
        finally
        {
            await CleanupAsync(pair);
        }
    }

    [Fact]
    public async Task UnattendedSession_WhenDisabled_IsRejected()
    {
        var pair = await RunAsync(
            new HostAuthOptions { AllowAttended = true, OneTimeCodeProvider = () => Otp, AllowUnattended = false },
            controllerSecret: "some-password",
            authMode: ControlTypes.AuthPassword);

        await CleanupAsync(pair);

        Assert.False(pair.Controller.Success);
        Assert.False(pair.Host.Success);
        Assert.Equal(HandshakeErrors.UnattendedDisabled, pair.Controller.ErrorCode);
        Assert.Equal(HandshakeErrors.UnattendedDisabled, pair.Host.ErrorCode);
    }

    [Fact]
    public async Task UnattendedSession_WithWrongPassword_IsRejected()
    {
        var verifier = Srp.CreateVerifier(Srp.DefaultIdentity, "the-real-password");
        var pair = await RunAsync(
            new HostAuthOptions { AllowUnattended = true, UnattendedVerifier = verifier },
            controllerSecret: "the-wrong-password",
            authMode: ControlTypes.AuthPassword);

        await CleanupAsync(pair);

        Assert.False(pair.Controller.Success);
        Assert.False(pair.Host.Success);
        Assert.Equal(HandshakeErrors.AuthFailed, pair.Controller.ErrorCode);
    }

    [Fact]
    public async Task AttendedSession_WhenAttendedDisabled_IsRejected()
    {
        var pair = await RunAsync(
            new HostAuthOptions { AllowAttended = false, OneTimeCodeProvider = () => Otp },
            controllerSecret: Otp);

        await CleanupAsync(pair);

        Assert.False(pair.Controller.Success);
        Assert.Equal(HandshakeErrors.ConnectionsDisabled, pair.Controller.ErrorCode);
        Assert.Equal(HandshakeErrors.ConnectionsDisabled, pair.Host.ErrorCode);
    }

    [Fact]
    public async Task EmptyControllerSecret_IsRejectedWithoutConnecting()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var clientTransport = await TcpTransport.ConnectAsync("127.0.0.1", port);
        var accepted = await listener.AcceptTcpClientAsync();
        listener.Stop();
        var serverTransport = TcpTransport.FromConnectedClient(accepted);

        try
        {
            var result = await SessionHandshake.ConnectAsControllerAsync(clientTransport, "   ", ControlTypes.AuthCode, "Test");
            Assert.False(result.Success);
            Assert.Equal(HandshakeErrors.MissingCredentials, result.ErrorCode);
        }
        finally
        {
            await clientTransport.DisposeAsync();
            await serverTransport.DisposeAsync();
        }
    }

    private static async Task CleanupAsync(HandshakePair pair)
    {
        if (pair.Controller.Session is not null) await pair.Controller.Session.DisposeAsync();
        if (pair.Host.Session is not null) await pair.Host.Session.DisposeAsync();
        await pair.ClientTransport.DisposeAsync();
        await pair.ServerTransport.DisposeAsync();
    }
}
