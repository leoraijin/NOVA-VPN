using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NovaVpn;

internal enum ClaudeClientKind { Website, Desktop, Code }

internal static class ClaudeClientLauncher
{
    private static readonly string[] browserNames = { "chrome.exe", "msedge.exe", "brave.exe", "chromium.exe", "vivaldi.exe" };

    internal static bool IsBrowser(string image) => browserNames.Contains(Path.GetFileName(image), StringComparer.OrdinalIgnoreCase);

    internal static bool IsCode(string image)
    {
        if (String.IsNullOrEmpty(image)) return false;
        string file = Path.GetFileName(image);
        return new[] { "ClaudeCode.exe", "claude-code.exe" }.Contains(file, StringComparer.OrdinalIgnoreCase) ||
            String.Equals(image, NativeCodePath(), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDesktop(string image) => !IsCode(image) &&
        new[] { "Claude.exe", "ClaudeDesktop.exe" }.Contains(Path.GetFileName(image), StringComparer.OrdinalIgnoreCase);

    internal static string FindInstalledDesktop(IEnumerable<ApplicationEntry> catalog)
    {
        return FindPackagedDesktop() ??
            catalog.FirstOrDefault(item => IsDesktop(item.ExecutablePath) && File.Exists(item.ExecutablePath))?.ExecutablePath ??
            new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnthropicClaude", "Claude.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Claude", "Claude.exe") }
                .FirstOrDefault(File.Exists);
    }

    internal static string FindInstalledCode(IEnumerable<ApplicationEntry> catalog)
    {
        string native = NativeCodePath();
        return File.Exists(native) ? native :
            catalog.FirstOrDefault(item => IsCode(item.ExecutablePath) && File.Exists(item.ExecutablePath))?.ExecutablePath;
    }

    private static string NativeCodePath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".local", "bin", "claude.exe");

    internal static string FindPackagedDesktop() =>
        FindPackagedDesktop("AnthropicPBC.Claude_fnn82j28hfe8t") ?? FindPackagedDesktop("Claude_pzs8sxrjxfjjc");

    private static string FindPackagedDesktop(string family)
    {
        uint count = 0, characters = 0;
        if (GetPackagesByPackageFamily(family, ref count, IntPtr.Zero, ref characters, IntPtr.Zero) != 122 ||
            count == 0 || count > 64 || characters == 0 || characters > 16384) return null;
        IntPtr names = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
        IntPtr buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(checked((int)characters * sizeof(char)));
            if (GetPackagesByPackageFamily(family, ref count, names, ref characters, buffer) != 0) return null;
            for (int i = 0; i < count; i++)
            {
                string fullName = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size));
                uint length = 0;
                if (GetPackagePathByFullName(fullName, ref length, null) != 122 || length == 0 || length > 32768) continue;
                var directory = new StringBuilder(checked((int)length));
                if (GetPackagePathByFullName(fullName, ref length, directory) != 0) continue;
                foreach (string image in new[] { Path.Combine(directory.ToString(), "app", "Claude.exe"), Path.Combine(directory.ToString(), "Claude.exe") })
                    if (File.Exists(image)) return image;
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            Marshal.FreeHGlobal(names);
        }
    }

    internal static void Launch(string image, ClaudeClientKind kind, int port)
    {
        if (port < 1 || port > 65535) throw new InvalidOperationException("Сначала подтвердите и подключите VPN-сервер.");
        if (!File.Exists(image)) throw new FileNotFoundException("Программа недоступна.", image);
        if ((kind == ClaudeClientKind.Website) != IsBrowser(image))
            throw new InvalidOperationException("Для сайта выберите отдельный браузер. Для Desktop и Code выберите их .exe.");
        if (kind != ClaudeClientKind.Code)
        {
            using var selfProcess = Process.GetCurrentProcess();
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image)))
            {
                using (process)
                {
                    if (process.SessionId == selfProcess.SessionId)
                        throw new InvalidOperationException("Закройте все окна выбранной программы перед защищённым запуском.");
                }
            }
        }

        string address = "http://127.0.0.1:" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var arguments = new List<string>();
        var environment = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
            environment[(string)item.Key] = (string)item.Value;
        environment.Remove("ALL_PROXY");
        environment.Remove("NO_PROXY");
        environment["HTTP_PROXY"] = address;
        environment["HTTPS_PROXY"] = address;
        if (kind != ClaudeClientKind.Code)
        {
            arguments.Add("--proxy-server=" + address);
            arguments.Add("--proxy-bypass-list=<-loopback>");
            arguments.Add("--disable-quic");
            arguments.Add("--dns-prefetch-disable");
            arguments.Add("--force-webrtc-ip-handling-policy=disable_non_proxied_udp");
        }
        if (kind == ClaudeClientKind.Website)
        {
            string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NOVA VPN", "Claude Browser", Path.GetFileNameWithoutExtension(image));
            arguments.Add("--user-data-dir=" + profile);
            arguments.Add("--no-first-run");
            arguments.Add("https://claude.ai/");
        }

        string args = String.Join(" ", arguments.Select(AppUpdateService.QuoteWindowsArgument));
        string directory = kind == ClaudeClientKind.Code
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : Path.GetDirectoryName(image);
        using var self = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator))
        {
            var start = new ProcessStartInfo(image, args) { UseShellExecute = false, WorkingDirectory = directory };
            start.EnvironmentVariables.Clear();
            foreach (var pair in environment) start.EnvironmentVariables[pair.Key] = pair.Value;
            using var child = Process.Start(start);
            return;
        }
        StartAsDesktopUser(image, args, directory, environment, self.User);
    }

    private static void StartAsDesktopUser(string image, string args, string directory,
        IEnumerable<KeyValuePair<string, string>> environment, SecurityIdentifier user)
    {
        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out uint pid) == 0)
            throw new InvalidOperationException("Не найден обычный сеанс Windows для запуска приложения.");
        using var desktop = Process.GetProcessById(checked((int)pid));
        if (!OpenProcessToken(desktop.Handle, 0x000a, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var desktopUser = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (!Equals(user, desktopUser.User) || new WindowsPrincipal(desktopUser).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Для запуска требуется обычный сеанс того же пользователя Windows.");
            if (!DuplicateTokenEx(token, 0x000b, IntPtr.Zero, 2, 1, out var primary))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            using (primary)
            {
                string variables = String.Join("\0", environment.Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
                IntPtr block = Marshal.StringToHGlobalUni(variables);
                try
                {
                    var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
                    var command = new StringBuilder(AppUpdateService.QuoteWindowsArgument(image) + " " + args);
                    if (!CreateProcessWithTokenW(primary, 0, image, command, 0x410, block, directory, ref startup, out var result))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    CloseHandle(result.Thread);
                    CloseHandle(result.Process);
                }
                finally { Marshal.FreeHGlobal(block); }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string Reserved, Desktop, Title;
        internal int X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        internal short ShowWindow, ReservedSize;
        internal IntPtr ReservedData, StdIn, StdOut, StdErr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr fullNames,
        ref uint length, IntPtr buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string fullName, ref uint length, StringBuilder path);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes,
        int level, int type, out SafeAccessTokenHandle duplicate);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags, string application,
        StringBuilder command, uint flags, IntPtr environment, string directory,
        ref StartupInfo startup, out ProcessInformation process);
}
