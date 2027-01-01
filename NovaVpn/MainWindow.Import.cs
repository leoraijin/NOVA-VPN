using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace NovaVpn;

public sealed partial class MainWindow
{
    private readonly HashSet<string> recentImportIds = new HashSet<string>(StringComparer.Ordinal);
    private bool scrollToImportedServers;

    private void ShowImportedServers(IEnumerable<string> profileIds)
    {
        recentImportIds.Clear();
        recentImportIds.UnionWith(profileIds);
        serverFavoritesOnly = false;
        serverSearch = "";
        scrollToImportedServers = true;
        Navigate("servers");
    }

    private VpnProfile FindManualImportMatch(VpnProfile profile)
    {
        bool nativeXray = profile.Protocol == XrayInterop.Protocol;
        string key = nativeXray || profile.Source?.StartsWith("nova-server:", StringComparison.Ordinal) == true
            ? SubscriptionManager.ConfigKey(profile) : null;
        return state.Profiles.FirstOrDefault(saved => saved != null && !saved.RetiredFromSubscription &&
            (!string.IsNullOrWhiteSpace(saved.Source) && string.Equals(saved.Source, profile.Source, StringComparison.Ordinal) ||
             key != null && (!nativeXray || string.IsNullOrWhiteSpace(saved.SubscriptionUrl)) && SubscriptionManager.ConfigKey(saved) == key));
    }
    private string ManualImportSummary(ImportResult imported)
    {
        var existing = state.Profiles.Where(p => p != null && !p.RetiredFromSubscription).ToArray();
        var sources = new HashSet<string>(existing.Select(p => p.Source).Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.Ordinal);
        var configs = new HashSet<string>(existing.Select(SubscriptionManager.ConfigKey).Where(k => k != null), StringComparer.Ordinal);
        var standalone = new HashSet<string>(existing.Where(p => string.IsNullOrWhiteSpace(p.SubscriptionUrl))
            .Select(SubscriptionManager.ConfigKey).Where(k => k != null), StringComparer.Ordinal);
        int duplicates = 0;
        foreach (var profile in imported.Profiles) {
            var key = SubscriptionManager.ConfigKey(profile);
            bool hasSource = !string.IsNullOrWhiteSpace(profile.Source);
            if ((hasSource && sources.Contains(profile.Source)) ||
                (key != null && (profile.Protocol == XrayInterop.Protocol ? standalone.Contains(key) :
                    profile.Source?.StartsWith("nova-server:", StringComparison.Ordinal) == true && configs.Contains(key)))) {
                duplicates++;
                continue;
            }
            if (hasSource) sources.Add(profile.Source);
            if (key != null) {
                configs.Add(key);
                if (string.IsNullOrWhiteSpace(profile.SubscriptionUrl)) standalone.Add(key);
            }
        }
        return "Новых при выборе всех " + (imported.Profiles.Count - duplicates) +
            " · повторов " + duplicates + " · замечаний " + imported.Warnings.Count;
    }

