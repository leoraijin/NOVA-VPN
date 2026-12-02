using System;
using System.Runtime.InteropServices;
using NovaVpn;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
internal static class GuardSetupEntry
{
    public static int Main(string[] args)
    {
        if (args.Length != 1) return 64;
        try
        {
            switch (args[0])
            {
                case "--register-guard":
                    string caller = WindowsGuardRegistration.DemandEntry();
                    GuardRegistrationCoordinator.Register(new WindowsGuardRegistration(), caller);
                    Console.WriteLine("NOVA guard registration verified.");
                    return 0;
#if NOVA_VPN_ONLY_BETA
                case "--start-registered-guard":
                case "--stop-guard-for-update":
                    var registration = new WindowsGuardRegistration();
                    registration.SetRegisteredServiceRunning(args[0] == "--start-registered-guard");
                    return 0;
                case "--unregister-stopped-vpn-only":
                    new WindowsGuardRegistration().RemoveStoppedVpnOnlyService();
                    return 0;
#endif
                default:
                    return 64;
            }
        }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine("Use the protected installed NOVA setup utility with elevated administrator rights."); return 5; }
        catch (Exception error) { Console.Error.WriteLine("Registration was not confirmed: " + error.GetType().Name + ". Existing service configuration and protection must be checked."); return 1; }
    }
}
