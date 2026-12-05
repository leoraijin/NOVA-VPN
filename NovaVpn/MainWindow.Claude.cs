using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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
    private readonly SemaphoreSlim claudeCommands = new SemaphoreSlim(1);
    private ClaudeControlReply claudeReply;
    private Window claudeEditor;
    private DispatcherTimer claudeTimer;
    private Action updateClaudeCard, updateClaudeEditor;
    private bool claudeUnavailable, claudeExpanded;
    private Guid claudeRestoredEpoch;

    private void StartClaudeUpdates()
    {
        if (!VpnOnlyAvailableInDesktop || snapshotMode || claudeTimer != null) return;
        claudeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        claudeTimer.Tick += async delegate { await SendClaudeAsync(ClaudeCommand.Status); };
        claudeTimer.Start();
        _ = SendClaudeAsync(ClaudeCommand.Status);
    }

    private async Task SendClaudeAsync(ClaudeCommand command, IEnumerable<string> applications = null,
        VpnProfile profile = null, bool ipv4 = true, bool ipv6 = false, ClaudeExitPin pin = null)
    {
        if (closing) return;
        if (command == ClaudeCommand.Status)
        {
            if (!claudeCommands.Wait(0)) return;
        }
        else await claudeCommands.WaitAsync();

        try
        {
            if (closing) return;
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9)))
            {
                string address = null;
                if (command == ClaudeCommand.Select && profile != null)
                    address = await ResolveClaudeServerAsync(profile.Server, deadline.Token);
                var previous = claudeReply;
                claudeReply = await ClaudeControl.SendAsync(command, previous, deadline.Token, applications,
                    profile, address, new RoutingSettings { DnsMode = "Secure", DnsProvider = "Cloudflare" }, ipv4, ipv6, pin);
                claudeUnavailable = false;
                if (!String.IsNullOrEmpty(claudeReply.Error) && command != ClaudeCommand.Status)
                    Toast(claudeReply.Error, Warning);
                if (previous?.Epoch == claudeReply.Epoch &&
                    previous.State.Protection.Outage < claudeReply.State.Protection.Outage)
                    ShowNotification("Режим Claude · соединение потеряно, трафик заблокирован.");

                if (command == ClaudeCommand.Status && claudeReply.State.Active &&
                    claudeReply.State.Available && !claudeReply.State.Protection.WantsConnection &&
                    claudeReply.State.Approved != null && claudeRestoredEpoch != claudeReply.Epoch)
                {
                    claudeRestoredEpoch = claudeReply.Epoch;
                    var approved = claudeReply.State.Approved;
                    var saved = FindClaudeProfile(approved.ProfileId);
                    if (saved != null && AppsPresent(claudeReply.State.Protection.Applications))
                        _ = SendClaudeAsync(ClaudeCommand.Select, claudeReply.State.Protection.Applications, saved,
                            approved.IPv4 != null, approved.IPv6 != null);
                }
            }
        }
        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
            error is InvalidOperationException || error is ArgumentException || error is FormatException ||
            error is OperationCanceledException || error is NotSupportedException || error is SocketException ||
            error is System.ComponentModel.Win32Exception)
        {
            if (command == ClaudeCommand.Status) claudeUnavailable = true;
            else if (!closing) Toast(LogSanitizer.Sanitize(error.Message), Warning);
        }
        finally
        {
            claudeCommands.Release();
            if (!closing)
            {
                updateClaudeCard?.Invoke();
                updateClaudeEditor?.Invoke();
            }
        }
    }

    private static async Task<string> ResolveClaudeServerAsync(string host, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var address)) return address.ToString();
        if (String.IsNullOrWhiteSpace(host)) throw new FormatException("Сервер не содержит адреса.");
        var resolve = Dns.GetHostAddressesAsync(host);
        if (await Task.WhenAny(resolve, Task.Delay(TimeSpan.FromSeconds(2), token)) == resolve)
        {
            try
            {
                var result = (await resolve).Where(ip => !ClaudeFakeIp.IsSynthetic(ip))
                    .OrderBy(ip => ip.AddressFamily != AddressFamily.InterNetwork).FirstOrDefault();
                if (result != null) return result.ToString();
            }
            catch (SocketException) { }
        }
        else
        {
            _ = resolve.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            token.ThrowIfCancellationRequested();
        }

        // Resolve only the VPN provider hostname here. The local CONNECT
        // proxy resolves its destinations through the approved VPN exit.
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            var endpoint = await ClaudeFakeIp.QueryAddressAsync(host, AddressFamily.InterNetwork,
                ConnectClaudeBootstrapAsync, deadline.Token);
            return endpoint.ToString();
        }
    }

    private static async Task<Socket> ConnectClaudeBootstrapAsync(IPAddress endpoint, int port, CancellationToken token)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using (token.Register(socket.Dispose))
            {
                await Task.Factory.FromAsync(socket.BeginConnect, socket.EndConnect, new IPEndPoint(endpoint, port), null);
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

    private VpnProfile FindClaudeProfile(Guid id) =>
        state.Profiles.FirstOrDefault(profile => !profile.RetiredFromSubscription &&
            Guid.TryParse(profile.Id, out var candidate) && id == candidate);

    private static bool AppsPresent(IEnumerable<string> paths) => paths != null && paths.Any() && paths.All(File.Exists);

    private static string ClaudeAddressLabel(ClaudeExitPin pin) => pin == null ? "—" :
        pin.Country + " · " + String.Join(" / ", new[] { pin.IPv4?.Address, pin.IPv6?.Address }.Where(ip => ip != null));

    private static string ClaudeVerificationTime(DateTime? time) =>
        time.HasValue ? " · " + time.Value.ToLocalTime().ToString("HH:mm:ss") : "";

    private string ClaudeStatusLabel()
    {
        var mode = claudeReply?.State;
        if (claudeUnavailable) return "Нет подтверждения от службы TrafficGuard";
        if (mode == null) return "Получаем состояние защиты…";
        if (!mode.Active) return mode.Available ? "Выключен" : "Служба защиты недоступна";
        if (mode.Protection.Status == VpnOnlyStatus.Protected)
            return "Защищено · " + ClaudeAddressLabel(mode.Approved);
        if (mode.Protection.Status == VpnOnlyStatus.Unverified) return "Не удалось подтвердить защиту";
        if (mode.ExitStatus == ClaudeExitStatus.AddressChanged) return "Выходной IP изменился · трафик заблокирован";
        if (mode.ExitStatus == ClaudeExitStatus.ConfirmationRequired) return "Подтвердите IP · трафик заблокирован";
        if (mode.Protection.Outage > 0) return "Соединение потеряно · трафик заблокирован";
        return "Ждём проверку VPN · трафик заблокирован";
    }

    private UIElement BuildClaudeCard()
    {
        var content = new StackPanel();
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labels = new StackPanel { Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(T("Режим Claude", 18, TextColor, FontWeights.SemiBold));
        var status = T("", 12, Muted);
        status.TextWrapping = TextWrapping.Wrap;
        status.Margin = new Thickness(0, 4, 0, 0);
        labels.Children.Add(status);
        header.Children.Add(labels);

        var switchHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(switchHost, 1);
        header.Children.Add(switchHost);
        content.Children.Add(header);

        var details = new StackPanel();
        var address = T("", 12, TextColor);
        address.TextWrapping = TextWrapping.Wrap;
        details.Children.Add(address);
        var apps = T("", 12, Muted);
        apps.TextWrapping = TextWrapping.Wrap;
        apps.Margin = new Thickness(0, 4, 0, 0);
        details.Children.Add(apps);
        var edit = SmallButton("Сервер и приложения");
        edit.Margin = new Thickness(0, 8, 0, 0);
        edit.HorizontalAlignment = HorizontalAlignment.Left;
        edit.Click += delegate { ShowClaudeSettings(); };
        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var openSite = VpnOnlyButton(actions, "Открыть Claude");
        openSite.Click += delegate
        {
            var browsers = claudeReply?.State?.Protection.Applications?.Where(ClaudeClientLauncher.IsBrowser).ToArray();
            if (browsers?.Length == 1) LaunchClaude(browsers[0], ClaudeClientKind.Website);
            else ShowClaudeSettings();
        };
        details.Children.Add(actions);
        details.Children.Add(edit);
        var inlineSetup = new ContentControl { Visibility = Visibility.Collapsed };
        details.Children.Add(inlineSetup);
        var expander = new Expander
        {
            Header = "Настройки защиты",
            Foreground = new SolidColorBrush(TextColor),
            Margin = new Thickness(0, 8, 0, 0),
            Content = details,
            IsExpanded = claudeExpanded
        };
        expander.Expanded += delegate { claudeExpanded = true; };
        expander.Collapsed += delegate { claudeExpanded = false; };
        content.Children.Add(expander);

        bool? displayed = null;
        bool previouslyNeedsSetup = false;
        Action refreshInline = null;
        updateClaudeCard = () =>
        {
            var mode = claudeReply?.State;
            bool active = mode?.Active == true;
            bool unavailable = claudeUnavailable || (mode != null && !mode.Available);
            bool needsSetup = unavailable || mode?.Protection.Status == VpnOnlyStatus.Unverified;
            if (needsSetup && !previouslyNeedsSetup)
            {
                if (inlineSetup.Content == null) inlineSetup.Content = CreateClaudeEditor(this, true, out refreshInline);
                inlineSetup.Visibility = Visibility.Visible;
                expander.IsExpanded = true;
            }
            previouslyNeedsSetup = needsSetup;
            status.Text = ClaudeStatusLabel();
            status.Foreground = new SolidColorBrush(active && mode.Protection.Status == VpnOnlyStatus.Protected && !claudeUnavailable ? Green : Muted);
            if (displayed != active)
            {
                var toggle = ToggleButton(active);
                toggle.Name = "ClaudeModeToggle";
                System.Windows.Automation.AutomationProperties.SetName(toggle, "Режим Claude");
                toggle.Click += async delegate
                {
                    if (claudeUnavailable || claudeReply?.State?.Available == false)
                    {
                        if (inlineSetup.Content == null) inlineSetup.Content = CreateClaudeEditor(this, true, out refreshInline);
                        inlineSetup.Visibility = Visibility.Visible;
                        expander.IsExpanded = true;
                    }
                    else if (claudeReply?.State.Active == true) await DisableClaudeAsync(this);
                    else ShowClaudeSettings();
                };
                switchHost.Content = toggle;
                displayed = active;
            }
            if (switchHost.Content is Button button)
                button.IsEnabled = !active || !unavailable;
            address.Text = "Закреплённый IP · " + ClaudeAddressLabel(mode?.Approved) +
                "\nПроверенный IP · " + ClaudeAddressLabel(mode?.Observed) + ClaudeVerificationTime(mode?.LastCheckedUtc) +
                (mode?.Approved != null ? "\nСервер · " + (FindClaudeProfile(mode.Approved.ProfileId)?.Name ?? "профиль недоступен") : "");
            apps.Text = mode?.Protection.Applications?.Count > 0
                ? String.Join(", ", mode.Protection.Applications.Select(Path.GetFileName))
                : "Выберите Claude Desktop, браузер или программу для API.";
            edit.Visibility = inlineSetup.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            openSite.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            openSite.IsEnabled = !claudeUnavailable && mode?.ProxyPort > 0;
            refreshInline?.Invoke();
        };

        var card = new Border
        {
            Background = new SolidColorBrush(Surface2),
            BorderBrush = new SolidColorBrush(BorderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(18, 14, 18, 14),
            Child = content
        };
        VisualDesign.ApplyGlassSurface(card, state.Visual, palette.IsGlass);
        updateClaudeCard();
        return card;
    }

    private async Task DisableClaudeAsync(Window owner)
    {
        if (MessageBox.Show(owner, "После выключения программы будут использовать обычные правила маршрутизации.",
            "Выключить защиту Claude?", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
            await SendClaudeAsync(ClaudeCommand.Disable);
    }

    private void LaunchClaude(string image, ClaudeClientKind kind)
    {
        if (image == null || claudeUnavailable || claudeReply?.State is not ClaudeControlState active ||
            active.ProxyPort == 0 || !active.Protection.Applications.Contains(image, StringComparer.OrdinalIgnoreCase)) return;
        try { ClaudeClientLauncher.Launch(image, kind, active.ProxyPort); }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
            error is InvalidOperationException || error is ArgumentException || error is System.ComponentModel.Win32Exception)
        {
            Toast(LogSanitizer.Sanitize(error.Message), Warning);
        }
    }

    private Button ClaudeSettingsButton()
    {
        var button = SmallButton("Режим Claude");
        button.Click += delegate { ShowClaudeSettings(); };
        return button;
    }

    private void ShowClaudeSettings()
    {
        if (claudeEditor != null) { claudeEditor.Activate(); return; }
        var window = new Window
        {
            Owner = this, Title = "Режим Claude", Width = 660, Height = 680, MinWidth = 460, MinHeight = 480,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Surface), Foreground = new SolidColorBrush(TextColor)
        };
        claudeEditor = window;
        var panel = CreateClaudeEditor(window, false, out var refresh);
        updateClaudeEditor = refresh;
        window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        window.Closed += delegate { updateClaudeEditor = null; claudeEditor = null; };
        window.Show();
    }

    private FrameworkElement CreateClaudeEditor(Window owner, bool inline, out Action refresh)
    {
        var mode = claudeReply?.State;
        var pathList = mode?.Protection.Applications?.ToList() ?? new List<string>();
        bool inheritedApps = mode != null, appsEdited = false;
        Action refreshEditor = null;
        var panel = new StackPanel { Margin = inline ? new Thickness(0, 12, 0, 0) : new Thickness(20) };
        panel.Name = inline ? "ClaudeInlineSettings" : "ClaudeSettingsPanel";
        var offline = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var retry = VpnOnlyButton(offline, "Проверить службу");
        retry.Name = "ClaudeRetryStatus";
        retry.Click += async delegate { await SendClaudeAsync(ClaudeCommand.Status); };
        var hint = T("Можно выбрать сервер и программы. Чтобы применить настройки, NOVA должна получить ответ от службы TrafficGuard.", 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.Margin = new Thickness(0, 0, 0, 8);
        panel.Children.Add(hint);
        panel.Children.Add(offline);
        var status = T("", 19, TextColor, FontWeights.SemiBold);
        status.TextWrapping = TextWrapping.Wrap;
        if (!inline) panel.Children.Add(status);
        var evidence = T("", 13, Muted);
        evidence.TextWrapping = TextWrapping.Wrap;
        evidence.Margin = new Thickness(0, 8, 0, 12);
        if (!inline) panel.Children.Add(evidence);

        var choices = new WrapPanel();
        var restore = VpnOnlyButton(choices, "Вернуться к закреплённому IP");
        var accept = VpnOnlyButton(choices, "Использовать этот IP");
        var disable = VpnOnlyButton(choices, "Выключить режим");
        panel.Children.Add(choices);

        panel.Children.Add(T("VPN-сервер", 14, TextColor, FontWeights.SemiBold));
        var profiles = state.Profiles.Where(item => !item.RetiredFromSubscription && Guid.TryParse(item.Id, out _) &&
            String.IsNullOrWhiteSpace(item.RawJson) && String.IsNullOrWhiteSpace(item.EffectivePortableOutboundJson) &&
            item.CorporateProxy?.Enabled != true).ToArray();
        var serverItems = profiles.Select(profile => new ComboBoxItem { Content = profile.Name, Tag = profile }).ToArray();
        var servers = new ComboBox { ItemsSource = serverItems, Margin = new Thickness(0, 6, 0, 6) };
        void SelectServer(VpnProfile profile)
        {
            servers.SelectedItem = serverItems.FirstOrDefault(item => ReferenceEquals(item.Tag, profile));
        }
        servers.Name = "ClaudeServerSelection";
        SelectServer(mode?.Approved != null ? FindClaudeProfile(mode.Approved.ProfileId) : SelectedProfile());
        panel.Children.Add(servers);

        var families = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        var ipv4 = new CheckBox { Content = "IPv4", IsChecked = mode?.Approved?.IPv4 != null || mode?.Approved == null, Margin = new Thickness(0, 0, 14, 0), Foreground = new SolidColorBrush(TextColor) };
        var ipv6 = new CheckBox { Content = "IPv6", IsChecked = mode?.Approved?.IPv6 != null, Foreground = new SolidColorBrush(TextColor) };
        families.Children.Add(ipv4);
        families.Children.Add(ipv6);
        panel.Children.Add(families);

        var history = new ComboBox { Margin = new Thickness(0, 6, 0, 12), DisplayMemberPath = "Content" };
        panel.Children.Add(history);
        history.SelectionChanged += delegate
        {
            if (history.SelectedItem is ComboBoxItem item && item.Tag is ClaudeExitPin earlier)
            {
                SelectServer(FindClaudeProfile(earlier.ProfileId));
                ipv4.IsChecked = earlier.IPv4 != null;
                ipv6.IsChecked = earlier.IPv6 != null;
            }
        };

        panel.Children.Add(T("Программы", 14, TextColor, FontWeights.SemiBold));
        var explanation = T("Для сайта выделите отдельный браузер. Для Claude Desktop и Claude Code добавьте их .exe. После подтверждения IP выберите программу из списка и запустите её здесь.", 12, Muted);
        explanation.TextWrapping = TextWrapping.Wrap;
        explanation.Margin = new Thickness(0, 6, 0, 8);
        panel.Children.Add(explanation);

        var protectedPaths = new ListBox
        {
            ItemsSource = pathList.ToArray(), MinHeight = 54, MaxHeight = 135,
            Background = new SolidColorBrush(Surface2), Foreground = new SolidColorBrush(TextColor),
            BorderBrush = new SolidColorBrush(BorderColor), Margin = new Thickness(0, 0, 0, 8)
        };
        panel.Children.Add(protectedPaths);
        var installed = new ComboBox { DisplayMemberPath = nameof(ApplicationEntry.Name), MinWidth = 180, Width = 220, Margin = new Thickness(0, 0, 8, 8) };
        var editor = new WrapPanel();
        editor.Children.Add(installed);
        var addApplication = VpnOnlyButton(editor, "Добавить из списка");
        var addBrowser = VpnOnlyButton(editor, "Добавить браузер / .exe");
        addBrowser.Name = "ClaudeAddExecutable";
        var remove = VpnOnlyButton(editor, "Убрать выбранное");
        panel.Children.Add(editor);
        var launchers = new WrapPanel();
        var openWebsite = VpnOnlyButton(launchers, "Открыть сайт");
        var openDesktop = VpnOnlyButton(launchers, "Claude Desktop");
        var openCode = VpnOnlyButton(launchers, "Claude Code");
        openWebsite.Click += delegate { LaunchClaude(protectedPaths.SelectedItem as string, ClaudeClientKind.Website); };
        openDesktop.Click += delegate { LaunchClaude(protectedPaths.SelectedItem as string, ClaudeClientKind.Desktop); };
        openCode.Click += delegate { LaunchClaude(protectedPaths.SelectedItem as string, ClaudeClientKind.Code); };
        panel.Children.Add(launchers);
        var apply = SmallButton("Проверить VPN-сервер");
        apply.Name = "ClaudeApplyServer";
        apply.Margin = new Thickness(0, 12, 0, 0);
        apply.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(apply);

        void RefreshPaths()
        {
            protectedPaths.ItemsSource = pathList.ToArray();
            refreshEditor?.Invoke();
        }

        void AddPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || pathList.Contains(path, StringComparer.OrdinalIgnoreCase)) return;
            try
            {
                VpnOnlyAppPolicy.NormalizeApplications(pathList.Concat(new[] { path }));
                pathList.Add(path);
                RefreshPaths();
            }
            catch (Exception error) when (error is FormatException || error is ArgumentException || error is NotSupportedException)
            { Toast(LogSanitizer.Sanitize(error.Message), Warning); }
        }

        addApplication.Click += delegate
        {
            if (installed.SelectedItem is ApplicationEntry entry)
            {
                appsEdited = true;
                AddPath(entry.ExecutablePath);
            }
        };
        addBrowser.Click += delegate
        {
            var dialog = new OpenFileDialog { Filter = "Программы Windows (*.exe)|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(owner) == true)
            {
                appsEdited = true;
                AddPath(dialog.FileName);
            }
        };
        remove.Click += delegate
        {
            if (protectedPaths.SelectedItem is string path)
            {
                appsEdited = true;
                pathList.Remove(path);
                RefreshPaths();
            }
        };
        apply.Click += async delegate
        {
            apply.IsEnabled = false;
            await SendClaudeAsync(ClaudeCommand.Select, pathList.ToArray(), (servers.SelectedItem as ComboBoxItem)?.Tag as VpnProfile,
                ipv4.IsChecked == true, ipv6.IsChecked == true);
        };
        accept.Click += async delegate
        {
            var current = claudeReply?.State;
            if (current?.Observed == null) return;
            if (current.Approved != null && MessageBox.Show(owner,
                "Текущий IP · " + ClaudeAddressLabel(current.Approved) + "\nНовый IP · " + ClaudeAddressLabel(current.Observed) +
                "\n\nПосле повторной проверки новый IP станет закреплённым.",
                "Подтвердить смену IP", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            await SendClaudeAsync(ClaudeCommand.Confirm, pin: current.Observed);
        };
        restore.Click += async delegate
        {
            var current = claudeReply?.State;
            if (current?.Approved == null) return;
            var saved = FindClaudeProfile(current.Approved.ProfileId);
            if (saved == null) return;
            await SendClaudeAsync(ClaudeCommand.Select, current.Protection.Applications, saved,
                current.Approved.IPv4 != null, current.Approved.IPv6 != null);
        };
        disable.Click += async delegate { await DisableClaudeAsync(owner); };

        IReadOnlyList<ClaudeExitPin> displayedHistory = Array.Empty<ClaudeExitPin>();
        refreshEditor = () =>
        {
            var current = claudeReply?.State;
            bool available = !claudeUnavailable && current?.Available == true;
            status.Text = ClaudeStatusLabel();
            offline.Visibility = hint.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
            if (available && !inheritedApps)
            {
                inheritedApps = true;
                if (!appsEdited && current.Protection.Applications.Count > 0)
                {
                    pathList.Clear();
                    pathList.AddRange(current.Protection.Applications);
                    protectedPaths.ItemsSource = pathList.ToArray();
                }
            }
            evidence.Text = "Закреплённый IP · " + ClaudeAddressLabel(current?.Approved) +
                "\nПроверенный IP · " + ClaudeAddressLabel(current?.Observed) + ClaudeVerificationTime(current?.LastCheckedUtc) + "\n" + current?.Protection.Reason;
            bool confirmation = current?.Observed != null && (current.ExitStatus == ClaudeExitStatus.ConfirmationRequired ||
                current.ExitStatus == ClaudeExitStatus.AddressChanged);
            accept.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
            accept.IsEnabled = available;
            accept.Content = current?.Approved == null ? "Использовать этот IP" : "Я знаю, что делаю — принять новый IP";
            restore.Visibility = current?.Active == true && current.Approved != null ? Visibility.Visible : Visibility.Collapsed;
            restore.IsEnabled = available && current.Approved != null && FindClaudeProfile(current.Approved.ProfileId) != null &&
                AppsPresent(current.Protection.Applications);
            disable.Visibility = current?.Active == true ? Visibility.Visible : Visibility.Collapsed;
            disable.IsEnabled = available;
            var selectedImage = protectedPaths.SelectedItem as string;
            bool canLaunch = available && current.ProxyPort > 0 && selectedImage != null &&
                current.Protection.Applications.Contains(selectedImage, StringComparer.OrdinalIgnoreCase);
            launchers.Visibility = available && current.ProxyPort > 0 ? Visibility.Visible : Visibility.Collapsed;
            openWebsite.IsEnabled = canLaunch && ClaudeClientLauncher.IsBrowser(selectedImage);
            openDesktop.IsEnabled = openCode.IsEnabled = canLaunch && !openWebsite.IsEnabled;
            apply.IsEnabled = available && servers.SelectedItem != null &&
                pathList.Count != 0 && (ipv4.IsChecked == true || ipv6.IsChecked == true);
            var alternatives = current?.History.Where(pin => FindClaudeProfile(pin.ProfileId) != null).ToArray() ?? Array.Empty<ClaudeExitPin>();
            if (!displayedHistory.SequenceEqual(alternatives))
            {
                displayedHistory = alternatives;
                history.ItemsSource = new[] { new ComboBoxItem { Content = "Ранее использованный IP в этой стране" } }
                    .Concat(alternatives.Select(pin => new ComboBoxItem
                    { Content = ClaudeAddressLabel(pin) + " · " + FindClaudeProfile(pin.ProfileId).Name, Tag = pin })).ToArray();
                history.SelectedIndex = 0;
            }
            history.Visibility = alternatives.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        protectedPaths.SelectionChanged += delegate { refreshEditor?.Invoke(); };
        servers.SelectionChanged += delegate { refreshEditor?.Invoke(); };
        ipv4.Click += delegate { refreshEditor?.Invoke(); };
        ipv6.Click += delegate { refreshEditor?.Invoke(); };
        bool catalogLoading = false;
        panel.Loaded += async delegate
        {
            if (catalogLoading) return;
            catalogLoading = true;
            try
            {
                var catalog = await Task.Run(() =>
                {
                    var items = ApplicationCatalog.Discover(null);
                    string packaged = ClaudeClientLauncher.FindPackagedDesktop();
                    if (packaged != null && !items.Any(item => String.Equals(item.ExecutablePath, packaged, StringComparison.OrdinalIgnoreCase)))
                        items.Insert(0, new ApplicationEntry { Name = "Claude Desktop", ExecutablePath = packaged, Source = "Установлено в Windows" });
                    return items;
                });
                if (!panel.IsLoaded) { catalogLoading = false; return; }
                installed.ItemsSource = catalog;
                if (pathList.Count == 0)
                    foreach (var application in catalog.Where(entry => new[] { "Claude.exe", "ClaudeCode.exe", "claude-code.exe" }
                        .Contains(Path.GetFileName(entry.ExecutablePath), StringComparer.OrdinalIgnoreCase))) AddPath(application.ExecutablePath);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                installed.IsEnabled = false;
            }
        };
        refresh = refreshEditor;
        refreshEditor();
        return panel;
    }
}
