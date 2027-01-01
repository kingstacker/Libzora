using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    public Task EnglishLibraryAndZenLabelsFitNarrowWindows(double scale) => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        await SeedLayoutLibrary(scope);
        var window = scope.Window;
        window.SetRenderScaling(scale);
        window.Width = 1024;
        window.Height = 664;
        var app = (Libzora.App)Application.Current!;
        app.ApplyLanguage("en-US");
        try
        {
            await Until(() => !window.ViewModel.IsBusy);
            scope.Get<Button>("FilterButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Render();
            foreach (var id in new[] { "CategoryFilterBox", "ReadingStatusFilterBox", "FavoritesFilterBox" })
            {
                var box = scope.Get<ComboBox>(id);
                var placeholder = box.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Name == "PlaceholderTextBlock");
                AssertLabelFits(placeholder);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(box)));
            }

            scope.Get<ListBox>("BookGrid").SelectedItem = window.ViewModel.Books[0];
            var detail = scope.Get<Border>("LibraryDetailPane");
            await Until(() => detail.IsVisible);
            await Render();
            var remove = detail.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("detailDelete"));
            AssertLabelFits(remove.GetVisualDescendants().OfType<TextBlock>().Single());

            scope.Get<Control>("LibraryRoot").IsVisible = false;
            scope.Get<Control>("ReaderRoot").IsVisible = true;
            scope.Call("ApplyReaderPanelLayout");
            var popup = scope.Get<Popup>("ReaderZenControlsPopup");
            var toggle = scope.Get<Button>("ReaderZenPopupTocButton");
            var label = scope.Get<TextBlock>("ReaderZenPopupTocText");
            popup.IsOpen = true;
            string? previous = null;
            foreach (var visible in new[] { false, true })
            {
                scope.Set("_readerTocMinimal", visible);
                scope.Call("UpdateReaderZenTocToggle");
                await Render();
                AssertLabelFits(label);
                Assert.NotEqual(previous, label.Text);
                Assert.Contains("table of contents", AutomationProperties.GetName(toggle));
                previous = label.Text;
            }
            popup.IsOpen = false;
        }
        finally
        {
            app.ApplyLanguage("zh-CN");
        }

        static void AssertLabelFits(TextBlock label)
        {
            Assert.True(label.IsEffectivelyVisible);
            Assert.False(string.IsNullOrWhiteSpace(label.Text));
            // Measure without the template constraint: a clipped TextBlock may still report one line.
            var natural = new TextBlock
            {
                Text = label.Text, FontFamily = label.FontFamily, FontSize = label.FontSize,
                FontWeight = label.FontWeight, FontStyle = label.FontStyle
            };
            natural.Measure(Size.Infinity);
            Assert.True(natural.DesiredSize.Width <= label.Bounds.Width + 1,
                $"{label.Text}: needs {natural.DesiredSize.Width} DIP, only {label.Bounds.Width} available.");
        }
    });
}
