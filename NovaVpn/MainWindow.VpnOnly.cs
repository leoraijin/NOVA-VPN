using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace NovaVpn;

public sealed partial class MainWindow
{
    private static bool VpnOnlyAvailableInDesktop => VpnOnlyBeta.Available &&
        String.Equals(Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar),
            TrafficGuardServiceIdentity.InstallRoot, StringComparison.OrdinalIgnoreCase);

    private DispatcherTimer vpnOnlyTimer;
    private VpnOnlyControlReply vpnOnlyReply;
    private bool vpnOnlyBusy, vpnOnlyUnavailable;
    private Action refreshVpnOnlyDialog;

    private static string VpnOnlyStatusLabel(VpnOnlyStatus status)
    {
        switch (status)
        {
            case VpnOnlyStatus.Protected: return "Через VPN";
            case VpnOnlyStatus.Waiting: return "Ждём VPN · прямой выход заблокирован";
            case VpnOnlyStatus.Unverified: return "Не удалось подтвердить защиту";
            default: return "Выключено";
        }
    }

    private async Task StartVpnOnlyUpdatesAsync()
    {
        await SendVpnOnlyAsync(VpnOnlyCommand.Status);
        EnsureVpnOnlyTimer();
    }

    private void EnsureVpnOnlyTimer()
    {
        if (closing || vpnOnlyTimer != null) return;
        vpnOnlyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        vpnOnlyTimer.Tick += async delegate { await SendVpnOnlyAsync(VpnOnlyCommand.Status); };
        vpnOnlyTimer.Start();
    }

    private async Task SendVpnOnlyAsync(VpnOnlyCommand command, IEnumerable<string> paths = null, VpnProfile profile = null)
    {
        if (vpnOnlyBusy || closing || core.Updates.Reserved) return;
        using var transition = command == VpnOnlyCommand.Status ? null : core.Updates.TryBeginTransition();
        if (command != VpnOnlyCommand.Status && transition == null) return;
        vpnOnlyBusy = true;
        try
        {
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(command == VpnOnlyCommand.Status ? 2 : 28)))
            {
                var previous = vpnOnlyReply;
                vpnOnlyReply = await VpnOnlyControl.SendAsync(command, previous, deadline.Token, paths, profile, state.Routing);
                vpnOnlyUnavailable = false;
                if (closing) return;
                var current = vpnOnlyReply.Snapshot;
                if (previous?.Epoch == vpnOnlyReply.Epoch && previous.Snapshot.Outage < current.Outage)
                    ShowNotification("Только через VPN · " + VpnOnlyStatusLabel(current.Status));
                if (vpnOnlyReply.Result != GuardControlResult.Success && command != VpnOnlyCommand.Status)
                    Toast(current.Reason, Warning);
            }
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
            error is ArgumentException || error is FormatException || error is NotSupportedException ||
            error is OperationCanceledException || error is InvalidOperationException ||
            error is System.ComponentModel.Win32Exception)
        {
            bool transportLost = error is IOException || error is UnauthorizedAccessException ||
                error is OperationCanceledException || error is System.ComponentModel.Win32Exception;
            if (transportLost)
            {
                if (!vpnOnlyUnavailable && vpnOnlyReply?.Snapshot.Status == VpnOnlyStatus.Protected)
                    ShowNotification("Служба TrafficGuard недоступна. Проверьте защиту приложений.");
                vpnOnlyUnavailable = true;
            }
            if (!closing && command != VpnOnlyCommand.Status)
            {
                string message = LogSanitizer.Sanitize(error.Message);
                if (startupConnecting && command == VpnOnlyCommand.Connect)
                    RecordHistory("Автоподключение Windows", message);
                Toast(message, Warning);
            }
        }
        finally
        {
            vpnOnlyBusy = false;
            if (!closing)
            {
                UpdateVpnOnlyHome();
                refreshVpnOnlyDialog?.Invoke();
            }
        }
    }

    private void UpdateVpnOnlyHome()
    {
        if (currentPage != "home" || vpnOnlyReply == null) return;
        var snapshot = vpnOnlyReply.Snapshot;
        if (snapshot.Status == VpnOnlyStatus.Disabled)
        {
            UpdateHomeConnectionStatus();
            return;
        }
        var status = vpnOnlyUnavailable ? VpnOnlyStatus.Unverified : snapshot.Status;
        var display = status == VpnOnlyStatus.Protected ? CoreStatus.Connected :
            status == VpnOnlyStatus.Unverified ? CoreStatus.Error : CoreStatus.Disconnected;
        connectionControl?.Apply(state.Visual, display, MotionAllowed);
        if (connectHeadline != null) connectHeadline.Text = VpnOnlyStatusLabel(status);
        if (connectCaption != null) connectCaption.Text = vpnOnlyUnavailable ? "Служба TrafficGuard недоступна." : snapshot.Reason;
        if (connectButtonLabel != null && snapshot.WantsConnection) connectButtonLabel.Text = "Отключить";
    }

    private bool CanStartOrdinaryNetworkOnLoad()
        => !VpnOnlyAvailableInDesktop || (!vpnOnlyUnavailable && vpnOnlyReply?.Snapshot.Status == VpnOnlyStatus.Disabled);

    private async Task<bool> TryHandleVpnOnlyStartupAsync(CancellationToken token)
    {
        if (!VpnOnlyAvailableInDesktop) return false;
        RecordHistory("Автоподключение Windows", "Проверяем состояние защиты приложений в TrafficGuard.");
        // Task Scheduler can start the desktop before the service finishes
        // restoring persistent filters. Retry read-only status during login.
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            while (vpnOnlyBusy) await Task.Delay(100, token);
            token.ThrowIfCancellationRequested();
            await SendVpnOnlyAsync(VpnOnlyCommand.Status);
            token.ThrowIfCancellationRequested();
            if ((!vpnOnlyUnavailable && vpnOnlyReply != null) || elapsed.Elapsed >= TimeSpan.FromSeconds(30)) break;
            await Task.Delay(750, token);
        } while (true);
        EnsureVpnOnlyTimer();
        if (CanStartOrdinaryNetworkOnLoad()) return false;
        if (vpnOnlyUnavailable || vpnOnlyReply == null)
        {
            const string explanation = "Автоподключение приостановлено. Не удалось подтвердить состояние защиты приложений.";
            RecordHistory("Автоподключение Windows", explanation);
            ShowNotification(explanation);
            return true;
        }

        // A running service may already have the protected connection after a
        // desktop restart. Preserve it and its pending retries.
        var protection = vpnOnlyReply.Snapshot;
        RecordHistory("Автоподключение Windows", VpnOnlyStatusLabel(protection.Status));
        if (protection.Status == VpnOnlyStatus.Waiting && !protection.WantsConnection)
        {
            await ToggleVpnOnlyTunnelAsync();
            if (vpnOnlyReply?.Snapshot.WantsConnection == true)
                RecordHistory("Автоподключение Windows", "TrafficGuard принял запрос на подключение.");
        }
        return true;
    }

    private async Task<bool> ToggleVpnOnlyFromHomeAsync()
    {
        if (vpnOnlyReply == null || vpnOnlyReply.Snapshot.Status == VpnOnlyStatus.Disabled) return false;
        if (vpnOnlyUnavailable) Toast("Служба TrafficGuard недоступна.", Warning);
        else await ToggleVpnOnlyTunnelAsync();
        return true;
    }

    private async Task ToggleVpnOnlyTunnelAsync()
    {
        if (vpnOnlyReply?.Snapshot.WantsConnection == true)
        {
            await SendVpnOnlyAsync(VpnOnlyCommand.Disconnect);
            return;
        }
        var profile = SelectedProfile();
        if (profile == null)
        {
            Toast("Сначала выберите сервер в разделе «Серверы».", Warning);
            return;
        }
        if (core.Status == CoreStatus.Connecting || core.Status == CoreStatus.Connected || zapret.IsRunning)
        {
            Toast("Отключите обычное подключение и Zapret.", Warning);
            return;
        }
        await SendVpnOnlyAsync(VpnOnlyCommand.Connect, profile: profile);
    }

    private void ShowVpnOnlyApplications()
    {
        var window = new Window
        {
            Owner = this, Title = "Только через VPN", Width = 660, Height = 575,
            MinWidth = 440, MinHeight = 460, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Surface), Foreground = new SolidColorBrush(TextColor)
        };
        var layout = new Grid { Margin = new Thickness(20) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel();
        var status = T("Получаем состояние защиты…", 19, TextColor, FontWeights.SemiBold);
        status.TextWrapping = TextWrapping.Wrap;
        var reason = T("", 13, Muted);
        reason.TextWrapping = TextWrapping.Wrap;
        reason.Margin = new Thickness(0, 5, 0, 9);
        var hint = T("Добавьте .exe для своего пользователя Windows. Сетевые процессы и новые пути после обновления добавляйте отдельно.", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        header.Children.Add(status);
        header.Children.Add(reason);
        header.Children.Add(hint);
        layout.Children.Add(header);

        var selected = new ListBox { Margin = new Thickness(0, 12, 0, 12),
            Background = new SolidColorBrush(Surface2), Foreground = new SolidColorBrush(TextColor),
            BorderBrush = new SolidColorBrush(BorderColor) };
        ScrollViewer.SetHorizontalScrollBarVisibility(selected, ScrollBarVisibility.Auto);
        Grid.SetRow(selected, 1);
        layout.Children.Add(selected);

        var controls = new StackPanel();
        var editor = new WrapPanel();
        var catalog = new ComboBox { DisplayMemberPath = nameof(ApplicationEntry.Name), IsEditable = true,
            MinWidth = 170, Width = 200, Margin = new Thickness(0, 0, 8, 8) };
        editor.Children.Add(catalog);
        var fromList = VpnOnlyButton(editor, "Добавить из списка");
        var fromFile = VpnOnlyButton(editor, "Выбрать .exe");
        var remove = VpnOnlyButton(editor, "Убрать выбранное");
        controls.Children.Add(editor);
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var enable = VpnOnlyButton(actions, "Включить защиту");
        var connect = VpnOnlyButton(actions, "Подключить VPN");
        var disable = VpnOnlyButton(actions, "Выключить защиту");
        controls.Children.Add(actions);
        Grid.SetRow(controls, 2);
        layout.Children.Add(controls);
        window.Content = layout;

        async Task Edit(string application, bool add)
        {
            if (vpnOnlyReply == null || string.IsNullOrWhiteSpace(application)) return;
            var paths = vpnOnlyReply.Snapshot.Applications.ToList();
            if (add && !paths.Contains(application, StringComparer.OrdinalIgnoreCase)) paths.Add(application);
            if (!add) paths.RemoveAll(path => string.Equals(path, application, StringComparison.OrdinalIgnoreCase));
            await SendVpnOnlyAsync(VpnOnlyCommand.SelectApplications, paths);
        }

        fromList.Click += async delegate { await Edit((catalog.SelectedItem as ApplicationEntry)?.ExecutablePath, true); };
        fromFile.Click += async delegate
        {
            var dialog = new OpenFileDialog { Filter = "Программы Windows (*.exe)|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(window) == true) await Edit(dialog.FileName, true);
        };
        remove.Click += async delegate { await Edit(selected.SelectedItem as string, false); };
        enable.Click += async delegate
        {
            if (core.Status == CoreStatus.Connected || core.Status == CoreStatus.Connecting || zapret.IsRunning)
                Toast("Отключите обычное подключение и Zapret.", Warning);
            else await SendVpnOnlyAsync(VpnOnlyCommand.Enable);
        };
        connect.Click += async delegate { await ToggleVpnOnlyTunnelAsync(); };
        disable.Click += async delegate { await SendVpnOnlyAsync(VpnOnlyCommand.Disable); };

        refreshVpnOnlyDialog = () =>
        {
            var data = vpnOnlyReply?.Snapshot;
            bool ready = data != null && !vpnOnlyUnavailable;
            status.Text = ready ? VpnOnlyStatusLabel(data.Status) : "Не удалось подтвердить защиту";
            reason.Text = ready ? data.Reason : "Служба TrafficGuard недоступна.";
            if (ready && !selected.Items.Cast<string>().SequenceEqual(data.Applications))
            {
                var selection = selected.SelectedItem;
                selected.ItemsSource = data.Applications;
                selected.SelectedItem = selection;
            }
            enable.IsEnabled = ready && data.Status == VpnOnlyStatus.Disabled && data.Applications.Count != 0;
            disable.IsEnabled = ready && data.Status != VpnOnlyStatus.Disabled;
            connect.IsEnabled = ready && (data.Status == VpnOnlyStatus.Protected || data.Status == VpnOnlyStatus.Waiting);
            connect.Content = data?.WantsConnection == true ? "Отключить VPN" : "Подключить VPN";
            fromList.IsEnabled = ready && catalog.Items.Count > 0;
            fromFile.IsEnabled = ready;
            remove.IsEnabled = ready && data.Applications.Count != 0;
        };
        window.Loaded += async delegate
        {
            refreshVpnOnlyDialog?.Invoke();
            await SendVpnOnlyAsync(VpnOnlyCommand.Status);
            try
            {
                var entries = await Task.Run(() => ApplicationCatalog.Discover(null));
                if (!window.IsLoaded) return;
                catalog.ItemsSource = entries;
                refreshVpnOnlyDialog?.Invoke();
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                reason.Text = "Список установленных программ недоступен. Выберите .exe вручную.";
            }
        };
        window.Closed += delegate { refreshVpnOnlyDialog = null; };
        window.ShowDialog();
    }

    private Button VpnOnlyButton(WrapPanel row, string label)
    {
        var button = SmallButton(label);
        button.Margin = new Thickness(0, 0, 8, 8);
        row.Children.Add(button);
        return button;
    }
}
