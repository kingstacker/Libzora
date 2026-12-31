using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System.Text.Json;
using Libzora.Core;
using Libzora.Infrastructure;

namespace Libzora;

/// <summary>
/// macOS Reading Companion settings panel in General Settings. Shares the exact
/// companion.txt and companion-perks.txt contract with the macOS WidgetKit
/// extension so desktop widgets mirror iOS.
/// </summary>
public partial class MainWindow
{
    private ReadingCompanionRole _selectedReadingCompanion = ReadingCompanionRole.Tree;
    private readonly Dictionary<ReadingCompanionRole, string> _companionAppearances = new();
    private long _companionTotalReadingSeconds;
    private bool _readingCompanionInitialized;
    private bool _companionNamesInitialized;
    private AccountStatus? _companionAccountStatus;
    private Dictionary<string, string> _companionNames = new(StringComparer.Ordinal);
    private long _companionStatusRevision;
    private bool _savingCompanionName;
    private ReadingCompanionRole? _renamingCompanionRole;
    private AccountChangeScope? _renameScope;
    private AccountRegion? _renameGuestRegion;
    private const string CompanionProjectionFile = "companion-account-names.json";


    private bool IsMacCompanionPerksUnlocked =>
        _macCompanionPerksDeadline is { } deadline && deadline > DateTimeOffset.UtcNow;

