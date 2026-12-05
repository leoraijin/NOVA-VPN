using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

internal enum VpnOnlyStatus : byte
{
    Disabled,
    Waiting,
    Protected,
    Unverified
}

internal sealed class VpnOnlySnapshot
{
    internal VpnOnlyStatus Status { get; }
    internal string Reason { get; }
    internal IReadOnlyList<string> Applications { get; }
    internal int Outage { get; }
    internal bool WantsConnection { get; }

    internal VpnOnlySnapshot(VpnOnlyStatus status, string reason, IReadOnlyList<string> applications, int outage, bool wantsConnection)
    {
        Status = status;
        Reason = reason;
        Applications = applications;
        Outage = outage;
        WantsConnection = wantsConnection;
    }
}

internal sealed partial class VpnOnlyProtection : IDisposable
{
    private readonly object sync = new object();
    private readonly GuardOwnerPolicy owner;
    private readonly GuardFileRecoveryJournal journal;
    private readonly TrafficGuardNativeStore.VpnOnlyWfp filters;
    private readonly CancellationTokenSource stopping;
    private readonly Task watcher;
    private readonly Func<bool> legacyGuardDisabled;

    private VpnOnlyIntent intent;
    private VpnOnlyAppPolicy policy;
    private GuardServiceConnection desiredConnection;
    private RoutingSettings desiredDns;
    private VpnOnlyTunnelSession session;
    private CancellationTokenSource probeCancellation;
    private Task<bool> healthProbe;
    private DateTime phaseDeadline, retryAfter, nextHealthProbe;
    private VpnOnlyStatus status;
    private string reason = "";
    private int outage, failedChecks;
    private bool disposed;