    private async Task ReviewAndApplyImportAsync(string input)
    {
        if (snapshotMode || closing) return;
        var openedImportState = state;
        if (configuredFallbackBusy) { Toast("Дождитесь резервного подключения или отключите VPN перед импортом.", Warning); return; }
        if ((input ?? "").StartsWith("NOVA-ID1:", StringComparison.Ordinal))
        {
            var transfer = new IdentityWindow(state.SubscriptionIdentities, state.Visual, state,
                () => CanRestoreFullState()) { Owner = this, ImportCode = input };
            if (transfer.ShowDialog() == true)
            {
                if (transfer.FullRestore != null) { RestoreFullState(transfer.FullRestore); BuildShell(); }
                else { RestoreIdentitiesOnly(transfer.Result); }
            }
            return;
        }
        var imported = await LinkParser.ImportWithCancellationAsync(input, mapHealthCancellation.Token);
        if (closing || !ReferenceEquals(openedImportState, state)) return;
        if (configuredFallbackBusy) { Toast("Импорт отложен: выполняется резервное подключение.", Warning); return; }
        Mouse.OverrideCursor = null;
        int added;
        IEnumerable<string> displayIds;
        if (imported.IsSubscription)
        {
            if (!CanReviewSubscriptions() || collectionEditorBusy) return;
            string active = core.ActiveProfileId; int generation = core.RuntimeGeneration;
            var plan = SubscriptionManager.Preview(state, imported);
            if (!ConfirmSubscriptionPlan(plan, imported.Warnings.Concat(imported.RoutingPreviews.Select(p => p.Summary)))) return;
            var owners=RetiredProfileOwners().ToArray();
            Func<bool> canCommit = () => RetiredOwnersUnchanged(owners) && ReferenceEquals(openedImportState, state) && CanReviewSubscriptions() && !collectionEditorBusy && core.ActiveProfileId == active && core.RuntimeGeneration == generation;
            if (!canCommit()) return;
            var commit = SubscriptionCommitPlan.Prepare(state, plan, active, owners);
            commit.Apply(state, canCommit, StateStore.Save); added = plan.Added;
            displayIds = plan.Imported.Profiles.Select(p => p.Id).ToArray();
        }
        else
        {
            var preview = new ImportPreviewWindow(imported, state.Visual, ManualImportSummary(imported)) { Owner = this };
            if (preview.ShowDialog() != true || closing || !ReferenceEquals(openedImportState,state)) return;
            if (preview.ReviewRouting)
            {
                if (!CanChangeMigratedRouting()) { Toast("Отключите VPN и изменения Zapret перед переносом правил.", Warning); return; }
                var sample = preview.Accepted.Profiles.FirstOrDefault(p => p.Protocol != "sing-box");
                if (sample == null || core.Engine != VpnEngine.SingBox) { Toast("Для переноса правил выберите sing-box и отдельный профиль сервера.", Warning); return; }
                string expected = RoutingMigrationService.Fingerprint(state.Routing);
                var routingWindow = new ForeignRoutingWindow(preview.Accepted.RoutingPreviews.Single(), sample, state.Routing, state.Visual, false) { Owner = this };
                if (routingWindow.ShowDialog() != true) return;
                var candidate = RoutingOverlayService.Clone(state.Routing); candidate.MigratedPolicy = routingWindow.Accepted.Copy();
                string validation = await core.ValidateAsync(sample, candidate, state.Profiles);
                if (!string.IsNullOrEmpty(validation)) { Toast("Ядро отклонило перенос правил: " + validation, Warning); return; }
                var previousProfiles = state.Profiles; string previousSelection = state.SelectedProfileId; int merged = 0;
                try
                {
                    RoutingMigrationService.Apply(state, routingWindow.Accepted, expected, CanChangeMigratedRouting, current => {
                        current.Profiles = new System.Collections.Generic.List<VpnProfile>(previousProfiles);
                        merged = MergeImportedProfiles(preview.Accepted); StateStore.Save(current);
                    });
                }
                catch { state.Profiles = previousProfiles; state.SelectedProfileId = previousSelection; throw; }
                added = merged;
            }
            else {
                var oldProfiles = state.Profiles;
                var oldId = state.SelectedProfileId;
                try {
                    state.Profiles = new List<VpnProfile>(oldProfiles);
                    added = MergeImportedProfiles(preview.Accepted);
                    StateStore.Save(state);
                } catch {
                    state.Profiles = oldProfiles;
                    state.SelectedProfileId = oldId;
                    throw;
                }
            }
            displayIds = preview.Accepted.Profiles.Where(p => p != null)
                .Select(p => FindManualImportMatch(p) ?? state.Profiles.FirstOrDefault(savedProfile => savedProfile?.Id == p.Id))
                .Where(p => p != null).Select(p => p.Id).ToArray();
        }
        await ReconcileWorkloadsAsync();
        if (closing || !ReferenceEquals(openedImportState, state)) return;
        ShowImportedServers(displayIds);
        NotifySubscriptionQuota(); SyncSubscriptionTimer();
        bool partial = imported.IsSubscription && imported.Warnings.Count > 0;
        Toast(partial ? "Подписка импортирована частично. Прежние серверы сохранены." :
            added == 0 ? "Эти серверы уже в каталоге." : "Добавлено новых серверов: " + added, partial ? Warning : Green);
    }

    private bool CanChangeMigratedRouting() => !snapshotMode && !closing && core.Status == CoreStatus.Disconnected && !configuredFallbackBusy && !profileSwitchInProgress && gamingSession == null && state.Zapret?.RoutingChangesApplied != true;

