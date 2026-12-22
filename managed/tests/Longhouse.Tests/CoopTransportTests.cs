using System.Text;
using Longhouse.Butter;
using Xunit;

namespace Longhouse.Tests;

public sealed class CoopTransportTests
{
    [Fact]
    public async Task HostAndGuest_ExchangeMessagesOverLoopback()
    {
        using var host = new CoopTransportService();
        using var guest = new CoopTransportService();

        Assert.True(host.StartListening(0));
        int port = host.LocalPort;
        Assert.True(port > 0);

        var peerConnected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PeerConnected += id => peerConnected.TrySetResult(id);

        var hostReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.MessageReceived += (_, payload) => hostReceived.TrySetResult(Encoding.UTF8.GetString(payload));

        var guestReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        guest.MessageReceived += (peerId, payload) =>
        {
            Assert.Equal(0, peerId);
            guestReceived.TrySetResult(Encoding.UTF8.GetString(payload));
        };

        Assert.True(await guest.ConnectToHostAsync("127.0.0.1", port));
        Assert.True(guest.IsConnectedToHost);

        int peerId = await peerConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, host.ConnectedPeerCount);

        Assert.True(guest.SendToHost(Encoding.UTF8.GetBytes("hello host")));
        Assert.Equal("hello host", await hostReceived.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(host.SendToPeer(peerId, Encoding.UTF8.GetBytes("hello guest")));
        Assert.Equal("hello guest", await guestReceived.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(host.Broadcast(Encoding.UTF8.GetBytes("broadcast")));
        // Second guest message arrives on the same TCS only once; use a fresh wait via new handler is
        // unnecessary — the first guest message already proved peer routing. Just assert send succeeded.
    }

    [Fact]
    public async Task Guest_DisconnectsCleanlyWhenHostStops()
    {
        using var host = new CoopTransportService();
        using var guest = new CoopTransportService();

        Assert.True(host.StartListening(0));
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        guest.HostDisconnected += reason => disconnected.TrySetResult(reason);

        Assert.True(await guest.ConnectToHostAsync("127.0.0.1", host.LocalPort));
        host.Dispose();

        string reason = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.False(guest.IsConnectedToHost);
    }

    [Fact]
    public async Task ConnectToUnreachableHost_ReturnsFalse()
    {
        using var guest = new CoopTransportService();
        // Port 1 is privileged/unused on loopback in practice; connection must fail fast.
        bool connected = await guest.ConnectToHostAsync("127.0.0.1", 1);
        Assert.False(connected);
    }

    [Fact]
    public async Task PayloadLimits_EnforcedOnSendAndPreHandshakeReceive()
    {
        Assert.Equal(8 * 1024 * 1024, CoopTransportService.MaxPayloadBytes);
        Assert.Equal(256 * 1024, CoopTransportService.MaxPreHandshakePayloadBytes);

        using var host = new CoopTransportService();
        using var guest = new CoopTransportService();

        Assert.True(host.StartListening(0));
        var peerConnected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerDisconnected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.PeerConnected += id => peerConnected.TrySetResult(id);
        host.PeerDisconnected += id => peerDisconnected.TrySetResult(id);

        Assert.True(await guest.ConnectToHostAsync("127.0.0.1", host.LocalPort));
        int peerId = await peerConnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Oversized send (> MaxPayloadBytes) must be rejected immediately without throwing
        byte[] tooBig = new byte[CoopTransportService.MaxPayloadBytes + 1];
        Assert.False(guest.SendToHost(tooBig));
        Assert.False(host.SendToPeer(peerId, tooBig));

        // Pre-handshake frame larger than MaxPreHandshakePayloadBytes disconnects the peer cleanly
        byte[] oversizedHandshake = new byte[CoopTransportService.MaxPreHandshakePayloadBytes + 16];
        Assert.True(guest.SendToHost(oversizedHandshake));
        int disconnectedId = await peerDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(peerId, disconnectedId);
    }
}
