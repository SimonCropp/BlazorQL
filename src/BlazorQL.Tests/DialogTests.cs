/// <summary>bUnit coverage for the settings and short-keys dialogs.</summary>
public class DialogTests
{
    [Test]
    public async Task SettingsRendersAllThreeSections()
    {
        await using var context = new BunitContext();
        var cut = context.Render<SettingsDialog>();

        await Assert.That(cut.Find("[data-testid='settings-dialog']").GetAttribute("role")).IsEqualTo("dialog");
        await Assert.That(cut.Markup).Contains("Persist headers");
        await Assert.That(cut.Markup).Contains("so they survive a page reload");
        await Assert.That(cut.Markup).Contains("stored unencrypted");
        await Assert.That(cut.Markup).Contains("Theme");
        await Assert.That(cut.Markup).Contains("Clear storage");
    }

    [Test]
    public async Task PersistHeadersSectionHiddenWithoutHeadersEditor()
    {
        await using var context = new BunitContext();
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.ShowPersistHeaders, false));

        await Assert.That(cut.Markup).DoesNotContain("Persist headers");
        await Assert.That(cut.Markup).DoesNotContain("stored unencrypted");
    }

    [Test]
    public async Task ThemeSectionHiddenWhenForced()
    {
        await using var context = new BunitContext();
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.ShowTheme, false));

        await Assert.That(cut.FindAll("[data-testid='theme-system']")).IsEmpty();
        await Assert.That(cut.FindAll("[data-testid='theme-light']")).IsEmpty();
        await Assert.That(cut.FindAll("[data-testid='theme-dark']")).IsEmpty();
    }

    [Test]
    public async Task ThemeButtonsReportTheCurrentChoiceAndRaiseSelection()
    {
        await using var context = new BunitContext();
        Theme? selected = null;
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.Theme, Theme.Dark)
            .Add(_ => _.OnThemeSelected, theme => selected = theme));

        await Assert.That(cut.Find("[data-testid='theme-dark']").ClassList).Contains("blazorql-active");

        await cut.Find("[data-testid='theme-light']").ClickAsync();
        await Assert.That(selected).IsEqualTo(Theme.Light);
    }

    [Test]
    public async Task PersistHeadersButtonsRaiseTheChoice()
    {
        await using var context = new BunitContext();
        bool? persisted = null;
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.OnPersistHeadersChanged, value => persisted = value));

        await cut.Find("[data-testid='persist-headers-on']").ClickAsync();
        await Assert.That(persisted).IsTrue();

        await cut.Find("[data-testid='persist-headers-off']").ClickAsync();
        await Assert.That(persisted).IsFalse();
    }

    [Test]
    public async Task ClearDataFlipsToClearedAndDisables()
    {
        await using var context = new BunitContext();
        var cleared = false;
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.ClearStorageAction, () =>
            {
                cleared = true;
                return true;
            }));

        var button = cut.Find("[data-testid='clear-storage']");
        await Assert.That(button.TextContent).IsEqualTo("Clear data");

        await button.ClickAsync();
        await Assert.That(cleared).IsTrue();
        var after = cut.Find("[data-testid='clear-storage']");
        await Assert.That(after.TextContent).IsEqualTo("Cleared data");
        await Assert.That(after.HasAttribute("disabled")).IsTrue();
    }

    [Test]
    public async Task ClearDataReportsFailure()
    {
        await using var context = new BunitContext();
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.ClearStorageAction, () => false));

        await cut.Find("[data-testid='clear-storage']").ClickAsync();
        await Assert.That(cut.Find("[data-testid='clear-storage']").TextContent).IsEqualTo("Failed");
    }

    [Test]
    public async Task EscapeAndOverlayClickClose()
    {
        await using var context = new BunitContext();
        var closed = 0;
        var cut = context.Render<SettingsDialog>(_ => _
            .Add(_ => _.OnClose, () => closed++));

        await cut.Find(".blazorql-dialog-overlay").KeyDownAsync("Escape");
        await Assert.That(closed).IsEqualTo(1);

        await cut.Find(".blazorql-dialog-overlay").ClickAsync();
        await Assert.That(closed).IsEqualTo(2);

        await cut.Find(".blazorql-dialog-close").ClickAsync();
        await Assert.That(closed).IsEqualTo(3);
    }

    [Test]
    public async Task ShortKeysListsEveryDocumentedShortcut()
    {
        await using var context = new BunitContext();
        var cut = context.Render<ShortKeysDialog>();

        await Assert.That(cut.Find("[data-testid='shortkeys-dialog']").GetAttribute("role")).IsEqualTo("dialog");
        // Header row plus the nine shortcuts.
        await Assert.That(cut.FindAll(".blazorql-shortkeys-table tbody tr")).Count().IsEqualTo(9);
        foreach (var expected in (string[])
                 [
                     "Execute query",
                     "Prettify editors",
                     "Copy query",
                     "Merge fragments",
                     "Re-fetch schema",
                     "Open settings dialog",
                     "Search in editor",
                     "Open command palette",
                     "Search in documentation"
                 ])
        {
            await Assert.That(cut.Markup).Contains(expected);
        }

        await Assert.That(cut.Markup).Contains("Ctrl-Enter");
        await Assert.That(cut.Markup).Contains("Monaco/VS Code keybindings");
    }

    [Test]
    public async Task RunWithErrorsListsEachErrorWithItsPosition()
    {
        await using var context = new BunitContext();
        var cut = context.Render<RunWithErrorsDialog>(_ => _
            .Add(
                _ => _.Errors,
                [
                    new("Cannot query field \"nope\" on type \"Query\".", IsError: true, 1, 3),
                    new("Unknown argument \"limit\" on field \"Query.test\".", IsError: true, 2, 8)
                ]));

        await Assert.That(cut.Find("[data-testid='run-errors-dialog']").GetAttribute("role")).IsEqualTo("dialog");
        await Assert.That(cut.Find(".blazorql-run-errors-label").TextContent).Contains("2 errors");
        var items = cut.FindAll("[data-testid='run-errors-list'] li");
        await Assert.That(items).Count().IsEqualTo(2);
        await Assert.That(items[0].TextContent).Contains("1:3").And.Contains("Cannot query field \"nope\"");
        await Assert.That(items[1].TextContent).Contains("2:8").And.Contains("Unknown argument \"limit\"");
    }

    [Test]
    public async Task RunWithErrorsSaysAnErrorWhenThereIsOne()
    {
        await using var context = new BunitContext();
        var cut = context.Render<RunWithErrorsDialog>(_ => _
            .Add(_ => _.Errors, [new("Syntax Error: Expected Name, found <EOF>.", IsError: true, 1, 2)]));

        await Assert.That(cut.Find(".blazorql-run-errors-label").TextContent).Contains("an error");
    }

    [Test]
    public async Task RunWithErrorsRunsOnlyWhenConfirmed()
    {
        await using var context = new BunitContext();
        var ran = 0;
        var closed = 0;
        var cut = context.Render<RunWithErrorsDialog>(_ => _
            .Add(_ => _.Errors, [new("Cannot query field \"nope\" on type \"Query\".", IsError: true, 1, 3)])
            .Add(_ => _.OnRun, () => ran++)
            .Add(_ => _.OnClose, () => closed++));

        await cut.Find("[data-testid='run-errors-cancel']").ClickAsync();
        await cut.Find(".blazorql-dialog-overlay").KeyDownAsync("Escape");
        await Assert.That(closed).IsEqualTo(2);
        await Assert.That(ran).IsEqualTo(0);

        await cut.Find("[data-testid='run-errors-confirm']").ClickAsync();
        await Assert.That(ran).IsEqualTo(1);
    }
}