    private void ExportServerConfigs()
    {
        if (snapshotMode || closing) return;
        var file = new SaveFileDialog { Title = "Экспорт VPN-конфигов — файл содержит ключи серверов",
            Filter = "VPN-конфиги NOVA (*.json)|*.json", DefaultExt = ".json", AddExtension = true,
            FileName = "NOVA-VPN-servers-" + DateTime.Now.ToString("yyyy-MM-dd") + ".json" };
        if (file.ShowDialog(this) != true) return;
        try {
            PortableConfigService.ExportProfiles(state, file.FileName);
            Toast("VPN-конфиги сохранены: " + state.Profiles.Count + ". Файл содержит ключи серверов.", Green);
        } catch (Exception) { Toast("Не удалось сохранить VPN-конфиги. Проверьте доступ к выбранной папке и размер файла.", Warning); }
    }

    private async Task ImportFileAsync()
    {
        var file = new OpenFileDialog { Filter = "VPN и OpenVPN|*.ovpn;*.json;*.yaml;*.yml;*.txt|OpenVPN (*.ovpn)|*.ovpn|Все файлы|*.*" };
        if (file.ShowDialog(this) != true) return;
        try
        {
            if (string.Equals(Path.GetExtension(file.FileName), ".ovpn", StringComparison.OrdinalIgnoreCase)) { ShowOpenVpn(file.FileName); return; }
            if (new FileInfo(file.FileName).Length > 4 * 1024 * 1024) throw new FormatException("Файл импорта больше 4 МБ.");
            string text = File.ReadAllText(file.FileName, new UTF8Encoding(false, true));
            await ReviewAndApplyImportAsync(text);
        }
        catch (Exception) { Toast("Не удалось импортировать файл. Проверьте формат экспорта и параметры серверов.", Warning); }
    }

    private async Task ImportQrAsync(string source)
    {
        try
        {
            string[] codes;
            if (source == "file")
            {
                var file = new OpenFileDialog { Filter = "Изображения QR|*.png;*.jpg;*.jpeg;*.bmp" };
                if (file.ShowDialog(this) != true) return;
                codes = await Task.Run(() => QrImportService.ReadFile(file.FileName));
            }
            else if (source == "clipboard") codes = QrImportService.ReadClipboard();
            else
            {
                try
                {
                    Hide(); await Task.Delay(180);
                    using (var region = QrScreenCapture.SelectRegion())
                    {
                        if (region == null) return;
                        codes = QrImportService.Decode(region);
                    }
                }
                finally { Show(); Activate(); }
            }
            string code = ChooseQr(codes);
            if (code != null) await ReviewAndApplyImportAsync(code);
        }
        catch (Exception) { Toast("QR не удалось прочитать или импортировать. Выберите чёткое изображение с полным кодом поддерживаемого формата.", Warning); }
    }

    private string ChooseQr(string[] values)
    {
        string result = null;
        var list = new ListBox { Margin = new Thickness(16), SelectedIndex = 0 };
        foreach (string code in values)
        {
            string label = code.StartsWith("NOVA-ID1:") ? "Зашифрованный перенос NOVA" : Uri.TryCreate(code, UriKind.Absolute, out var uri) ? uri.Scheme + " · " + uri.Host : "Неизвестный формат";
            var item = new ListBoxItem { Content = label, Tag = code, Padding = new Thickness(12) }; list.Items.Add(item);
        }
        list.SelectedIndex = 0;
        var root = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(16) };
        var cancel = new Button { Content = "Отмена", IsCancel = true, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
        var proceed = new Button { Content = "Продолжить импорт", Padding = new Thickness(16, 8, 16, 8) };
        actions.Children.Add(cancel); actions.Children.Add(proceed); DockPanel.SetDock(actions, Dock.Bottom); root.Children.Add(actions); root.Children.Add(list);
        var window = new Window { Owner = this, Title = "Найдено QR-кодов: " + values.Length + " — выберите содержимое для импорта", Width = 540, Height = 360, Content = root, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        cancel.Click += delegate { window.DialogResult = false; };
        proceed.Click += delegate { if (list.SelectedItem is ListBoxItem item) { result = (string)item.Tag; window.DialogResult = true; } };
        list.MouseDoubleClick += delegate { if (list.SelectedItem is ListBoxItem item) { result = (string)item.Tag; window.DialogResult = true; } };
        list.KeyDown += (s, e) => { if (e.Key == Key.Escape) window.DialogResult = false; if (e.Key == Key.Enter && list.SelectedItem is ListBoxItem item) { result = (string)item.Tag; window.DialogResult = true; } };
        window.ShowDialog(); return result;
    }
}
