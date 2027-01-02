# PowerShell 7. Compile only the production gate and enum in memory. No WPF, installer or network.
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '..\NovaVpn'
function Read-NovaSource([string]$name) {
    [IO.File]::ReadAllText((Join-Path $root $name))
}
$policy = (Read-NovaSource 'UpdateHandoff.cs').Replace('namespace NovaVpn;', 'namespace NovaVpn {')
$status = (Read-NovaSource 'CoreStatus.cs').Replace('namespace NovaVpn;', '')
Add-Type -TypeDefinition ($policy + $status + @'
public static class UpdateHandoffTests
{
    static int count;
    static void Check(bool result, string label)
    {
        if (!result) throw new Exception(label);
        count++;
    }

    private sealed class Child : UpdateHandoff.IInstaller
    {
        internal bool Exited, Broken, DisposeFailure, Disposed;
        public bool ExitConfirmed => Broken ? throw new InvalidOperationException() : Exited;
        public void Dispose()
        {
            Disposed = true;
            if (DisposeFailure) throw new InvalidOperationException();
        }
    }

    private static void Watch(string scenario)
    {
        var gate = new UpdateHandoff();
        var traffic = new SemaphoreSlim(1,1);
        var child = new Child { DisposeFailure = scenario == "dispose" };
        int shutdowns = 0, waiting = 0, unknown = 0, exited = 0;
        var tick = new TaskCompletionSource<bool>();
        var task = gate.InstallAsync(() => true, () => true, () => Task.CompletedTask, traffic,
            () => scenario == "no handle" ? null : child, () => {
                shutdowns++;
                if (scenario == "shutdown exception") throw new InvalidOperationException();
            }, note => {
                if (note == UpdateHandoff.Notice.Waiting) waiting++;
                if (note == UpdateHandoff.Notice.Unknown) unknown++;
                if (note == UpdateHandoff.Notice.Exited) exited++;
                if (scenario == "notice exception") throw new InvalidOperationException();
            }, () => tick.Task);
        Check(gate.Reserved && !traffic.Wait(0) && gate.TryBeginTransition() == null, "reserved " + scenario);
        if (scenario == "no handle")
        {
            Check(task.Result && unknown == 1 && shutdowns == 0 && !child.Disposed, "no handle");
            return;
        }
        Check(!task.IsCompleted && shutdowns == 1, "shutdown requested");
        for (int i = 0; i < 4; i++)
        {
            var next = tick;
            tick = new TaskCompletionSource<bool>();
            child.Broken = i == 1;
            next.SetResult(true);
            Check(!task.IsCompleted && !child.Disposed && gate.Reserved && !traffic.Wait(0) &&
                gate.TryBeginTransition() == null, "still waiting " + scenario);
        }
        Check(unknown == 1 && waiting >= 1 && exited == 0, "observations");
        child.Exited = true;
        tick.SetResult(true);
        Check(task.Result && child.Disposed && exited == 1 && !gate.Reserved && traffic.CurrentCount == 1, "release " + scenario);
        using (var retry = gate.TryBeginTransition()) Check(retry != null, "retry after exit");
    }

    public static int Run()
    {
        count = 0;
        foreach (var name in new[] {"shutdown exception", "shutdown ignored", "dispose", "notice exception", "no handle"}) Watch(name);
        for (int mask = 0; mask < 4; mask++)
            Check(UpdateHandoff.AllowsInstallation((mask&1)!=0, (mask&2)!=0) == (mask == 0), "independent guard / OpenVPN");

        foreach (var status in new[] { CoreStatus.Connecting, CoreStatus.Connected, CoreStatus.Error, (CoreStatus)99 })
            Check(!UpdateHandoff.IsIdle(status, false, false, false, true), status.ToString());
        for (int i = 0; i < 16; i++)
            Check(UpdateHandoff.IsIdle(CoreStatus.Disconnected, (i&1)!=0, (i&2)!=0, (i&4)!=0, (i&8)==0) == (i==0), "idle flags " + i);

        foreach (string scenario in new[] { "live", "pending", "declined", "dialog race", "start and stop",
            "connecting", "lost state", "service registered", "service during download", "cancel download", "failed download", "launch refused", "UAC cancelled",
            "launch failed", "accepted" })
        {
            var gate = new UpdateHandoff();
            var pending = scenario == "pending" ? gate.TryBeginTransition() : null;
            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var traffic = new SemaphoreSlim(1,1);
            int prompts = 0, downloads = 0, launches = 0, shutdowns = 0;
            bool idle = scenario != "live" && scenario != "service registered";
            var task = gate.InstallAsync(() => idle, () => {
                prompts++;
                if (scenario == "dialog race") { using (gate.TryBeginTransition()) {} }
                return scenario != "declined";
            }, () => {
                downloads++;
                return barrier.Task;
            }, traffic, () => {
                launches++;
                Check(gate.Reserved && Task.Run(() => gate.TryBeginTransition() == null).Result, "competing start");
                if (scenario == "UAC cancelled") throw new System.ComponentModel.Win32Exception(1223);
                if (scenario == "launch failed") throw new InvalidOperationException();
                return new Child { Exited = true };
            }, () => {
                Check(gate.Reserved && gate.TryBeginTransition() == null, "shutdown race");
                shutdowns++;
            }, _ => {}, () => Task.CompletedTask);
            if (scenario == "start and stop" || scenario == "connecting")
            {
                pending = gate.TryBeginTransition();
                Check(pending != null, "connection must win during download");
                if (scenario == "start and stop") pending.Dispose();
            }
            if (scenario == "lost state" || scenario == "service during download") idle = false;
            if (scenario == "launch refused") traffic.Wait();
            if (scenario == "cancel download") barrier.SetCanceled();
            else if (scenario == "failed download") barrier.SetException(new System.IO.IOException());
            else barrier.SetResult(true);
            bool ok = scenario == "accepted";
            bool exception = false;
            try { Check(task.GetAwaiter().GetResult() == ok, scenario); }
            catch (Exception e) when ((scenario == "UAC cancelled" && e is System.ComponentModel.Win32Exception) ||
                (scenario == "launch failed" && e is InvalidOperationException) ||
                (scenario == "cancel download" && e is OperationCanceledException) ||
                (scenario == "failed download" && e is System.IO.IOException)) { exception = true; }
            pending?.Dispose();
            Check(exception == (scenario == "UAC cancelled" || scenario == "launch failed" ||
                scenario == "cancel download" || scenario == "failed download"), "error path " + scenario);
            Check(prompts == (scenario == "pending" || scenario == "live" || scenario == "service registered" ? 0 : 1), "prompt " + scenario);
            Check(downloads == (prompts == 0 || scenario == "declined" || scenario == "dialog race" ? 0 : 1), "download " + scenario);
            Check(launches == (ok || scenario == "UAC cancelled" || scenario == "launch failed" ? 1 : 0), "launch " + scenario);
            Check(shutdowns == (ok ? 1 : 0) && !gate.Reserved && traffic.CurrentCount == (scenario == "launch refused" ? 0 : 1), "shutdown " + scenario);
            using (var retry = gate.TryBeginTransition()) Check(retry != null, "retry " + scenario);
        }
        return count;
    }
}
}
'@)
"Offline gate assertions: $([NovaVpn.UpdateHandoffTests]::Run())"

