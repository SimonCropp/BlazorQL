/// <summary>bUnit coverage for the tab strip's add, duplicate, and import buttons.</summary>
public class TabBarTests
{
    [Test]
    public async Task TheImportButtonRaisesOnImport()
    {
        await using var context = new BunitContext();
        var raised = 0;
        var cut = context.Render<TabBar>(_ => _
            .Add(_ => _.Store, Store())
            .Add(_ => _.OnImport, () => raised++));

        await cut.Find("[data-testid='tab-import']").ClickAsync();

        await Assert.That(raised).IsEqualTo(1);
    }

    /// <summary>
    /// Both labels carry the same text, as every other icon button in the IDE does — and it is the
    /// wording docs/features.md describes, so a drift here is a drift from the docs.
    /// </summary>
    [Test]
    public async Task TheImportButtonLabelsItselfForPointerAndScreenReaderAlike()
    {
        await using var context = new BunitContext();
        var cut = context.Render<TabBar>(_ => _
            .Add(_ => _.Store, Store()));
        var button = cut.Find("[data-testid='tab-import']");

        await Assert.That(button.GetAttribute("title")).IsEqualTo("Import request into a new tab");
        await Assert.That(button.GetAttribute("aria-label")).IsEqualTo("Import request into a new tab");
    }

    [Test]
    public async Task TheAddButtonStillRaisesOnAdd()
    {
        await using var context = new BunitContext();
        var raised = 0;
        var cut = context.Render<TabBar>(_ => _
            .Add(_ => _.Store, Store())
            .Add(_ => _.OnAdd, () => raised++));

        await cut.Find("[data-testid='tab-add']").ClickAsync();

        await Assert.That(raised).IsEqualTo(1);
    }

    [Test]
    public async Task TheDuplicateButtonRaisesOnDuplicate()
    {
        await using var context = new BunitContext();
        var raised = 0;
        var cut = context.Render<TabBar>(_ => _
            .Add(_ => _.Store, Store())
            .Add(_ => _.OnDuplicate, () => raised++));

        await cut.Find("[data-testid='tab-duplicate']").ClickAsync();

        await Assert.That(raised).IsEqualTo(1);
    }

    /// <summary>Both labels carry the same text, as they do on the strip's other buttons.</summary>
    [Test]
    public async Task TheDuplicateButtonLabelsItselfForPointerAndScreenReaderAlike()
    {
        await using var context = new BunitContext();
        var cut = context.Render<TabBar>(_ => _
            .Add(_ => _.Store, Store()));
        var button = cut.Find("[data-testid='tab-duplicate']");

        await Assert.That(button.GetAttribute("title")).IsEqualTo("Duplicate tab");
        await Assert.That(button.GetAttribute("aria-label")).IsEqualTo("Duplicate tab");
    }

    static TabStore Store()
    {
        var store = new TabStore();
        store.Add("query A { id }");
        return store;
    }
}
