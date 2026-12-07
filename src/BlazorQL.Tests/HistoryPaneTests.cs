/// <summary>bUnit coverage for the history pane over an in-memory-backed store.</summary>
public class HistoryPaneTests
{
    static HistoryStore BuildStore()
    {
        var store = new HistoryStore(new(new InMemoryStorageBackend()), _ => true);
        store.Record("{ first }", null, null, null);
        store.Record("{ second }", null, null, null);
        store.Record("{ third }", null, null, null);
        return store;
    }

    static IRenderedComponent<HistoryPane> Render(BunitContext context, HistoryStore store) =>
        context.Render<HistoryPane>(_ => _.Add(_ => _.Store, store));

    static IReadOnlyList<string> ItemTexts(IRenderedComponent<HistoryPane> cut) =>
        [.. cut.FindAll("[data-testid='history-item']").Select(_ => _.TextContent)];

    [Test]
    public async Task ItemsRenderNewestFirst()
    {
        await using var context = new BunitContext();
        var cut = Render(context, BuildStore());

        string[] expected = ["{ third }", "{ second }", "{ first }"];
        await Assert.That(ItemTexts(cut)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task FavoritesRenderFirst()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        // Favorite the oldest item; it moves to the top block.
        store.ToggleFavorite(store.Items[2]);
        var cut = Render(context, store);

        string[] expected = ["{ first }", "{ third }", "{ second }"];
        await Assert.That(ItemTexts(cut)).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(cut.FindAll(".blazorql-history-spacer")).Count().IsEqualTo(1);
    }

    [Test]
    public async Task SelectRaisesTheItem()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        HistoryItem? selected = null;
        var cut = context.Render<HistoryPane>(_ => _
            .Add(_ => _.Store, store)
            .Add(_ => _.OnSelect, item => selected = item));

        await cut.FindAll("[data-testid='history-item']")[0].ClickAsync();
        await Assert.That(selected).IsSameReferenceAs(store.Items[0]);
    }

    [Test]
    public async Task LabelEditCommitsOnEnter()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        var cut = Render(context, store);

        await cut.FindAll("[aria-label='Edit label']")[0].ClickAsync();
        var input = cut.Find("[data-testid='history-label-input']");
        await input.InputAsync("Renamed");
        await input.KeyDownAsync("Enter");

        await Assert.That(store.Items[0].Label).IsEqualTo("Renamed");
        await Assert.That(ItemTexts(cut)[0]).IsEqualTo("Renamed");
    }

    [Test]
    public async Task LabelEditCancelsOnEscape()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        var cut = Render(context, store);

        await cut.FindAll("[aria-label='Edit label']")[0].ClickAsync();
        var input = cut.Find("[data-testid='history-label-input']");
        await input.InputAsync("Abandoned");
        await input.KeyDownAsync("Escape");

        await Assert.That(store.Items[0].Label).IsNull();
        await Assert.That(ItemTexts(cut)[0]).IsEqualTo("{ third }");
    }

    [Test]
    public async Task SearchFiltersCaseInsensitively()
    {
        await using var context = new BunitContext();
        var cut = Render(context, BuildStore());

        await cut.Find("[data-testid='history-search']").InputAsync("SECOND");
        string[] expected = ["{ second }"];
        await Assert.That(ItemTexts(cut)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task FavoriteToggleMovesTheItem()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        var cut = Render(context, store);

        await cut.FindAll("[aria-label='Add favorite']")[1].ClickAsync();
        await Assert.That(store.Favorites[0].Query).IsEqualTo("{ second }");
        await Assert.That(ItemTexts(cut)[0]).IsEqualTo("{ second }");
    }

    [Test]
    public async Task DeleteRemovesTheItem()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        var cut = Render(context, store);

        await cut.FindAll("[aria-label='Delete from history']")[0].ClickAsync();
        string[] expected = ["{ second }", "{ first }"];
        await Assert.That(ItemTexts(cut)).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ClearDisablesWhenEmpty()
    {
        await using var context = new BunitContext();
        var store = BuildStore();
        var cut = Render(context, store);

        var clear = cut.Find("[data-testid='history-clear']");
        await Assert.That(clear.HasAttribute("disabled")).IsFalse();

        await clear.ClickAsync();
        await Assert.That(store.Items).IsEmpty();
        await Assert.That(cut.Find("[data-testid='history-clear']").HasAttribute("disabled")).IsTrue();
    }
}