# Entry-point wiring only. These checks do not execute UI.
$ui = Read-NovaSource 'MainWindow.cs'
$update = $ui.Substring($ui.IndexOf('private async Task UpdateApplicationAsync('),
    $ui.IndexOf('private void ShowReleaseNotesIfNeeded(') - $ui.IndexOf('private async Task UpdateApplicationAsync('))
if ([regex]::Matches($update,'await DownloadAndLaunchApplicationUpdateAsync\(').Count -ne 2 -or
    !$update.Contains('ApplicationUpdateDialog(latest.Version, false) == 0') -or
    !$update.Contains('installChosen = choice == 0;') -or
    !$update.Contains('button.IsDefault = i == 1;') -or
    !$update.Contains('core.Updates.InstallAsync(') -or
    !$update.Contains('Download, trafficModeGate, Launch') -or
    !$update.Contains('UpdateHandoff.AllowsInstallation(ManualUpdateRequired(), openVpnStopUnconfirmed)') -or
    !$update.Contains('if (ManualUpdateRequired()) { ShowManualUpdate(latest.Version); return; }') -or
    !(Read-NovaSource 'MainWindow.OpenVpn.cs').Contains('if (!owned.StopConfirmed) openVpnStopUnconfirmed = true;') -or
    $update -match 'core\.(Stop|Dispose)|ToggleConnectionAsync' -or
    !$ui.Contains('CanAutoStartAfterUpdateCheck()) await ToggleConnectionAsync()') -or
    !$ui.Contains('using var autoStart = core.Updates.TryBeginTransition();') -or
    !(Read-NovaSource 'MainWindow.Recovery.cs').Contains('!core.Updates.Reserved') -or
    !(Read-NovaSource 'CoreManager.cs').Contains('using var transition = Updates.TryBeginTransition();')) {
    throw 'Check manual, startup and connection paths'
}
'Manual, startup and recovery source wiring OK'
