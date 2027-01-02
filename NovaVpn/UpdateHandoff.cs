using System;
using System.Threading;
using System.Threading.Tasks;

namespace NovaVpn;

// No lock is held across a dialog, I/O, process launch or application shutdown.
internal sealed class UpdateHandoff
{
    private readonly object sync = new object();
    private long revision;
    private int transitions;
    private bool reserved;

    internal bool Reserved { get { lock (sync) return reserved; } }

    internal IDisposable TryBeginTransition()
    {
        lock (sync)
        {
            if (reserved) return null;
            transitions++;
            revision++;
            return new Transition(this);
        }
    }

    private sealed class Transition : IDisposable
    {
        private UpdateHandoff owner;
        internal Transition(UpdateHandoff owner) { this.owner = owner; }
        public void Dispose()
        {
            var gate = Interlocked.Exchange(ref owner, null);
            if (gate != null) lock (gate.sync) gate.transitions--;
        }
    }

    internal static bool IsIdle(CoreStatus status, bool requested, bool reconnectPending,
        bool operationBusy, bool otherModesIdle)
        => status == CoreStatus.Disconnected && !requested && !reconnectPending &&
           !operationBusy && otherModesIdle;

    internal static bool AllowsInstallation(bool manualRequired, bool openVpnStopUnconfirmed)
        => !manualRequired && !openVpnStopUnconfirmed;

    internal enum Notice { Waiting, Unknown, Exited }
    internal interface IInstaller : IDisposable
    {
        bool ExitConfirmed { get; }
    }

    // Only an exception before the shell returns, e.g. declined UAC, proves a failed launch.
    // A null process from the shell is ambiguous. Never free either gate on that evidence.
    internal async Task<bool> InstallAsync(Func<bool> idle, Func<bool> confirm,
        Func<Task> download, SemaphoreSlim traffic, Func<IInstaller> launch, Action shutdown,
        Action<Notice> notify, Func<Task> nextObservation)
    {
        long ticket;
        lock (sync)
        {
            if (reserved || transitions != 0) return false;
            ticket = revision;
        }
        if (!idle() || !confirm() || !idle()) return false;
        lock (sync) if (reserved || revision != ticket) return false;
        await download();
        lock (sync)
        {
            if (reserved || revision != ticket || transitions != 0) return false;
            reserved = true;
        }

        bool acquired = false, mayRelease = true;
        IInstaller installer = null;
        void Report(Notice message)
        {
            try { notify(message); }
            catch (Exception) { } // A failed notification cannot change ownership.
        }
        try
        {
            if (!idle() || !traffic.Wait(0)) return false;
            acquired = true;
            installer = launch();
            mayRelease = false;
            if (installer == null) { Report(Notice.Unknown); return true; }

            Notice? last = null;
            try { shutdown(); }
            catch (Exception) { Report(Notice.Waiting); last = Notice.Waiting; }

            // WPF normally terminates before this continuation. If it stays open, observe
            // the original handle only. No timeout or PID lookup can establish exit.
            while (true)
            {
                await nextObservation();
                Notice current = Notice.Waiting;
                try
                {
                    if (installer.ExitConfirmed) { mayRelease = true; break; }
                }
                catch (Exception) { current = Notice.Unknown; }
                if (last != current) Report(current);
                last = current;
            }
        }
        finally
        {
            if (mayRelease)
            {
                if (acquired) traffic.Release();
                lock (sync) reserved = false;
                try { installer?.Dispose(); } catch (Exception) { }
            }
        }
        Report(Notice.Exited);
        return true;
    }
}
