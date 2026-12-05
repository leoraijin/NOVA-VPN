using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

// A private, service-owned VPN exit. It creates no TUN and changes no OS routes.
internal sealed class ClaudeProxySession : IDisposable
{
    private readonly GuardOwnerPolicy owner;
    private readonly GuardServiceProxyConfiguration configuration;
    private readonly GuardOwnedCoreSession core;

    private ClaudeProxySession(GuardOwnerPolicy owner, GuardServiceProxyConfiguration configuration, GuardOwnedCoreSession core)
    {
        this.owner = owner;
        this.configuration = configuration;
        this.core = core;
    }

    internal static ClaudeProxySession Start(GuardOwnerPolicy owner, GuardServiceConnection connection, RoutingSettings dns)
    {
        var configuration = GuardServiceProxyConfiguration.CreateClaudeProxy(owner, connection, dns);
        GuardOwnedCoreSession core = null;
        try
        {
            core = GuardOwnedCoreSession.PrepareGenerated(configuration, owner);
            core.Resume();
            return new ClaudeProxySession(owner, configuration, core);
        }
        catch
        {
            try { core?.Dispose(); }
            finally { configuration.Dispose(); }
            throw;
        }
    }

    internal Task<uint> Completion => core.Completion;

    internal void DemandLive()
    {
        if (Completion.IsCompleted) throw new IOException("Ядро режима Claude завершилось.");
        configuration.DemandCurrent(owner);
    }

    internal Task<ClaudeExitPin> InspectExitAsync(Guid profileId, bool ipv4, bool ipv6, CancellationToken token) =>
        ClaudeExitProbe.MeasureAsync(profileId, ipv4, ipv6, ConnectAsync, token);

    private Task<Socket> ConnectAsync(IPAddress destination, int port, CancellationToken token) =>
        ConnectViaCoreAsync(destination, port, token);

    internal async Task<Socket> ConnectAsync(string host, int port, ClaudeExitPin pin, CancellationToken token)
    {
        if (!IPAddress.TryParse(host, out var address))
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                var family = pin.IPv4 != null ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
                try
                {
                    address = await ClaudeFakeIp.QueryAddressAsync(host, family, ConnectAsync, deadline.Token).ConfigureAwait(false);
                }
                catch (InvalidDataException) when (pin.IPv4 != null && pin.IPv6 != null)
                {
                    address = await ClaudeFakeIp.QueryAddressAsync(host, AddressFamily.InterNetworkV6,
                        ConnectAsync, deadline.Token).ConfigureAwait(false);
                }
            }
        }
        if (!pin.Allows(address.AddressFamily) || !ClaudeExitAddress.IsPublic(address))
            throw new IOException("Назначение не соответствует проверенному выходу.");
        return await ConnectViaCoreAsync(address, port, token).ConfigureAwait(false);
    }

    private async Task<Socket> ConnectViaCoreAsync(IPAddress destination, int port, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DemandLive();
        var identity = core.Inspect();
        var proxy = new ApplicationBandwidthSocksCore(checked((int)identity.ProcessId), identity.CreationFileTime,
            new ApplicationBandwidthIdentity(identity.UserSid, identity.Image), configuration.ProxyUser,
            configuration.ProxyPassword, destination.ToString(), port);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using (token.Register(socket.Dispose))
            {
                await Task.Factory.FromAsync(socket.BeginConnect, socket.EndConnect,
                    new IPEndPoint(IPAddress.Loopback, configuration.LoopbackPort), null).ConfigureAwait(false);
                await proxy.PrepareAsync(socket, token).ConfigureAwait(false);
                DemandLive();
                token.ThrowIfCancellationRequested();
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try { core.Dispose(); }
        finally { configuration.Dispose(); }
    }
}
