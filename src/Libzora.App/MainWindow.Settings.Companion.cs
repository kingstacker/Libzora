using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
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
    private long _companionTotalReadingSeconds;
    private bool _readingCompanionInitialized;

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

        _selectedReadingCompanion = ReadingCompanionCatalog.Parse(
            WidgetSnapshotPublisher.ReadCompanionSelection(WidgetSharedRoot()));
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
        ReadingCompanionExpander.Tag = $"{effective.PickerName()} · {stage.StageTitle}";
        ReadingCompanionPreviewArtwork.CompanionId = effective.RawValue();
        ReadingCompanionPreviewName.Text = effective.PickerName();
        ReadingCompanionPreviewStage.Text = stage.StageTitle;
        ReadingCompanionPreviewHint.Text = stage.NextHint;
        ReadingCompanionDescriptionText.Text = T("所有小组件共用一个伙伴。切换角色时，阅读时长和成长进度都会保留。");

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
            var label = role.PickerName();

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
            ReloadMacWidgets();
            RefreshReadingCompanionSettingsUi();
            ShowSettingsSavedStatus();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowSettingsCapsule(T("操作失败"), 2400);
        }
    }
}
