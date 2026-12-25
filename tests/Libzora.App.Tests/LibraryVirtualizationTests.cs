using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Libzora.Core;
using SkiaSharp;
using Xunit;

namespace Libzora.Ui.Tests;

public sealed partial class SettingsTests
{
    [Fact]
    public Task SwitchingLibraryViewsKeepsCoversAndCloudOnlyBooksVisible() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var coverPath = Path.Combine(scope.Paths.Data, "switch-cover.png");
        using (var bitmap = new SKBitmap(32, 48))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.CornflowerBlue);
            using var stream = File.Create(coverPath);
            bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        }

        var cards = Enumerable.Range(0, 24).Select(index => new BookCardViewModel(new Book
        {
            Id = Guid.NewGuid(), Title = $"Switch book {index}", Authors = "Test",
            CoverPath = "switch-cover.png",
            Files = [new BookFile { Id = Guid.NewGuid(), Format = "epub", RelativePath = $"missing-{index}.epub" }]
        }, scope.Paths.Data)).ToArray();
        cards[1].SetSyncStatus(BookSyncStatus.NotDownloaded);
        cards[^1].SetSyncStatus(BookSyncStatus.NotDownloaded);
        foreach (var card in cards) scope.Window.ViewModel.Books.Add(card);
        scope.Window.ViewModel.ShelfBooks.ReplaceAll(cards);
        await Render();
        await Until(() => cards[1].CoverImage is not null);

        scope.Get<MenuItem>("LibraryListViewMenuItem").RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Render();
        var list = scope.Get<ListBox>("BookList");
        Assert.Contains(cards[1], list.ItemsSource!.Cast<object>());
        var cloudRow = Assert.Single(list.GetVisualDescendants().OfType<Border>(),
            row => row.Classes.Contains("bookRow") && ReferenceEquals(row.DataContext, cards[1]));
        Assert.True(cloudRow.IsEffectivelyVisible);
        Assert.True(cards[1].SyncNotDownloadedVisibility);
        await Until(() => cards[1].CoverImage is not null);

        var listViewer = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
        listViewer.Offset = new Vector(0, listViewer.Extent.Height);
        await Render();
        var lastCloudRow = Assert.Single(list.GetVisualDescendants().OfType<Border>(),
            row => row.Classes.Contains("bookRow") && ReferenceEquals(row.DataContext, cards[^1]));
        Assert.True(lastCloudRow.IsEffectivelyVisible);
        Assert.True(cards[^1].SyncNotDownloadedVisibility);
        await Until(() => cards[^1].CoverImage is not null);
        scope.Get<Button>("LibraryViewToggleButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Render();
        scope.Get<Button>("LibraryViewToggleButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Render();
        var grid = scope.Get<ListBox>("BookGrid");
        var visibleCards = grid.GetVisualDescendants().OfType<Grid>()
            .Where(control => control.Width == 154 && control.DataContext is BookCardViewModel)
            .Select(control => (BookCardViewModel)control.DataContext!).Distinct().ToArray();
        Assert.NotEmpty(visibleCards);
        await Until(() => visibleCards.All(card => card.CoverImage is not null));
        Assert.Contains(cards[1], visibleCards);
        var gridCard = Assert.Single(grid.GetVisualDescendants().OfType<Grid>(),
            control => control.Width == 154 && ReferenceEquals(control.DataContext, cards[1]));
        Assert.Contains(gridCard.GetVisualDescendants().OfType<Image>(), image => ReferenceEquals(image.Source, cards[1].CoverImage));
    });

    [Fact]
    public Task LibraryRefreshKeepsCardSelectionAndCoverAndShowsAsyncDetailCover() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var id = Guid.NewGuid();
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={scope.Paths.Database}");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO Books(Id,Title,Authors,CreatedAt,UpdatedAt) VALUES($id,'Cache book','Author',$time,$time);";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
        await scope.Window.ViewModel.RefreshViewAsync();
        var card = Assert.Single(scope.Window.ViewModel.Books);
        scope.Get<ListBox>("BookGrid").SelectedItem = card;
        await Render();
        await card.CoverLoadingTask;
        var image = Assert.IsAssignableFrom<Avalonia.Media.Imaging.Bitmap>(card.CoverImage);
        Assert.Same(image, scope.Get<Image>("DetailCoverImage").Source);
        await scope.Window.ViewModel.RefreshViewAsync();
        Assert.Same(card, Assert.Single(scope.Window.ViewModel.Books));
        Assert.True(card.IsSelected);
        Assert.Same(image, card.CoverImage);
        command.CommandText = "UPDATE Books SET Title='New cover title';";
        await command.ExecuteNonQueryAsync();
        await scope.Window.ViewModel.RefreshViewAsync();
        await card.CoverLoadingTask;
        Assert.NotSame(image, card.CoverImage);
        Assert.Equal("New cover title", card.Title);
        Assert.Same(card.CoverImage, scope.Get<Image>("DetailCoverImage").Source);
    });

    [Fact]
    public Task LibraryRefreshAndReorderKeepVisibleNonSelectedCoversWithoutBlankFlash() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var coverPath = Path.Combine(scope.Paths.Data, "sync-flicker-cover.png");
        using (var bitmap = new SKBitmap(32, 48))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.SteelBlue);
            using var stream = File.Create(coverPath);
            bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        }

        var titles = new[] { "Alpha Chronicle", "Beta Almanac", "Gamma Treatise" };
        var authors = new[] { "Author A", "Author B", "Author C" };
        var now = DateTimeOffset.UtcNow;
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={scope.Paths.Database}");
        await connection.OpenAsync();
        for (var i = 0; i < ids.Length; i++)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO Books(Id,Title,Authors,CoverPath,CreatedAt,UpdatedAt) VALUES($id,$title,$author,'sync-flicker-cover.png',$time,$time);";
            insert.Parameters.AddWithValue("$id", ids[i].ToString());
            insert.Parameters.AddWithValue("$title", titles[i]);
            insert.Parameters.AddWithValue("$author", authors[i]);
            insert.Parameters.AddWithValue("$time", now.AddMinutes(-i).ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        await scope.Window.ViewModel.RefreshAsync();
        await Render();
        Assert.Equal(3, scope.Window.ViewModel.ShelfBooks.Count);
        var card0 = scope.Window.ViewModel.ShelfBooks[0];
        var card1 = scope.Window.ViewModel.ShelfBooks[1];
        var card2 = scope.Window.ViewModel.ShelfBooks[2];
        await Task.WhenAll(card0.CoverLoadingTask, card1.CoverLoadingTask, card2.CoverLoadingTask);
        await Until(() => card0.CoverImage is not null && card1.CoverImage is not null && card2.CoverImage is not null);

        var cover1 = card1.CoverImage!;
        var cover2 = card2.CoverImage!;
        scope.Get<ListBox>("BookGrid").SelectedItem = card0;
        await Render();

        var shelfResets = 0;
        scope.Window.ViewModel.ShelfBooks.CollectionChanged += (_, _) => shelfResets++;
        var blankObserved = false;
        void WatchCover(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(BookCardViewModel.CoverImage)
                && sender is BookCardViewModel watched
                && watched.CoverImage is null)
            {
                blankObserved = true;
            }
        }
        card1.PropertyChanged += WatchCover;
        card2.PropertyChanged += WatchCover;

        // 1. Unchanged order refresh (typical after sync updates annotations/progress)
        // must not reset ShelfBooks or unload any non-selected cover.
        await scope.Window.ViewModel.RefreshAsync();
        await Render();
        Assert.Equal(0, shelfResets);
        Assert.False(blankObserved);
        Assert.Same(cover1, card1.CoverImage);
        Assert.Same(cover2, card2.CoverImage);

        // 2. Genuine reorder (sync bumped another book's UpdatedAt) resets the
        // shelf, but deferred cover unloading must preserve every visible cover
        // across the relayout without flashing null.
        using (var reorder = connection.CreateCommand())
        {
            reorder.CommandText = "UPDATE Books SET UpdatedAt=$time WHERE Id=$id;";
            reorder.Parameters.AddWithValue("$id", card2.Book.Id.ToString());
            reorder.Parameters.AddWithValue("$time", now.AddMinutes(5).ToString("O"));
            await reorder.ExecuteNonQueryAsync();
        }
        await scope.Window.ViewModel.RefreshAsync();
        await Render();
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
        Assert.Equal(1, shelfResets);
        Assert.Same(card2, scope.Window.ViewModel.ShelfBooks[0]);
        Assert.False(blankObserved);
        Assert.Same(cover1, card1.CoverImage);
        Assert.Same(cover2, card2.CoverImage);

        // 3. Cover metadata reload (title change) must swap in-place without
        // clearing CoverImage to null first.
        using (var rename = connection.CreateCommand())
        {
            rename.CommandText = "UPDATE Books SET Title='Sync book 2 renamed', UpdatedAt=$time WHERE Id=$id;";
            rename.Parameters.AddWithValue("$id", card2.Book.Id.ToString());
            rename.Parameters.AddWithValue("$time", now.AddMinutes(6).ToString("O"));
            await rename.ExecuteNonQueryAsync();
        }
        await scope.Window.ViewModel.RefreshAsync();
        await card2.CoverLoadingTask;
        await Render();
        Assert.False(blankObserved);
        Assert.NotNull(card2.CoverImage);
        Assert.NotSame(cover2, card2.CoverImage);
    });

    [Fact]
    public Task LibraryGridRealizesOnlyTheViewportAndLoadsCoversOnDemand() => Run(async () =>
    {
        await using var scope = await TestWindow.Create();
        var coverPath = Path.Combine(scope.Paths.Data, "virtualized-cover.png");
        using (var bitmap = new SKBitmap(32, 48))
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(58, 60, 54));
            using var stream = File.Create(coverPath);
            bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        }

        var cards = Enumerable.Range(0, 240)
            .Select(index => new BookCardViewModel(new Book
            {
                Id = Guid.NewGuid(),
                Title = $"Virtualized {index}",
                Authors = "Layout test",
                CoverPath = "virtualized-cover.png",
                Files = [new BookFile
                {
                    Id = Guid.NewGuid(),
                    BookId = Guid.NewGuid(),
                    Format = "epub",
                    RelativePath = $"virtualized-{index}.epub"
                }]
            }, scope.Paths.Data))
            .ToArray();

        try
        {
            foreach (var card in cards)
                scope.Window.ViewModel.Books.Add(card);
            // The grid binds to the shelf projection, not the full book collection.
            scope.Window.ViewModel.ShelfBooks.ReplaceAll(cards);
            await Render();

            await Until(() => cards.Any(card => card.CoverImage is not null));
            var grid = scope.Get<ListBox>("BookGrid");
            var panel = Assert.Single(grid.GetVisualDescendants().OfType<VirtualizingWrapPanel>());
            Assert.InRange(panel.RealizedCount, 1, cards.Length - 1);
            Assert.InRange(cards.Count(card => card.CoverImage is not null), 1, cards.Length - 1);

            var viewer = Assert.Single(grid.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.True(viewer.Extent.Height > viewer.Viewport.Height);
            var first = panel.FirstRealizedIndex;
            viewer.Offset = new Vector(0, viewer.Extent.Height);
            await Render();

            Assert.True(panel.FirstRealizedIndex > first);
            Assert.InRange(panel.RealizedCount, 1, cards.Length - 1);
        }
        finally
        {
            foreach (var card in cards)
                card.Dispose();
        }
    });
}
