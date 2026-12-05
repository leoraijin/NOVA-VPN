using System;
using System.IO;
using System.Security.Principal;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;
using NovaVpn;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal static class GuardRecoveryEntry
{
    public static int Main(string[] args)
    {
#if NOVA_VPN_ONLY_BETA
        if (args.Length == 1 && args[0] == "--clear-vpn-only-for-uninstall")
            return ClearVpnOnlyForUninstall();
#endif
        if (args.Length != 1 || args[0] != "--unlock-nova-guard")
        {
            Console.Error.WriteLine("NOVA Guard Recovery --unlock-nova-guard");
            return 64;
        }
        try
        {
            TrafficGuardServiceIdentity.DemandRecoveryProcess();
            TrafficGuardServiceIdentity.StopMainServiceForRecovery();
            string directory = TrafficGuardServiceIdentity.PrepareRecoveryJournalDirectory();
            // Same exclusive lease as the service, held until the final Disabled
            // record is durable. A racing service restart cannot restore intent.
            using (var journal = OpenJournal(directory))
            using (var store = TrafficGuardNativeStore.OpenForRecovery())
            {
                var controller = new GuardRecoveryController(journal, store);
                controller.PrepareAdministrativeDisable();
                string owner = controller.OwnerSid;
                try { var installed = TrafficGuardServiceIdentity.ReadOwnerPolicyForRecovery(directory); if (installed != null) owner = installed.OwnerSid; }
                // Policy ownership is metadata for the final Disabled record,
                // not authority for an elevated administrative unlock. A damaged
                // owner file must not prevent removal of NOVA's own filters.
                catch (Exception error) when (error is FormatException || error is IOException || error is UnauthorizedAccessException) { }
                if (owner == null) { using (var identity = WindowsIdentity.GetCurrent()) owner = identity.User.Value; }
                controller.Disable(owner);
                store.RemoveVpnOnlyFilters();
                journal.ClearVpnOnlyAfterRecovery();
                if (controller.Status != GuardRecoveryStatus.Disabled || store.Snapshot().FilterCount != 0) throw new InvalidDataException("Removal was not verified.");
            }
            Console.WriteLine("NOVA guard filters removed; disabled intent saved. Other firewall providers were not reset.");
            return 0;
        }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine("Run the protected installed NOVA recovery utility as administrator."); return 5; }
        catch (Exception error) { Console.Error.WriteLine("NOVA recovery did not complete: " + error.GetType().Name + ". Protection state must be checked."); return 1; }
    }
#if NOVA_VPN_ONLY_BETA
    private static int ClearVpnOnlyForUninstall()
    {
        try
        {
            TrafficGuardServiceIdentity.DemandRecoveryProcess();
            using (var readOnly = TrafficGuardNativeStore.OpenReadOnly())
                if (readOnly.Snapshot().FilterCount != 0)
                    throw new InvalidOperationException("Preserve active whole-machine protection.");

            // The installer stopped the verified service first. The recovery path
            // independently checks SCM state and takes the exclusive journal lease.
            string directory = TrafficGuardServiceIdentity.PrepareRecoveryJournalDirectory();
            using (var journal = OpenJournal(directory))
            using (var store = TrafficGuardNativeStore.OpenForRecovery())
            {
                var legacy = journal.Read();
                if (legacy != null && legacy.Phase != GuardRecoveryPhase.Disabled || store.Snapshot().FilterCount != 0)
                    throw new InvalidOperationException("Preserve whole-machine protection state.");
                var intent = journal.ReadVpnOnly();
                var owner = TrafficGuardServiceIdentity.ReadOwnerPolicyForRecovery(directory);
                if (intent != null && (owner == null || !intent.BelongsTo(owner)))
                    throw new InvalidDataException("Per-app protection belongs to a different installation.");
                store.RemoveVpnOnlyFilters();
                journal.ClearVpnOnlyAfterRecovery();
                journal.ClearClaudeHistoryForUninstall();
                if (store.HasVpnOnlyFilters() || journal.ReadVpnOnly() != null)
                    throw new InvalidDataException("Per-app removal could not be verified.");
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Per-app protection removal was not confirmed: " + error.GetType().Name);
            return 1;
        }
    }
#endif

    private static GuardFileRecoveryJournal OpenJournal(string directory)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            TrafficGuardServiceIdentity.DemandRecovery();
            try { return new GuardFileRecoveryJournal(directory, true); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32 || (error.HResult & 0xffff) == 33)
            {
                // SCM can report STOPPED just before the old process releases
                // its exclusive journal lease. Never bypass or delete that lock.
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(10)) throw;
                Thread.Sleep(100);
            }
        }
    }
}
