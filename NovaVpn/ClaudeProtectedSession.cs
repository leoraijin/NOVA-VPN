using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

// Owned by VpnOnlyProtection. All methods run under its service state lock.
internal sealed class ClaudeProtectedSession : IDisposable
{
    private readonly GuardOwnerPolicy owner;
    private readonly GuardFileRecoveryJournal journal;
    private readonly TrafficGuardNativeStore.VpnOnlyWfp filters;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly ClaudeExitPolicy exits;

    private GuardServiceConnection connection;
    private RoutingSettings dns;
    private Guid selectedProfile;
    private bool useV4, useV6;
    private TimeSpan retryAt, checkAt;
    private ClaudeProxySession proxy;
    private ClaudeConnectProxy relay;
    private Task<ClaudeExitPin> probe;
    private long revision;
    private CancellationTokenSource probeCancellation;
    private ClaudeExitPin confirmation;
    private bool applied, disposed;

    internal ClaudeProtectedSession(GuardOwnerPolicy owner, GuardFileRecoveryJournal journal,
        TrafficGuardNativeStore.VpnOnlyWfp filters)
    {
        this.owner = owner;
        this.journal = journal;
        this.filters = filters;
        var history = journal.ReadClaudeExits(owner);
        exits = new ClaudeExitPolicy(() => clock.Elapsed, history.Count != 0 ? history[0] : null, history);
    }

    internal ClaudeExitStatus ExitStatus => exits.Status;
    internal ClaudeExitPin Approved => exits.Approved;
    internal ClaudeExitPin Observed => exits.Observed;
    internal IReadOnlyList<ClaudeExitPin> History => exits.PreviousInApprovedCountry();
    internal DateTime? LastCheckedUtc { get; private set; }
    internal bool WantsConnection => connection != null;
    internal bool TrafficAuthorized => applied && relay?.IsAuthorized == true && exits.Status == ClaudeExitStatus.Verified;
    internal int ProxyPort => TrafficAuthorized ? relay.Port : 0;

    internal void Select(Guid profileId, GuardServiceConnection candidate, RoutingSettings settings, bool ipv4, bool ipv6,
        bool applicationsChanged)
    {
        if (profileId == Guid.Empty || candidate == null || !ipv4 && !ipv6)
            throw new ArgumentException("Выберите сервер и хотя бы одно семейство IP.");
        if (settings == null) throw new ArgumentNullException(nameof(settings));
        candidate.RenderVpnOnlyTunnel(49151, "validation", "validation", Guid.NewGuid(), "validation", settings, false);

        StopCore();
        if (applicationsChanged) CloseListener();
        selectedProfile = profileId;
        exits.Select(profileId);
        connection = candidate;
        dns = settings;
        useV4 = ipv4;
        useV6 = ipv6;
        retryAt = clock.Elapsed;
    }

    internal void Confirm(ClaudeExitPin shown)
    {
        if (shown == null || !shown.Equals(exits.Observed) || exits.Status == ClaudeExitStatus.Verified)
            throw new InvalidOperationException("Адрес изменился. Проверьте текущий IP и повторите подтверждение.");
        CancelProbe();
        // Clear admission while rechecking the exact address from the dialog.
        exits.Invalidate();
        RevokeTraffic();
        confirmation = shown;
        checkAt = clock.Elapsed;
    }

    internal void Disconnect()
    {
        connection = null;
        dns = null;
        selectedProfile = Guid.Empty;
        StopCore();
        CloseListener();
        exits.Disable();
    }

    internal void NetworkChanged()
    {
        StopCore();
        retryAt = clock.Elapsed;
    }

    internal void Update(VpnOnlyAppPolicy policy, CancellationToken stopping)
    {
        if (disposed || connection == null) return;
        try
        {
            if (proxy == null)
            {
                if (clock.Elapsed < retryAt) return;
                if (!filters.Verify(policy)) throw new IOException("Запрет прямого выхода не подтверждён.");
                if (relay?.IsListening != true)
                {
                    CloseListener();
                    relay = new ClaudeConnectProxy(policy);
                }
                proxy = ClaudeProxySession.Start(owner, connection, dns);
                checkAt = clock.Elapsed;
                retryAt = clock.Elapsed + TimeSpan.FromSeconds(8);
            }

            proxy.DemandLive();
            if (!relay.IsListening) throw new IOException("Локальный прокси Claude недоступен.");
            if (applied && !filters.Verify(policy))
                throw new IOException("Правила режима Claude изменились.");

            if (probe == null && clock.Elapsed >= checkAt)
            {
                revision = exits.BeginProbe();
                probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                probe = proxy.InspectExitAsync(selectedProfile, useV4, useV6, probeCancellation.Token);
            }
            if (probe == null || !probe.IsCompleted) return;

            ClaudeExitPin measured = probe.GetAwaiter().GetResult();
            probe = null;
            probeCancellation.Dispose();
            probeCancellation = null;
            if (!exits.FinishProbe(revision, measured))
                throw new IOException("Устаревший результат проверки режима Claude.");

            LastCheckedUtc = DateTime.UtcNow;
            var approvedByUser = confirmation;
            confirmation = null;
            if (approvedByUser != null)
                exits.Confirm(revision, approvedByUser, (pin, history) => journal.WriteClaudeExits(owner, pin, history));

            checkAt = clock.Elapsed + ClaudeExitPolicy.CheckInterval;
            if (exits.Status == ClaudeExitStatus.Verified)
            {
                if (!applied)
                {
                    filters.AllowClaudeProxy(policy, relay.Port, () => relay.IsListening);
                    applied = true;
                }
                relay.Authorize(proxy, exits.Approved, exits.LeaseRemaining);
            }
            else RevokeTraffic();
        }
        catch (Exception error) when (IsOperational(error))
        {
            StopCore();
            retryAt = clock.Elapsed + TimeSpan.FromSeconds(8);
            throw;
        }
    }

    internal void StopCore()
    {
        confirmation = null;
        exits.Invalidate();
        CancelProbe();
        try { RevokeTraffic(); }
        finally
        {
            try { proxy?.Dispose(); }
            finally { proxy = null; }
        }
    }

    private void CloseListener()
    {
        relay?.Dispose();
        relay = null;
    }

    private void RevokeTraffic()
    {
        relay?.Revoke();
        if (!applied) return;
        filters.RevokePermits();
        applied = false;
    }

    private void CancelProbe()
    {
        probeCancellation?.Cancel();
        if (probe != null)
            _ = probe.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        probe = null;
        probeCancellation?.Dispose();
        probeCancellation = null;
    }

    private static bool IsOperational(Exception error) => error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
        error is InvalidOperationException || error is System.ComponentModel.Win32Exception || error is ArgumentException ||
        error is FormatException || error is NotSupportedException || error is OperationCanceledException ||
        error is System.Net.NetworkInformation.NetworkInformationException || error is System.Net.Sockets.SocketException ||
        error is System.Security.Authentication.AuthenticationException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { StopCore(); }
        finally { CloseListener(); }
    }
}
