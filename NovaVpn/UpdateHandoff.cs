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

    // A connection wins during confirmation/download, even if it also stops before completion.
    internal async Task<bool> InstallAsync(Func<bool> idle, Func<bool> confirm,
        Func<Task<bool>> verifyProtection, Func<Task> download, Func<bool> launch, Action shutdown)
    {
        long ticket;
        lock (sync)
        {
            if (reserved || transitions != 0) return false;
            ticket = revision;
        }
        if (!idle() || !confirm() || !idle() || !await verifyProtection() || !idle()) return false;
        lock (sync) if (reserved || revision != ticket) return false;
        await download();
        if (!idle() || !await verifyProtection()) return false;
        lock (sync)
        {
            if (reserved || revision != ticket || transitions != 0) return false;
            reserved = true;
        }
        bool started = false;
        try
        {
            if (!idle() || !launch()) return false;
            started = true;
            shutdown();
            return true;
        }
        finally
        {
            // Once launched, block reentrant starts through the deferred WPF shutdown.
            if (!started) lock (sync) reserved = false;
        }
    }
}