    internal VpnOnlyProtection(GuardOwnerPolicy owner, GuardFileRecoveryJournal journal,
        Func<bool> legacyGuardDisabled, CancellationToken serviceToken)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
        this.legacyGuardDisabled = legacyGuardDisabled ?? throw new ArgumentNullException(nameof(legacyGuardDisabled));
        filters = TrafficGuardNativeStore.VpnOnlyWfp.ForService();
        try
        {
            Restore();
            stopping = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
            watcher = GuardConnectionWatchdog.RunAsync(Update, TimeSpan.FromSeconds(2), stopping.Token);
        }
        catch
        {
            filters.Dispose();
            stopping?.Dispose();
            throw;
        }
    }

    internal VpnOnlySnapshot Snapshot(bool showClaude = false)
    {
        lock (sync)
        {
            DemandOpen();
            if (intent?.IsClaude == true && !showClaude)
                return new VpnOnlySnapshot(VpnOnlyStatus.Disabled, "", Array.Empty<string>(), 0, false);
            return new VpnOnlySnapshot(status, reason, intent?.Applications, outage,
                desiredConnection != null || claudeSession?.WantsConnection == true);
        }
    }

    internal void SelectApplications(IEnumerable<string> paths)
    {
        lock (sync)
        {
            DemandOpen();
            DemandOrdinaryMode();
            var selection = VpnOnlyAppPolicy.NormalizeApplications(paths);
            if (status == VpnOnlyStatus.Disabled)
            {
                Save(VpnOnlyPhase.Disabled, selection);
                return;
            }
            if (selection.Length == 0)
                throw new InvalidOperationException("Чтобы снять защиту со всех программ, выключите её.");
            Apply(selection);
        }
    }

    internal void Enable()
    {
        lock (sync)
        {
            DemandOpen();
            DemandOrdinaryMode();
            if (intent == null) throw new InvalidOperationException("Сначала выберите приложения.");
            Apply(intent.Applications);
        }
    }

    internal void Connect(GuardServiceConnection connection, RoutingSettings dnsSettings)
    {
        lock (sync)
        {
            DemandOpen();
            DemandOrdinaryMode();
            if (intent?.Phase != VpnOnlyPhase.Armed || policy == null || !legacyGuardDisabled())
                throw new InvalidOperationException("Сначала включите защиту приложений.");
            if (dnsSettings == null) throw new ArgumentNullException(nameof(dnsSettings));
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            // Check the typed settings before touching the current session.
            var dns = new RoutingSettings { DnsMode = dnsSettings.DnsMode, DnsProvider = dnsSettings.DnsProvider,
                CustomDnsEndpoint = dnsSettings.CustomDnsEndpoint };
            connection.RenderVpnOnlyTunnel(49151, "validation", "validation", Guid.NewGuid(), "validation", dns);
            StopSession();
            desiredConnection = connection;
            desiredDns = dns;
            retryAfter = DateTime.MinValue;
            ReportWaiting("Запускаем VPN.");
        }
    }

    internal void Disconnect()
    {
        lock (sync)
        {
            DemandOpen();
            DemandOrdinaryMode();
            ForgetConnection();
            StopSession();
            if (policy != null) ReportWaiting("VPN отключён.");
        }
    }

    internal void Disable(bool fromClaude = false)
    {
        lock (sync)
        {
            DemandOpen();
            if (!fromClaude) DemandOrdinaryMode();
            else if (intent?.IsClaude != true) throw new InvalidOperationException("Режим Claude выключен.");
            ForgetConnection();
            StopSession();
            var applications = (IEnumerable<string>)intent?.Applications ?? Array.Empty<string>();
            if (intent != null && intent.Applications.Count != 0)
                Save(VpnOnlyPhase.Disabling, applications);
            SetUnverified("Проверяем снятие защиты приложений.");
            filters.Remove();
            StopClaudeNetworkObserver();
            claudeSession?.Dispose();
            claudeSession = null;
            Save(VpnOnlyPhase.Disabled, applications, clearClaude: true);
            policy = null;
            status = VpnOnlyStatus.Disabled;
            reason = "";
        }
    }

    private void Apply(IReadOnlyCollection<string> apps, bool selectClaude = false)
    {
        if (!legacyGuardDisabled()) throw new InvalidOperationException("Выключите общесистемную защиту перед включением защиты приложений.");
        var next = new VpnOnlyAppPolicy(owner.OwnerSid, apps);
        StopSession();
        Save(VpnOnlyPhase.Applying, next.Applications, selectClaude);
        policy = next;
        SetUnverified("Проверяем правила брандмауэра Windows.");
        filters.SetDenials(next);
        Save(VpnOnlyPhase.Armed, next.Applications);
        status = VpnOnlyStatus.Waiting;
        reason = desiredConnection == null ? "VPN отключён." : "Восстанавливаем VPN.";
        retryAfter = DateTime.MinValue;
    }

    private void Restore()
    {
        try
        {
            var saved = journal.ReadVpnOnly();
            if (saved != null && !saved.BelongsTo(owner))
                throw new UnauthorizedAccessException("Application protection belongs to a different installation.");
            intent = saved;
            if (intent?.Phase == VpnOnlyPhase.Disabling)
            {
                Disable(intent.IsClaude);
                return;
            }
            if (intent == null || intent.Phase == VpnOnlyPhase.Disabled)
            {
                if (filters.HasFilters()) SetUnverified("В Windows остались правила NOVA. Выключите защиту, чтобы снять их.");
                return;
            }
            policy = new VpnOnlyAppPolicy(owner.OwnerSid, intent.Applications);
            if (intent.Phase == VpnOnlyPhase.Applying)
            {
                Apply(intent.Applications);
                return;
            }
            ReportWaiting("VPN отключён.");
        }
        catch (Exception error) when (Operational(error))
        {
            SetUnverified("Не удалось восстановить состояние защиты приложений.");
        }
    }

    private void Update()
    {
        lock (sync)
        {
            if (disposed || intent?.Phase != VpnOnlyPhase.Armed || policy == null) return;
            if (intent.IsClaude)
            {
                UpdateClaude();
                return;
            }
            try
            {
                if (!legacyGuardDisabled())
                    throw new IOException("Обнаружена общесистемная защита.");
                if (session == null)
                {
                    if (desiredConnection != null && DateTime.UtcNow >= retryAfter)
                    {
                        ReportWaiting("Запускаем VPN.");
                        if (status != VpnOnlyStatus.Waiting) return;
                        session = VpnOnlyTunnelSession.Start(owner, desiredConnection, desiredDns, filters, policy, false);
                        phaseDeadline = DateTime.UtcNow.AddSeconds(25);
                    }
                    else if (status == VpnOnlyStatus.Unverified) ReportWaiting("VPN отключён.");
                    return;
                }

                if (session.IsProbe) session.DemandLive();
                else if (!session.TryAttest())
                {
                    if (DateTime.UtcNow >= phaseDeadline) throw new IOException("Адаптер NOVA не подтвердился.");
                    return;
                }
                if (status == VpnOnlyStatus.Protected && !filters.Verify(policy))
                    throw new IOException("Правила брандмауэра изменились.");

                if (healthProbe == null && DateTime.UtcNow >= nextHealthProbe)
                {
                    probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                    healthProbe = session.CheckHttpsAsync(probeCancellation.Token);
                }

                if (healthProbe == null || !healthProbe.IsCompleted) return;
                bool success = healthProbe.GetAwaiter().GetResult();
                healthProbe = null;
                probeCancellation.Dispose();
                probeCancellation = null;

                if (!success)
                {
                    if (status != VpnOnlyStatus.Protected || ++failedChecks >= 2)
                        throw new IOException("Проверка HTTPS через VPN не прошла.");
                    nextHealthProbe = DateTime.UtcNow.AddSeconds(3);
                    return;
                }

                if (session.IsProbe)
                {
                    // A failed probe must leave the ordinary network usable.
                    StopSession();
                    session = VpnOnlyTunnelSession.Start(owner, desiredConnection, desiredDns, filters, policy, true);
                    phaseDeadline = DateTime.UtcNow.AddSeconds(25);
                    return;
                }

                failedChecks = 0;
                nextHealthProbe = DateTime.UtcNow.AddSeconds(25);
                if (status != VpnOnlyStatus.Protected)
                {
                    session.Grant(filters, policy);
                    status = VpnOnlyStatus.Protected;
                    reason = "";
                }
            }
            catch (Exception error) when (Operational(error))
            {
                if (status == VpnOnlyStatus.Protected) outage++;
                try
                {
                    StopSession();
                    string failure = error is TunnelLeaseBusyException ? "Другая VPN-сессия ещё активна." :
                        error is UnauthorizedAccessException ? "Адаптер NOVA не прошёл проверку." :
                        error is IOException && error.Message.StartsWith("Проверка HTTPS", StringComparison.Ordinal)
                            ? "Сервер не прошёл проверку HTTPS." : "Маршрут или ядро VPN недоступны.";
                    ReportWaiting(failure + " Повторяем подключение.");
                }
                catch (Exception cleanup) when (Operational(cleanup))
                {
                    SetUnverified("Не удалось подтвердить защиту после обрыва.");
                }
                retryAfter = DateTime.UtcNow.AddSeconds(8);
            }
        }
    }

    private static bool Operational(Exception error) =>
        error is IOException || error is UnauthorizedAccessException || error is InvalidOperationException ||
        error is System.ComponentModel.Win32Exception || error is FormatException || error is ArgumentException ||
        error is NotSupportedException || error is OperationCanceledException ||
        error is System.Net.NetworkInformation.NetworkInformationException || error is System.Net.Sockets.SocketException;

    private void ReportWaiting(string explanation)
    {
        if (policy == null || !filters.Verify(policy))
        {
            SetUnverified("Не удалось подтвердить блокировку прямого выхода.");
            return;
        }
        status = VpnOnlyStatus.Waiting;
        reason = explanation;
    }

    private void SetUnverified(string explanation)
    {
        status = VpnOnlyStatus.Unverified;
        reason = explanation;
    }

    private void Save(VpnOnlyPhase phase, IEnumerable<string> apps, bool selectClaude = false, bool clearClaude = false)
    {
        var next = new VpnOnlyIntent(owner, phase, apps, !clearClaude && (selectClaude || intent?.IsClaude == true));
        journal.WriteVpnOnly(next);
        intent = next;
    }

    private void StopSession()
    {
        if (status == VpnOnlyStatus.Protected) SetUnverified("Проверяем состояние защиты.");
        probeCancellation?.Cancel();
        if (healthProbe != null)
        {
            // Observe an abandoned probe without blocking a control or WFP
            // transaction. It uses local credentials unique to the old core.
            _ = healthProbe.ContinueWith(completed => { _ = completed.Exception; },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        healthProbe = null;
        probeCancellation?.Dispose();
        probeCancellation = null;
        nextHealthProbe = DateTime.MinValue;
        failedChecks = 0;
        try { filters.RevokePermits(); }
        finally
        {
            try { claudeSession?.StopCore(); }
            finally
            {
                try { session?.Dispose(); }
                finally { session = null; }
            }
        }
    }

    private void ForgetConnection()
    {
        desiredConnection = null;
        desiredDns = null;
    }

    private void DemandOpen()
    {
        if (disposed) throw new ObjectDisposedException(nameof(VpnOnlyProtection));
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            StopClaudeNetworkObserver();
            stopping.Cancel();
        }
        try { watcher.GetAwaiter().GetResult(); }
        finally
        {
            try { lock (sync) StopSession(); }
            finally
            {
                try { filters.Dispose(); }
                finally { stopping.Dispose(); }
            }
        }
    }
}