    internal void InitializeReadingCompanionSettings()
    {
        if (ReadingCompanionExpander is null) return;
        var supported = IsReadingCompanionSupported;
        ReadingCompanionExpander.IsVisible = supported;
        if (!supported) return;

        if (!_readingCompanionInitialized)
        {
            _readingCompanionInitialized = true;
            BuildReadingCompanionOptions();
        }

        if (!_companionNamesInitialized)
        {
            _companionNamesInitialized = true;
            _modules.Accounts.Service.StatusChanged += OnCompanionAccountChanged;
            Closed += (_, _) => _modules.Accounts.Service.StatusChanged -= OnCompanionAccountChanged;
            // Do not expose a previous login's widget names while loading the session.
            SetCompanionNameIdentity(null);
            _ = RefreshCompanionIdentityAsync();
        }

        var root = WidgetSharedRoot();
        _selectedReadingCompanion = ReadingCompanionCatalog.Parse(WidgetSnapshotPublisher.ReadCompanionSelection(root));
        foreach (var role in ReadingCompanionCatalog.All.Where(r => r.Appearances().Count > 0))
        {
            var path = root is null ? null : Path.Combine(root, AppearanceFileName(role));
            try
            {
                _companionAppearances[role] = role.PortraitId(File.Exists(path) ? File.ReadAllText(path!) : null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _companionAppearances[role] = role.RawValue();
            }
        }
        RefreshReadingCompanionSettingsUi();
    }

    private void BuildReadingCompanionOptions()
    {
        ReadingCompanionOptionsPanel.Children.Clear();
        foreach (var role in ReadingCompanionCatalog.All)
        {
            var artwork = new ReadingCompanionArtworkView
            {
                CompanionId = role.RawValue(),
                Width = 52,
                Height = 52,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var nameText = new TextBlock
            {
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var badgeIcon = new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.6,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                IsHitTestVisible = false,
                IsVisible = false
            };

            var artworkHost = new Grid
            {
                Width = 60,
                Height = 58,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            artworkHost.Children.Add(artwork);
            artworkHost.Children.Add(badgeIcon);

            var body = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            body.Children.Add(artworkHost);
            body.Children.Add(nameText);

            var button = new Button
            {
                Name = $"ReadingCompanionOption_{role.RawValue()}",
                Tag = role,
                Width = 104,
                MinWidth = 96,
                MinHeight = 88,
                Padding = new Thickness(8, 8),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = body
            };
            button.Classes.Add("quiet");
            button.Click += ReadingCompanionOption_Click;
            ReadingCompanionOptionsPanel.Children.Add(button);
        }
    }

    internal async Task RefreshReadingCompanionStatsAsync()
    {
        if (!IsReadingCompanionSupported) return;
        try
        {
            var dashboard = await _readerData.GetReadingDashboardAsync(
                recentLimit: 1,
                cancellationToken: _lifetimeCancellation.Token,
                dayCount: 1);
            _companionTotalReadingSeconds = Math.Max(0, dashboard.TotalSeconds);
            RefreshReadingCompanionSettingsUi();
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    internal void RefreshReadingCompanionSettingsUi()
    {
        if (ReadingCompanionExpander is null) return;
        var supported = IsReadingCompanionSupported;
        ReadingCompanionExpander.IsVisible = supported;
        if (!supported) return;

        if (!_readingCompanionInitialized)
        {
            _readingCompanionInitialized = true;
            BuildReadingCompanionOptions();
        }

        var memberUnlocked = IsMacCompanionPerksUnlocked;
        var effective = _selectedReadingCompanion.Effective(memberUnlocked);
        var stage = ReadingCompanionCatalog.ResolveStage(effective, _companionTotalReadingSeconds);

        ReadingCompanionExpander.Header = T("阅读伙伴");
        ReadingCompanionExpander.Tag = $"{CompanionDisplayName(effective)} · {stage.StageTitle}";
        ReadingCompanionCurrentName.Text = CompanionDisplayName(effective);
        ReadingCompanionStageTitle.Text = stage.StageTitle;
        ReadingCompanionStageHint.Text = stage.NextHint;
        ReadingCompanionCurrentArtwork.CompanionId = effective.RawValue();
        ReadingCompanionCurrentArtwork.AppearanceId = _companionAppearances.GetValueOrDefault(effective);
        ReadingCompanionCurrentArtwork.StageIndex = stage.Index;
        RefreshCompanionAppearances(effective);
        ReadingCompanionRenameButton.Content = T("重命名");
        ReadingCompanionRenameButton.IsEnabled = CanRenameCompanion(effective) && !_savingCompanionName;
        ReadingCompanionSaveNameButton.Content = T("保存");
        ReadingCompanionResetNameButton.Content = T("恢复默认");
        ReadingCompanionCancelNameButton.Content = T("取消");
        ReadingCompanionRenameHint.Text = T("最多16个字符，留空可恢复默认名称");
        if (_renamingCompanionRole is { } renameRole)
        {
            if (renameRole != effective || !CanRenameCompanion(renameRole)) CloseReadingCompanionRename();
            ReadingCompanionSaveNameButton.IsEnabled = !_savingCompanionName && CanRenameCompanion(renameRole);
            ReadingCompanionResetNameButton.IsEnabled = ReadingCompanionSaveNameButton.IsEnabled;
            ReadingCompanionNameBox.IsEnabled = !_savingCompanionName;
        }
        ToolTip.SetTip(ReadingCompanionExpander, OperatingSystem.IsMacOS()
            ? T("所有小组件共用一个伙伴。切换角色时，阅读时长和成长进度都会保留。")
            : T("可为阅读伙伴设置自定义名称，登录后会随账号同步到其他设备。"));

        var inkBrush = AppAppearanceResources.GetBrush("InkBrush");
        var mutedBrush = AppAppearanceResources.GetBrush("MutedInkBrush");
        var hairlineBrush = AppAppearanceResources.GetBrush("HairlineBrush");
        var paperBrush = AppAppearanceResources.GetBrush("PaperBrush");
        var softHoverBrush = AppAppearanceResources.GetBrush("SoftHoverBrush");
        var checkGeometry = Geometry.Parse("M 4,12 L 9.5,17.5 L 20,6.5");
        var lockGeometry = Geometry.Parse("M 7,11 V 8 A 5,5 0 0 1 17,8 V 11 M 5,11 H 19 V 20 H 5 Z");

        foreach (var child in ReadingCompanionOptionsPanel.Children)
        {
            if (child is not Button { Tag: ReadingCompanionRole role } button) continue;
            var isLocked = role.IsMemberRole() && !memberUnlocked;
            var isSelected = effective == role;
            var label = isLocked ? role.PickerName() : CompanionDisplayName(role);

            button.IsEnabled = !isLocked;
            button.Opacity = isLocked ? 0.55 : 1.0;
            button.BorderBrush = isSelected ? inkBrush : hairlineBrush;
            button.BorderThickness = new Thickness(isSelected ? 1.5 : 1);
            button.Background = isSelected ? softHoverBrush : paperBrush;
            AutomationProperties.SetName(button, label);
            ToolTip.SetTip(button, isLocked ? T("需要试用会员或永久会员。") : label);

            if (button.Content is StackPanel body && body.Children.Count >= 2)
            {
                if (body.Children[0] is Grid artworkHost && artworkHost.Children.Count >= 2
                    && artworkHost.Children[1] is Avalonia.Controls.Shapes.Path badge)
                {
                    if (artworkHost.Children[0] is ReadingCompanionArtworkView artwork)
                        artwork.AppearanceId = _companionAppearances.GetValueOrDefault(role);
                    if (isLocked)
                    {
                        badge.Data = lockGeometry;
                        badge.Stroke = mutedBrush;
                        badge.IsVisible = true;
                    }
                    else if (isSelected)
                    {
                        badge.Data = checkGeometry;
                        badge.Stroke = inkBrush;
                        badge.IsVisible = true;
                    }
                    else
                    {
                        badge.IsVisible = false;
                    }
                }
                if (body.Children[1] is TextBlock nameBlock)
                {
                    nameBlock.Text = label;
                    nameBlock.Foreground = isLocked ? mutedBrush : inkBrush;
                    nameBlock.FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal;
                }
            }
        }
    }

    private static string AppearanceFileName(ReadingCompanionRole role) => $"companion-{role.RawValue()}-appearance.txt";

    private void RefreshCompanionAppearances(ReadingCompanionRole role)
    {
        var options = role.Appearances();
        ReadingCompanionAppearancePanel.IsVisible = options.Count != 0;
        if (options.Count == 0) return;

        var selected = role.PortraitId(_companionAppearances.GetValueOrDefault(role));
        ReadingCompanionAppearanceTitle.Text = $"{T("外观")} · {ReadingCompanionCatalog.AppearanceName(selected)}";
        var panel = ReadingCompanionAppearances;
        if (!Equals(panel.Tag, role))
        {
            panel.Children.Clear();
            panel.Tag = role;
            foreach (var id in options)
            {
                var button = new Button
                {
                    Name = "ReadingCompanionAppearance_" + id.Replace('-', '_'),
                    Tag = id, Width = 58, Height = 58, Padding = new Thickness(2),
                    CornerRadius = new CornerRadius(8),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Content = new ReadingCompanionArtworkView
                    {
                        CompanionId = role.RawValue(), AppearanceId = id, Width = 50, Height = 50
                    }
                };
                button.Classes.Add("quiet");
                button.Click += (_, _) => ChooseCompanionAppearance(role, id);
                panel.Children.Add(button);
            }
        }
        foreach (var button in panel.Children.OfType<Button>())
        {
            var id = (string)button.Tag!;
            var active = id == selected;
            var title = ReadingCompanionCatalog.AppearanceName(id);
            ToolTip.SetTip(button, title);
            AutomationProperties.SetName(button, title);
            button.BorderBrush = AppAppearanceResources.GetBrush(active ? "InkBrush" : "HairlineBrush");
            button.BorderThickness = new Thickness(active ? 1.5 : 1);
            button.Background = AppAppearanceResources.GetBrush(active ? "SoftHoverBrush" : "PaperBrush");
        }
    }

    private void ChooseCompanionAppearance(ReadingCompanionRole role, string id)
    {
        if (role != _selectedReadingCompanion.Effective(IsMacCompanionPerksUnlocked)
            || !role.Appearances().Contains(id) || id == _companionAppearances.GetValueOrDefault(role)) return;
        if (WidgetSharedRoot() is not { } root)
        {
            ShowSettingsCapsule(T("操作失败"), 2400);
            return;
        }
        try
        {
            WriteCompanionFile(Path.Combine(root, AppearanceFileName(role)), id);
            _companionAppearances[role] = id;
            ReloadMacWidgets();
            RefreshReadingCompanionSettingsUi();
            ShowSettingsSavedStatus();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowSettingsCapsule(T("操作失败"), 2400);
        }
    }

    private void ReadingCompanionOption_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ReadingCompanionRole role }) return;
        if (role.IsMemberRole() && !IsMacCompanionPerksUnlocked) return;
        var effective = _selectedReadingCompanion.Effective(IsMacCompanionPerksUnlocked);
        if (role == effective) return;

        var sharedRoot = WidgetSharedRoot();
        if (string.IsNullOrWhiteSpace(sharedRoot))
        {
            ShowSettingsCapsule(T("操作失败"), 2400);
            return;
        }

        try
        {
            WidgetSnapshotPublisher.WriteCompanionSelection(sharedRoot, role.RawValue());
            _selectedReadingCompanion = role;
            CloseReadingCompanionRename();
            ReloadMacWidgets();
            RefreshReadingCompanionSettingsUi();
            ShowSettingsSavedStatus();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowSettingsCapsule(T("操作失败"), 2400);
        }
    }
    private string CompanionDisplayName(ReadingCompanionRole role) =>
        _companionNames.GetValueOrDefault(role.RawValue()) ?? role.PickerName();

    private AccountChangeScope? CompanionScope(AccountStatus? status) =>
        status is { User: { } user, RequiresDataRestart: false, ExpiresAt: { } expires }
        && expires > DateTimeOffset.UtcNow && status.Region == _modules.DataRegion
            ? new AccountChangeScope(user.Id, status.Region, status.ServerUrl, status.SessionGeneration)
            : null;

    private AccountRegion? CompanionGuestRegion(AccountStatus? status) =>
        status is { User: null, RequiresDataRestart: false } && status.Region == _modules.DataRegion
            ? status.Region : null;

    private bool CanRenameCompanion(ReadingCompanionRole role)
    {
        var scope = CompanionScope(_companionAccountStatus);
        if (role.IsMemberRole())
            return scope is not null && scope == CompanionScope(_syncAccountStatus) && IsMacCompanionPerksUnlocked;
        return scope is not null || CompanionGuestRegion(_companionAccountStatus) is not null;
    }

    private string? GuestNamesPath(AccountRegion region) => WidgetSharedRoot() is { } root
        ? Path.Combine(root, $"companion-guest-names-{region}.json") : null;

    private static Dictionary<string, string> CanonicalCompanionNames(IDictionary<string, string>? values)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (values is null) return result;
        foreach (var (role, value) in values)
        {
            if (!CompanionNames.IsRole(role)) continue;
            try
            {
                if (CompanionNames.Normalize(value) is { } name) result[role] = name;
            }
            catch (ArgumentException) { }
        }
        return result;
    }

    private static Dictionary<string, string> ReadCompanionNames(string? path)
    {
        if (path is null || !File.Exists(path)) return new(StringComparer.Ordinal);
        return CanonicalCompanionNames(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)));
    }

    private static bool WriteCompanionNames(string path, Dictionary<string, string> names)
    {
        var json = JsonSerializer.Serialize(names);
        // Do not read the previous projection into application state; it is display-only.
        if (File.Exists(path) && File.ReadAllText(path) == json) return false;
        WriteCompanionFile(path, json);
        return true;
    }

    private static void WriteCompanionFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private bool ProjectCompanionNames()
    {
        if (!OperatingSystem.IsMacOS() && WidgetSharedRootOverrideForTest is null) return true;
        if (WidgetSharedRoot() is not { } root) return false;
        var path = Path.Combine(root, CompanionProjectionFile);
        try
        {
            if (WriteCompanionNames(path, _companionNames)) ReloadMacWidgets();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Best effort fail-closed rather than leave another account's names visible.
            try { File.Delete(path); ReloadMacWidgets(); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private void OnCompanionAccountChanged(object? sender, AccountStatus status)
    {
        // AccountService raises this under its lock. Read only after dispatch.
        Dispatcher.UIThread.Post(() => _ = RefreshCompanionIdentityAsync());
    }

    private async Task RefreshCompanionIdentityAsync()
    {
        if (_lifetimeCancellation.IsCancellationRequested) return;
        var revision = ++_companionStatusRevision;
        try
        {
            var status = await _modules.Accounts.Service.GetStatusAsync(cancellationToken: _lifetimeCancellation.Token);
            if (revision == _companionStatusRevision && !_lifetimeCancellation.IsCancellationRequested)
                SetCompanionNameIdentity(status);
        }
        catch (OperationCanceledException) when (_lifetimeCancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (revision == _companionStatusRevision && !_lifetimeCancellation.IsCancellationRequested)
                SetCompanionNameIdentity(null);
        }
    }

    internal void SetCompanionNameIdentity(AccountStatus? status)
    {
        if (CompanionScope(status) != CompanionScope(_companionAccountStatus)
            || CompanionGuestRegion(status) != CompanionGuestRegion(_companionAccountStatus))
        {
            CloseReadingCompanionRename();
            ResetAccountProfileRefreshCooldown();
        }

        _companionAccountStatus = status;
        if (CompanionScope(status) is not null)
            _companionNames = CanonicalCompanionNames(status!.User!.CompanionNames);
        else if (CompanionGuestRegion(status) is { } region)
        {
            try { _companionNames = ReadCompanionNames(GuestNamesPath(region)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            { _companionNames = new(StringComparer.Ordinal); }
        }
        else _companionNames = new(StringComparer.Ordinal);
        ProjectCompanionNames();
        RefreshReadingCompanionSettingsUi();
        UpdateOfficialCloudChangeListener();
    }

    private void ReadingCompanionRename_Click(object? sender, RoutedEventArgs e)
    {
        var role = _selectedReadingCompanion.Effective(IsMacCompanionPerksUnlocked);
        if (!CanRenameCompanion(role) || _savingCompanionName) return;
        _renamingCompanionRole = role;
        _renameScope = CompanionScope(_companionAccountStatus);
        _renameGuestRegion = CompanionGuestRegion(_companionAccountStatus);
        ReadingCompanionNameBox.Text = _companionNames.GetValueOrDefault(role.RawValue()) ?? string.Empty;
        ReadingCompanionNameBox.PlaceholderText = role.PickerName();
        AutomationProperties.SetName(ReadingCompanionNameBox, T("重命名"));
        ReadingCompanionNameError.IsVisible = false;
        ReadingCompanionRenamePanel.IsVisible = true;
        RefreshReadingCompanionSettingsUi();
        ReadingCompanionNameBox.Focus();
    }

    private void CloseReadingCompanionRename()
    {
        _renamingCompanionRole = null;
        _renameScope = null;
        _renameGuestRegion = null;
        ReadingCompanionRenamePanel.IsVisible = false;
        ReadingCompanionNameBox.Text = string.Empty;
        ReadingCompanionNameError.IsVisible = false;
    }

    private void ReadingCompanionCancelName_Click(object? sender, RoutedEventArgs e) => CloseReadingCompanionRename();

    private async void ReadingCompanionSaveName_Click(object? sender, RoutedEventArgs e) =>
        await SaveReadingCompanionNameAsync(ReadingCompanionNameBox.Text);

    private async void ReadingCompanionResetName_Click(object? sender, RoutedEventArgs e) =>
        await SaveReadingCompanionNameAsync(null);

    internal async Task SaveReadingCompanionNameAsync(string? raw)
    {
        if (_savingCompanionName || _renamingCompanionRole is not { } role || !CanRenameCompanion(role)) return;
        var scope = _renameScope;
        var guestRegion = _renameGuestRegion;
        bool SameEditor() => _renamingCompanionRole == role && _renameScope == scope && _renameGuestRegion == guestRegion;
        _savingCompanionName = true;
        ReadingCompanionNameError.IsVisible = false;
        RefreshReadingCompanionSettingsUi();
        try
        {
            var name = CompanionNames.Normalize(raw);
            // Never turn a stale logged-in draft into a guest or different account write.
            var status = await _modules.Accounts.Service.GetStatusAsync(cancellationToken: _lifetimeCancellation.Token);
            if (!SameEditor() || scope != CompanionScope(status) || guestRegion != CompanionGuestRegion(status)) return;
            if (!CanRenameCompanion(role)) return;
            if (scope is not null)
            {
                // A no-op doesn't need the network or count against profile-edit limits.
                if (status.User?.CompanionNames is { } existing
                    && existing.GetValueOrDefault(role.RawValue()) == name)
                {
                    SetCompanionNameIdentity(status);
                    CloseReadingCompanionRename();
                    return;
                }
                var permit = GetAccountNetworkPermit();
                permit.ThrowIfCancellationRequested();
                await _modules.Accounts.Service.UpdateCompanionNameAsync(role.RawValue(), name, scope, permit);
                await RefreshCompanionIdentityAsync();
            }
            else if (guestRegion is { } region && GuestNamesPath(region) is { } path)
            {
                var names = ReadCompanionNames(path);
                if (name is null) names.Remove(role.RawValue());
                else names[role.RawValue()] = name;
                WriteCompanionNames(path, names);
                _companionNames = names;
            }
            else throw new InvalidOperationException();
            if (SameEditor())
            {
                if (!ProjectCompanionNames()) throw new IOException();
                CloseReadingCompanionRename();
                ShowSettingsSavedStatus();
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (SameEditor() && !_lifetimeCancellation.IsCancellationRequested)
            {
                ReadingCompanionNameError.Text = error is AccountApiException { Code: "profile_changes_daily_limit" }
                    ? T("头像和伙伴名称每天合计最多修改 10 次，UTC 00:00 后可再试。")
                    : T("操作失败") + " · " + T("请重试");
                ReadingCompanionNameError.IsVisible = true;
            }
        }
        finally
        {
            _savingCompanionName = false;
            if (!_lifetimeCancellation.IsCancellationRequested) RefreshReadingCompanionSettingsUi();
        }
    }
}
