using BlazorMonaco.Languages;
using Global = BlazorMonaco.Editor.Global;

namespace BlazorQL;

/// <summary>
/// The BlazorQL IDE. Renders the editor shell over BlazorMonaco editors, with every language
/// feature (completion, validation, hover, formatting) computed in C#. One instance per page.
/// </summary>
public partial class BlazorQLIde :
    IAsyncDisposable
{
    internal const string OperationElementId = "blazorql-operation-editor";
    internal const string ResponseElementId = "blazorql-response-editor";
    const string operationModelUri = "inmemory://model/blazorql-operation.graphql";
    const string variablesModelUri = "inmemory://model/blazorql-variables.json";
    const string headersModelUri = "inmemory://model/blazorql-request-headers.json";
    const string responseModelUri = "inmemory://model/blazorql-response.json";
    const string pluginResizerId = "blazorql-plugin-resizer";
    const string sessionResizerId = "blazorql-session-resizer";
    const string toolsResizerId = "blazorql-tools-resizer";
    const double collapseThreshold = 100;

    /// <summary>Transports requests — including the introspection the schema is built from.</summary>
    [Parameter]
    [EditorRequired]
    public IGraphQLFetcher Fetcher { get; set; } = null!;

    /// <summary>Seed for the operation editor. Null renders the welcome text.</summary>
    [Parameter]
    public string? DefaultQuery { get; set; }

    /// <summary>Seed for the headers editor, applied to the initial tab and every new tab.</summary>
    [Parameter]
    public string? DefaultHeaders { get; set; }

    /// <summary>False hides the Headers tool and never creates its editor.</summary>
    [Parameter]
    public bool IsHeadersEditorEnabled { get; set; } = true;

    /// <summary>
    /// Whether headers persist across reloads. A value the user chose in the settings dialog is
    /// stored and wins over this parameter on the next boot.
    /// </summary>
    [Parameter]
    public bool ShouldPersistHeaders { get; set; }

    /// <summary>How many non-favorite history items are kept before the oldest is evicted.</summary>
    [Parameter]
    public int MaxHistoryLength { get; set; } = 20;

    /// <summary>Prefix for every localStorage key this instance writes.</summary>
    [Parameter]
    public string StorageNamespace { get; set; } = "blazorql";

    /// <summary>Pins the theme, overriding the user's toggle. Null leaves the toggle in charge.</summary>
    [Parameter]
    public Theme? ForcedTheme { get; set; }

    /// <summary>The theme preference before the user touches the toggle.</summary>
    [Parameter]
    public Theme DefaultTheme { get; set; } = Theme.System;

    /// <summary>Replaces the default BlazorQL logo in the session header.</summary>
    [Parameter]
    public RenderFragment? Logo { get; set; }

    /// <summary>Extra buttons rendered under the execute button in the editor toolbar.</summary>
    [Parameter]
    public RenderFragment? ToolbarContent { get; set; }

    /// <summary>Rendered as a footer under the response pane.</summary>
    [Parameter]
    public RenderFragment? FooterContent { get; set; }

    /// <summary>Asked before a tab closes, with its index. Return false to keep the tab.</summary>
    [Parameter]
    public Func<int, Task<bool>>? ConfirmCloseTab { get; set; }

    /// <summary>Fires after the schema is introspected and pushed to the editors.</summary>
    [Parameter]
    public EventCallback OnSchemaLoaded { get; set; }

    bool ready;
    bool running;
    bool refetching;
    IGraphQLFetcher? attachedFetcher;
    JsModule? module;
    readonly BlazorQLCallbacks callbacks = new();
    DotNetObjectReference<BlazorQLCallbacks>? reference;
    CancelSource? execution;

    // Editor components and the named models they are moved onto — the models carry stable uris
    // so tests and the language providers can address each editor.
    StandaloneCodeEditor? operationEditor;
    StandaloneCodeEditor? responseEditor;
    EditorTools? editorTools;
    TextModel? operationModel;
    TextModel? variablesModel;
    TextModel? headersModel;
    TextModel? responseModel;

    // Persisted state is rehydrated before the editors render (their initial values come from the
    // active tab), so the editor components are gated on this flag.
    bool hydrated;
    bool domWired;
    int editorsInitialized;
    bool resolvedDark;

    /// <summary>
    /// The language providers are registered with the page's monaco, which has no idea which
    /// component asked, so they route through whichever instance is live — one per page, as
    /// documented. Keyed by JS runtime rather than held in a plain static so that a host with more
    /// than one (Blazor Server, where every circuit has its own) registers per circuit instead of
    /// the first circuit answering for every later one.
    /// </summary>
    static readonly ConditionalWeakTable<IJSRuntime, Providers> providers = [];

    sealed class Providers
    {
        public BlazorQLIde? Active { get; set; }
        public bool Registered { get; set; }
    }

    // Shell state. Pane ratios are the first pane's share of the container (see PaneState).
    TabStore tabs = new();
    ThemeService themes = new();
    PaneState pluginPane = new(1.0 / 3);

    PaneState sessionPane = new(0.5);

    // The operation editor's share of the editors column; 3:1 over the editor tools.
    readonly PaneState toolsPane = new(0.75);
    PluginKind? visiblePlugin;
    readonly DocExplorerNavigator docNavigator = new();
    bool toolsExpanded;
    EditorTool activeTool = EditorTool.Variables;
    bool pickerOpen;
    IReadOnlyList<OperationFact> pickerOperations = [];

    // M6 persistence: storage rides the host module's localStorage seam. Writes are debounced so
    // typing does not thrash localStorage.
    StorageService? storage;
    HistoryStore? history;
    bool persistHeaders;
    bool settingsOpen;
    bool shortKeysOpen;
    bool importOpen;

    /// <summary>
    /// A run held back while the user is asked whether to send an operation the validator found
    /// errors in. Its presence is what shows the dialog.
    /// </summary>
    PendingRun? pendingRun;

    sealed record PendingRun(string Query, string? OperationName, bool MultipleOperations, IReadOnlyList<OperationDiagnostic> Errors);

    // M7: the status footer under the response pane, and the pending focus request the Ctrl-Alt-K
    // shortcut leaves for the render that opens the docs pane.
    string? statusLine;
    bool docSearchFocusPending;
    Debouncer paneDebounce = new();

    // Content-change fan-out: each editor coalesces its change bursts, and diagnostics get their
    // own window so validation lags typing rather than racing it.
    Debouncer operationChangeDebounce = new(300);
    Debouncer variablesChangeDebounce = new();
    Debouncer headersChangeDebounce = new();
    Debouncer responseChangeDebounce = new();
    Debouncer diagnosticsDebounce = new(400);

    /// <summary>
    /// The schema printed as SDL, once loaded. Printed on first ask rather than on every schema
    /// load: the SDL view is a toggle most sessions never open, and printing a large schema is not
    /// free.
    /// </summary>
    public string? SchemaSdl =>
        Schema is null ? null : schemaSdl ??= SdlPrinter.Print(Schema);

    string? schemaSdl;

    /// <summary>
    /// Held rather than written as a lambda in the markup: a fresh delegate every render is a
    /// changed parameter, and the doc explorer has enough of those already.
    /// </summary>
    Func<string?>? sdlProvider;

    /// <summary>The parsed introspection result, once loaded — what the doc explorer navigates.</summary>
    public SchemaIndex? Schema { get; private set; }

    /// <summary>Validates operations against the loaded schema. Null until introspection lands.</summary>
    SchemaValidator? validator;

    /// <summary>Cancels the introspection in flight when a newer one starts.</summary>
    CancelSource? schemaLoad;

    /// <summary>Which run is current. One carrying an older number no longer owns the UI.</summary>
    int runGeneration;

    /// <summary>Which load is current. A result carrying an older number is not installed.</summary>
    int schemaGeneration;

    protected override async Task OnInitializedAsync()
    {
        module = new(JS);
        sdlProvider = () => SchemaSdl;
        reference = DotNetObjectReference.Create(callbacks);
        callbacks.PaneResize += OnPaneResize;
        callbacks.GlobalShortcut += OnGlobalShortcut;
        attachedFetcher = Fetcher;

        await module.Invoke("init", reference);

        // Storage rides the freshly imported module, so everything persisted is rehydrated here —
        // before the editors take their initial values.
        storage = new(new JsStorageBackend(module), StorageNamespace);
        history = new(storage, QueryParses, MaxHistoryLength);
        Rehydrate();
        // A #q= share link wins over storage for the active tab's query and variables.
        await ApplySharedLink();

        await ApplyTheme();

        // The editors render on the next pass, seeded from the rehydrated tab state.
        hydrated = true;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The docs pane (and its search input) had to render before it could take focus.
        if (docSearchFocusPending && module is not null)
        {
            docSearchFocusPending = false;
            await module.Invoke("focusElement", "#blazorql-doc-search-input");
        }

        if (!hydrated || domWired)
        {
            return;
        }

        domWired = true;
        await module!.Invoke("trackPointer", pluginResizerId, "plugin", "x");
        await module.Invoke("trackPointer", sessionResizerId, "session", "x");
        await module.Invoke("trackPointer", toolsResizerId, "tools", "y");

        // Document-level shortcuts for commands that live outside any editor.
        await module.Invoke(
            "registerGlobalShortcuts",
            JsonSerializer.Serialize(
                [
                    new("refetch", "r", Ctrl: true, Shift: true, Alt: false, Meta: false),
                    new("doc-search", "k", Ctrl: true, Shift: false, Alt: true, Meta: false),
                    new("settings", ",", Ctrl: true, Shift: false, Alt: false, Meta: false)
                ],
                WebJson.Default.ShortcutArray));
    }

    /// <summary>
    /// A swapped-in fetcher instance (an endpoint change in the host app) re-attaches and
    /// re-introspects, so the schema always describes what requests will actually hit.
    /// </summary>
    protected override Task OnParametersSetAsync()
    {
        if (!hydrated ||
            ReferenceEquals(attachedFetcher, Fetcher))
        {
            return Task.CompletedTask;
        }

        attachedFetcher = Fetcher;
        // A run in flight belongs to the old fetcher.
        execution?.Cancel();
        return LoadSchema();
    }

    // ---- Editor construction and init ----

    StandaloneEditorConstructionOptions OperationOptions(StandaloneCodeEditor _) =>
        EditorDefaults.Create("graphql", "", MonacoTheme);

    StandaloneEditorConstructionOptions VariablesOptions(StandaloneCodeEditor _) =>
        EditorDefaults.Create("json", "", MonacoTheme);

    StandaloneEditorConstructionOptions HeadersOptions(StandaloneCodeEditor _) =>
        EditorDefaults.Create("json", "", MonacoTheme);

    StandaloneEditorConstructionOptions ResponseOptions(StandaloneCodeEditor _)
    {
        var options = EditorDefaults.Create("json", "", MonacoTheme);
        options.ReadOnly = true;
        options.LineNumbers = "off";
        options.WordWrap = "on";
        options.Contextmenu = false;
        return options;
    }

    string MonacoTheme =>
        resolvedDark ? "vs-dark" : "vs";

    /// <summary>
    /// Moves an editor onto a named model carrying the real initial value. The anonymous model the
    /// component created stays behind, detached and empty — BlazorMonaco's uri-keyed model lookup
    /// cannot resolve monaco's auto-generated uris, so it cannot be disposed from C#.
    /// </summary>
    async Task<TextModel> SwapModel(StandaloneCodeEditor editor, string value, string language, string uri)
    {
        var model = await NamedModels.Create(JS, value, language, uri);
        await editor.SetModel(model);
        return model;
    }

    async Task OnOperationInit()
    {
        operationModel = await SwapModel(operationEditor!, tabs.Active.Query, "graphql", operationModelUri);

        await operationEditor!.AddAction(
            new()
            {
                Id = "blazorql-run",
                Label = "Run Operation",
                ContextMenuGroupId = "graphql",
                Keybindings = [(int)KeyMod.CtrlCmd | (int)KeyCode.Enter],
                Run = _ => InvokeAsync(RunFromKeyboard)
            });
        // GraphiQL's editor bindings: Shift-Ctrl-P prettify, Shift-Ctrl-M merge, Shift-Ctrl-C copy.
        await AddPrettifyAction(operationEditor);
        await operationEditor.AddAction(
            new()
            {
                Id = "blazorql-merge",
                Label = "Merge Fragments",
                ContextMenuGroupId = "graphql",
                Keybindings = [(int)KeyMod.Shift | (int)KeyMod.WinCtrl | (int)KeyCode.KeyM],
                Run = _ => InvokeAsync(MergeFragments)
            });
        await operationEditor.AddAction(
            new()
            {
                Id = "blazorql-copy",
                Label = "Copy Query",
                ContextMenuGroupId = "graphql",
                Keybindings = [(int)KeyMod.Shift | (int)KeyMod.WinCtrl | (int)KeyCode.KeyC],
                Run = _ => InvokeAsync(CopyQuery)
            });

        await EditorReady();
    }

    async Task OnVariablesInit()
    {
        variablesModel = await SwapModel(editorTools!.VariablesEditor!, tabs.Active.Variables, "json", variablesModelUri);
        await AddPrettifyAction(editorTools.VariablesEditor!);
        await EditorReady();
    }

    async Task OnHeadersInit()
    {
        headersModel = await SwapModel(editorTools!.HeadersEditor!, tabs.Active.Headers, "json", headersModelUri);
        await AddPrettifyAction(editorTools.HeadersEditor!);
        await EditorReady();
    }

    async Task OnResponseInit()
    {
        responseModel = await SwapModel(responseEditor!, tabs.Active.Response, "json", responseModelUri);
        await EditorReady();
    }

    Task AddPrettifyAction(StandaloneCodeEditor editor) =>
        editor.AddAction(
            new()
            {
                Id = "blazorql-prettify",
                Label = "Prettify Editors",
                ContextMenuGroupId = "graphql",
                Keybindings = [(int)KeyMod.Shift | (int)KeyMod.WinCtrl | (int)KeyCode.KeyP],
                Run = _ => InvokeAsync(PrettifyEditors)
            });

    int ExpectedEditors =>
        IsHeadersEditorEnabled ? 4 : 3;

    /// <summary>Once every editor has its model, the providers register and the schema loads.</summary>
    async Task EditorReady()
    {
        editorsInitialized++;
        if (editorsInitialized != ExpectedEditors)
        {
            return;
        }

        await RegisterProviders();
        await LoadSchema();

        ready = true;
        StateHasChanged();
    }

    // ---- Language providers (registered once per page, routed through the live instance) ----

    async Task RegisterProviders()
    {
        var registration = providers.GetOrCreateValue(JS);
        registration.Active = this;
        if (registration.Registered)
        {
            return;
        }

        registration.Registered = true;

        var provider = new CompletionItemProvider(
            [" ", "(", "$", "@", ":", "{", "."],
            (modelUri, position, _) =>
                registration.Active?.ProvideCompletions(modelUri, position) ?? Task.FromResult(EmptyCompletions()));
        await BlazorMonaco.Languages.Global.RegisterCompletionItemProvider(JS, "graphql", provider);

        await BlazorMonaco.Languages.Global.RegisterHoverProviderAsync(
            JS,
            "graphql",
            (modelUri, position, _) =>
                // ReSharper disable once ConstantConditionalAccessQualifier
                registration.Active?.ProvideOperationHover(modelUri, position) ?? Task.FromResult<Hover>(null!));

        // Hovering a value ending in an image extension in the response editor previews the image.
        await BlazorMonaco.Languages.Global.RegisterHoverProviderAsync(
            JS,
            "json",
            (modelUri, position, _) =>
                // ReSharper disable once ConstantConditionalAccessQualifier
                registration.Active?.ProvideResponseImageHover(modelUri, position) ?? Task.FromResult<Hover>(null!));
    }

    static CompletionList EmptyCompletions() =>
        new()
        {
            Suggestions = []
        };

    async Task<CompletionList> ProvideCompletions(string modelUri, Position position)
    {
        // Monaco invokes this on every keystroke/trigger; never let an exception escape into the
        // JS interop boundary (it would surface as an unhandled Blazor error).
        try
        {
            if (Schema is null ||
                operationModel is null ||
                modelUri != operationModel.Uri)
            {
                return EmptyCompletions();
            }

            // The held model is the one this uri names — that is what the guard above checked —
            // so asking monaco for it again is an interop round trip for something already in hand,
            // paid on every trigger character.
            var text = await operationModel.GetValue(EndOfLinePreference.LF, false);
            var offset = new LineIndex(text).Offset(position.LineNumber, position.Column);
            var range = ReplacedWordRange(text, position, offset);

            return new()
            {
                Suggestions =
                [
                    .. CompletionEngine.Complete(Schema, text, offset)
                        .Select(entry => new CompletionItem
                        {
                            LabelAsString = entry.Label,
                            Kind = MapKind(entry.Kind),
                            Detail = entry.Detail,
                            DocumentationAsString = entry.Documentation,
                            SortText = entry.SortText,
                            InsertText = entry.InsertText ?? entry.Label,
                            Tags = entry.Deprecated ? [CompletionItemTag.Deprecated] : null,
                            RangeAsObject = range
                        })
                ]
            };
        }
        catch
        {
            return EmptyCompletions();
        }
    }

    async Task<Hover> ProvideOperationHover(string modelUri, Position position)
    {
        try
        {
            if (Schema is null ||
                operationModel is null ||
                modelUri != operationModel.Uri)
            {
                return null!;
            }

            var text = await operationModel.GetValue(EndOfLinePreference.LF, false);
            var lines = new LineIndex(text);
            var hover = HoverEngine.Hover(Schema, text, lines.Offset(position.LineNumber, position.Column));
            if (hover is null)
            {
                return null!;
            }

            return new()
            {
                Contents =
                [
                    new()
                    {
                        Value = hover.Markdown
                    }
                ],
                Range = lines.Range(hover.Start, hover.End)
            };
        }
        catch
        {
            return null!;
        }
    }

    async Task<Hover> ProvideResponseImageHover(string modelUri, Position position)
    {
        try
        {
            if (responseModel is null ||
                modelUri != responseModel.Uri)
            {
                return null!;
            }

            var line = await responseModel.GetLineContent(position.LineNumber);

            var start = position.Column - 1;
            var end = start;
            while (start > 0 && !IsTokenBoundary(line[start - 1]))
            {
                start--;
            }

            while (end < line.Length && !IsTokenBoundary(line[end]))
            {
                end++;
            }

            var token = line[start..end];
            if (!ImageToken.IsImage(token))
            {
                return null!;
            }

            return new()
            {
                Contents =
                [
                    new()
                    {
                        Value = $"![]({token})"
                    }
                ],
                Range = new()
                {
                    StartLineNumber = position.LineNumber,
                    StartColumn = start + 1,
                    EndLineNumber = position.LineNumber,
                    EndColumn = end + 1
                }
            };
        }
        catch
        {
            return null!;
        }
    }

    static bool IsTokenBoundary(char ch) =>
        ch is '"' or ' ' or '\t' or ',';

    static CompletionItemKind MapKind(string kind) =>
        kind switch
        {
            "Field" => CompletionItemKind.Field,
            "Argument" => CompletionItemKind.Property,
            "EnumMember" => CompletionItemKind.EnumMember,
            "Value" => CompletionItemKind.Value,
            "Variable" => CompletionItemKind.Variable,
            "Class" => CompletionItemKind.Class,
            "Interface" => CompletionItemKind.Interface,
            "Reference" => CompletionItemKind.Reference,
            "Keyword" => CompletionItemKind.Keyword,
            _ => CompletionItemKind.Text
        };

    /// <summary>The word being completed: its start through the caret, in Monaco coordinates.</summary>
    static BlazorMonaco.Range ReplacedWordRange(string text, Position position, int offset)
    {
        var start = Math.Min(offset, text.Length);
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
        {
            start--;
        }

        return new()
        {
            StartLineNumber = position.LineNumber,
            StartColumn = position.Column - (Math.Min(offset, text.Length) - start),
            EndLineNumber = position.LineNumber,
            EndColumn = position.Column
        };
    }

    // ---- Content changes: tab state, persistence, diagnostics ----

    Task OnOperationContentChanged(ModelContentChangedEvent _)
    {
        operationChangeDebounce.Run(() =>
            InvokeAsync(async () =>
            {
                if (operationEditor is null)
                {
                    return;
                }

                // Also keeps the derived tab title live while the user types.
                tabs.Active.Query = await operationEditor.GetValue();
                statePersist.Now();
                StateHasChanged();
            }));
        ScheduleDiagnostics();
        return Task.CompletedTask;
    }

    Task OnVariablesContentChanged(ModelContentChangedEvent _)
    {
        variablesChangeDebounce.Run(() =>
            InvokeAsync(async () =>
            {
                if (editorTools?.VariablesEditor is not { } editor)
                {
                    return;
                }

                tabs.Active.Variables = await editor.GetValue();
                statePersist.Now();
                StateHasChanged();
            }));
        ScheduleDiagnostics();
        return Task.CompletedTask;
    }

    Task OnHeadersContentChanged(ModelContentChangedEvent _)
    {
        headersChangeDebounce.Run(() =>
            InvokeAsync(async () =>
            {
                if (editorTools?.HeadersEditor is not { } editor)
                {
                    return;
                }

                tabs.Active.Headers = await editor.GetValue();
                statePersist.Now();
                StateHasChanged();
            }));
        return Task.CompletedTask;
    }

    void ScheduleDiagnostics() =>
        diagnosticsDebounce.Run(() => InvokeAsync(RunDiagnostics));

    /// <summary>
    /// Validates the operation text (syntax + schema rules + deprecation warnings) into markers on
    /// the operation model, then checks the variables document against the operation's declared
    /// variables. Best-effort: diagnostics must never disrupt typing.
    /// </summary>
    async Task RunDiagnostics()
    {
        if (operationEditor is null ||
            operationModel is null)
        {
            return;
        }

        try
        {
            var text = await operationEditor.GetValue();
            var document = DocumentInfo.Parse(text);
            var markers = new List<MarkerData>();
            // One index for the pass rather than a scan from the top of the document per marker.
            var lines = new LineIndex(text);
            foreach (var diagnostic in Diagnose(document))
            {
                markers.Add(ToMarker(lines, text, diagnostic.Message, diagnostic.IsError, diagnostic.Line, diagnostic.Column));
            }

            await Global.SetModelMarkers(JS, operationModel, "blazorql", markers);
            await CheckVariables(document);
        }
        catch
        {
            // Diagnostics are best-effort; never disrupt typing.
        }
    }

    /// <summary>
    /// What the editor marks for a document: the validator's diagnostics once a schema has loaded,
    /// and before that the syntax error alone, which needs no schema to find.
    /// </summary>
    IReadOnlyList<OperationDiagnostic> Diagnose(DocumentInfo document)
    {
        if (validator is not null)
        {
            return validator.Validate(document);
        }

        if (document.SyntaxError is not null)
        {
            return [new($"Syntax Error: {document.SyntaxError}", IsError: true, document.SyntaxErrorLine, document.SyntaxErrorColumn)];
        }

        return [];
    }

    /// <summary>What the editor marks as errors, leaving out the deprecation warnings.</summary>
    IReadOnlyList<OperationDiagnostic> ErrorsIn(DocumentInfo document) =>
        [.. Diagnose(document).Where(_ => _.IsError)];

    async Task CheckVariables(DocumentInfo document)
    {
        if (variablesModel is null ||
            editorTools?.VariablesEditor is not { } editor)
        {
            return;
        }

        var text = await editor.GetValue();
        var markers = new List<MarkerData>();
        var (ok, value, error) = Formatter.ParseJsonc(text, "Variables");
        if (!ok)
        {
            markers.Add(FirstLineMarker(error!));
        }
        else if (Schema is not null &&
                 document.OperationNode(tabs.Active.OperationName) is { } operation)
        {
            foreach (var message in VariablesChecker.Check(Schema, operation, value))
            {
                markers.Add(FirstLineMarker(message));
            }
        }

        await Global.SetModelMarkers(JS, variablesModel, "blazorql-variables", markers);
    }

    static MarkerData FirstLineMarker(string message) =>
        new()
        {
            Message = message,
            Severity = MarkerSeverity.Error,
            StartLineNumber = 1,
            StartColumn = 1,
            EndLineNumber = 1,
            EndColumn = 2
        };

    /// <summary>A marker spanning the word at the diagnostic's position (at least one column).</summary>
    static MarkerData ToMarker(LineIndex lines, string text, string message, bool isError, int line, int column)
    {
        line = Math.Max(line, 1);
        column = Math.Max(column, 1);
        var offset = lines.Offset(line, column);
        var end = offset;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
        {
            end++;
        }

        return new()
        {
            Message = message,
            Severity = isError ? MarkerSeverity.Error : MarkerSeverity.Warning,
            StartLineNumber = line,
            StartColumn = column,
            EndLineNumber = line,
            EndColumn = column + Math.Max(end - offset, 1)
        };
    }

    // ---- Persistence ----

    /// <summary>Restores everything M6 persists, seeding defaults where storage is empty.</summary>
    void Rehydrate()
    {
        // The stored persist-headers choice wins over the parameter; absent, the parameter decides.
        persistHeaders = storage!.Get("shouldPersistHeaders") is { } storedPersist
            ? storedPersist == "true"
            : ShouldPersistHeaders;

        themes.Current = storage.Get("theme") switch
        {
            "light" => Theme.Light,
            "dark" => Theme.Dark,
            _ => DefaultTheme
        };

        visiblePlugin = storage.Get("visiblePlugin") switch
        {
            "docs" => PluginKind.Docs,
            "history" => PluginKind.History,
            "builder" => PluginKind.Builder,
            _ => null
        };

        RestorePane(pluginPane, "docExplorerFlex");
        RestorePane(sessionPane, "editorFlex");
        RestorePane(toolsPane, "secondaryEditorFlex");

        if (!tabs.TryRestore(storage.Get("tabState")))
        {
            // Nothing usable stored: the very first tab is the only one seeded with the welcome text.
            tabs.Add(DefaultQuery ?? WelcomeQuery, DefaultHeaders ?? "");
        }

        // Tools open when a tab has content for them, unless the user had collapsed the strip.
        toolsExpanded =
            storage.Get("secondaryEditorFlex") != "collapsed" &&
            (!string.IsNullOrWhiteSpace(tabs.Active.Variables) ||
             (IsHeadersEditorEnabled && !string.IsNullOrWhiteSpace(tabs.Active.Headers)));
    }

    /// <summary>
    /// Opens a <c>#q=</c> share link in a tab of its own (see <see cref="TabStore.Open"/>), before
    /// the editors take their initial values, then takes the fragment off the url. A malformed
    /// fragment is ignored silently and left where it is.
    /// </summary>
    /// <remarks>
    /// The fragment has to go once it has been applied: left in place, every reload would open the
    /// link again, over whatever the user has done since. The opened tab is persisted first, so
    /// the url stops carrying it only once storage does.
    /// </remarks>
    async Task ApplySharedLink()
    {
        var hash = await module!.Invoke<string>("getHash");
        if (ShareLinkCodec.TryDecode(hash) is not { } shared)
        {
            return;
        }

        tabs.Open(shared.Query, shared.Variables, DefaultHeaders ?? "", DefaultQuery ?? WelcomeQuery);
        if (!string.IsNullOrWhiteSpace(shared.Variables))
        {
            toolsExpanded = true;
        }

        statePersist.Now();
        await module.Invoke("clearHash");
    }

    void RestorePane(PaneState pane, string key)
    {
        var value = storage!.Get(key);
        if (value is not null &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ratio) &&
            ratio is > 0 and < 1)
        {
            pane.Ratio = ratio;
        }
    }

    /// <summary>Whether a query parses as GraphQL — the history's gate against garbage entries.</summary>
    static bool QueryParses(string query) =>
        DocumentInfo.Parse(query).Parses;

    readonly StatePersister statePersist;

    // Here rather than at the field, which cannot reach a method of this instance.
    public BlazorQLIde() =>
        statePersist = new(PersistState);

    void SchedulePersist() =>
        statePersist.Soon();

    /// <summary>Writes the tab state plus GraphiQL's flat mirrors of the active tab.</summary>
    void PersistState()
    {
        if (storage is null)
        {
            return;
        }

        // The tab state is what a reload restores, so it outranks history for the storage quota:
        // refused for space, it has the oldest history items evicted until it fits. If even that
        // is not enough, saying so beats silently no longer saving.
        if (!storage.SetMakingRoom("tabState", tabs.Serialize(persistHeaders), () => history?.MakeRoom() ?? false))
        {
            statusLine = "Tabs not saved: browser storage is full.";
            StateHasChanged();
            return;
        }

        var tab = tabs.Active;
        storage.Set("query", tab.Query);
        storage.Set("variables", tab.Variables);
        if (persistHeaders)
        {
            storage.Set("headers", tab.Headers);
        }
    }

    void SchedulePersistPanes() =>
        paneDebounce.Run(() =>
        {
            if (storage is not null)
            {
                storage.Set("docExplorerFlex", FormatRatio(pluginPane.Ratio));
                storage.Set("editorFlex", FormatRatio(sessionPane.Ratio));
                storage.Set(
                    "secondaryEditorFlex",
                    toolsExpanded
                        ? FormatRatio(toolsPane.Ratio)
                        : "collapsed");
            }

            return Task.CompletedTask;
        });

    static string FormatRatio(double ratio) =>
        ratio.ToString("0.####", CultureInfo.InvariantCulture);

    void PersistVisiblePlugin()
    {
        if (storage is null)
        {
            return;
        }

        switch (visiblePlugin)
        {
            case PluginKind.Docs:
                storage.Set("visiblePlugin", "docs");
                break;
            case PluginKind.History:
                storage.Set("visiblePlugin", "history");
                break;
            case PluginKind.Builder:
                storage.Set("visiblePlugin", "builder");
                break;
            default:
                storage.Remove("visiblePlugin");
                break;
        }
    }

    void PersistTheme()
    {
        if (storage is null)
        {
            return;
        }

        switch (themes.Current)
        {
            case Theme.Light:
                storage.Set("theme", "light");
                break;
            case Theme.Dark:
                storage.Set("theme", "dark");
                break;
            default:
                // Absent = follow the system.
                storage.Remove("theme");
                break;
        }
    }

    /// <summary>
    /// The settings dialog's persist-headers switch. Turning on snapshots the current headers;
    /// turning off scrubs every stored header.
    /// </summary>
    async Task SetPersistHeaders(bool value)
    {
        if (persistHeaders == value)
        {
            return;
        }

        persistHeaders = value;
        storage?.Set("shouldPersistHeaders", value ? "true" : "false");
        if (value)
        {
            // Snapshot what the headers editor holds right now.
            await SaveActiveTab();
        }
        else
        {
            storage?.Remove("headers");
        }

        // Rewrites tabState — with headers included, or nulled out.
        PersistState();
    }

    bool ClearStorage()
    {
        try
        {
            storage?.Clear();
            return true;
        }
        catch (JSException)
        {
            return false;
        }
    }

    /// <summary>
    /// Introspects and installs the result. A load already in flight describes a fetcher or an
    /// endpoint that has since been replaced, so it is cancelled, and its result is dropped even if
    /// it lands anyway -- otherwise applying endpoint A then B could leave the schema, the SDL and
    /// the validator describing A while every request goes to B.
    /// </summary>
    async Task LoadSchema()
    {
        schemaLoad?.Cancel();
        using var cancelSource = new CancelSource(TimeSpan.FromSeconds(60));
        schemaLoad = cancelSource;
        var generation = ++schemaGeneration;
        try
        {
            // An endpoint behind an Authorization header has no schema without it, so
            // introspection goes out with whatever the headers editor holds, as GraphiQL does.
            var (headers, _) = await CurrentHeaders();
            var portableKey = PortableIntrospectionKey();
            JsonElement? payload = null;
            SchemaIndex? schema = null;

            // An endpoint already known to reject the draft additions goes straight to the
            // portable query, so every load does not leave a failed request in the server's logs.
            if (!PortableRemembered(portableKey))
            {
                payload = await Introspect(draftAdditions: true, headers, cancelSource.Token);
                schema = payload is null ? null : SchemaIndex.Parse(payload.Value);
            }

            if (schema is null)
            {
                // Everything the draft additions ask for is optional, and a server that has not
                // implemented them rejects the whole document rather than omitting the fields. So
                // one retry without them, which is the query every server can answer.
                var portable = await Introspect(draftAdditions: false, headers, cancelSource.Token);
                if (portable is not null)
                {
                    payload = portable;
                    schema = SchemaIndex.Parse(portable.Value);
                    if (schema is not null &&
                        portableKey is not null &&
                        !PortableRemembered(portableKey))
                    {
                        storage?.Set(portableKey, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    }
                }
            }

            if (generation != schemaGeneration)
            {
                return;
            }

            if (schema is null)
            {
                await SetResponse(IntrospectionFailure(payload));
                return;
            }

            Schema = schema;
            schemaSdl = null;
            validator = new(schema);
            // Revalidate whatever is in the editors against the fresh schema.
            ScheduleDiagnostics();
            await OnSchemaLoaded.InvokeAsync();
        }
        catch (Exception exception)
        {
            if (generation != schemaGeneration)
            {
                return;
            }

            await SetResponse(ErrorJson($"Introspection failed: {exception.Message}"));
        }
        finally
        {
            if (ReferenceEquals(schemaLoad, cancelSource))
            {
                schemaLoad = null;
            }
        }
    }

    /// <summary>
    /// How long an endpoint that rejected the draft additions is asked only the portable query.
    /// Finite, so a server that later enables them is noticed without clearing storage.
    /// </summary>
    internal static readonly TimeSpan PortableIntrospectionLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// The storage key remembering that this endpoint rejected the draft additions, or null when
    /// the transport is not HTTP and so has no url to remember it by.
    /// </summary>
    string? PortableIntrospectionKey()
    {
        var request = new GraphQLRequest(IntrospectionQuery(draftAdditions: true));
        if (Transport(Fetcher, request) is HttpFetcher http)
        {
            return $"portableIntrospection:{http.Url}";
        }

        return null;
    }

    bool PortableRemembered(string? key)
    {
        if (key is null ||
            storage?.Get(key) is not { } stored ||
            !DateTimeOffset.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow - since < PortableIntrospectionLifetime)
        {
            return true;
        }

        storage.Remove(key);
        return false;
    }

    /// <summary>The first document the fetcher yields for an introspection request, or null.</summary>
    async Task<JsonElement?> Introspect(bool draftAdditions, IReadOnlyDictionary<string, string> headers, Cancel cancel)
    {
        await foreach (var payload in Fetcher.FetchAsync(new(IntrospectionQuery(draftAdditions)), headers, cancel))
        {
            return payload;
        }

        return null;
    }

    /// <summary>
    /// What reaches the response pane when neither attempt produced a schema. The server's own
    /// errors say far more than anything invented here, so they are what gets shown - the
    /// alternative is a generic sentence and a trip to the server logs.
    /// </summary>
    static string IntrospectionFailure(JsonElement? payload)
    {
        if (payload is not {ValueKind: JsonValueKind.Object} document)
        {
            return ErrorJson("Introspection returned no result.");
        }

        if (document.TryGetProperty("errors", out var errors) &&
            errors.ValueKind == JsonValueKind.Array &&
            errors.GetArrayLength() > 0)
        {
            return Formatter.FormatJson(document.GetRawText());
        }

        return ErrorJson("Introspection failed: the result carries no schema.");
    }

    // BL0012 sees only the Sidebar's OnRefetch binding, where the event callback renders anyway.
    // OnGlobalShortcut also calls this, through InvokeAsync, and nothing renders on that path unless
    // asked: the spinner would never appear, and the loaded schema would not show until something
    // else rendered.
#pragma warning disable BL0012
    async Task RefetchSchema()
    {
        // Boot loads the schema itself, and the headers a load reads are not there yet.
        if (!hydrated)
        {
            return;
        }

        refetching = true;
        StateHasChanged();
        try
        {
            await LoadSchema();
        }
        finally
        {
            refetching = false;
            StateHasChanged();
        }
    }
#pragma warning restore BL0012

    // ---- Theme ----

    Task CycleTheme()
    {
        // The stored theme is about to replace whatever this would set, and there is nowhere to
        // store it yet.
        if (!hydrated)
        {
            return Task.CompletedTask;
        }

        themes.Cycle();
        PersistTheme();
        return ApplyTheme();
    }

    /// <summary>The settings dialog's explicit theme choice — same service as the sidebar cycle.</summary>
    Task SelectTheme(Theme theme)
    {
        themes.Current = theme;
        PersistTheme();
        return ApplyTheme();
    }

    async Task ApplyTheme()
    {
        var effective = ForcedTheme ?? themes.Current;
        var systemDark = effective == Theme.System && await module!.Invoke<bool>("systemDark");
        resolvedDark = effective == Theme.Dark || systemDark;
        await module!.Invoke("setDataTheme", resolvedDark ? "dark" : "light");
        await Global.SetTheme(JS, MonacoTheme);
    }

    // ---- Plugin pane ----

    void TogglePlugin(PluginKind plugin)
    {
        // A pane opened before the tab state loads renders over an empty tab store, which throws;
        // and the stored choice of pane is about to replace it anyway.
        if (!hydrated)
        {
            return;
        }

        visiblePlugin = visiblePlugin == plugin
            ? null
            : plugin;
        PersistVisiblePlugin();
    }

    /// <summary>
    /// Ctrl/Cmd+click on a schema name in the operation editor jumps to its documentation. The
    /// clicked word resolves through the C# scanner against the loaded schema.
    /// </summary>
    async Task OnOperationMouseDown(EditorMouseEvent args)
    {
        var pointer = args.Event;
        var position = args.Target?.Position;
        if (Schema is null ||
            operationEditor is null ||
            pointer is null ||
            position is null ||
            pointer is { CtrlKey: false, MetaKey: false } ||
            pointer.RightButton)
        {
            return;
        }

        var text = await operationEditor.GetValue();
        var schemaReference = SchemaReferenceResolver.Resolve(Schema, text, new LineIndex(text).Offset(position.LineNumber, position.Column));
        if (schemaReference is null)
        {
            return;
        }

        visiblePlugin = PluginKind.Docs;
        PersistVisiblePlugin();
        docNavigator.NavigateTo(schemaReference);
    }

    // ---- Editor tools ----

    void SelectTool(EditorTool tool)
    {
        if (toolsExpanded && activeTool == tool)
        {
            toolsExpanded = false;
            SchedulePersistPanes();
            return;
        }

        activeTool = tool;
        toolsExpanded = true;
        SchedulePersistPanes();
    }

    void ToggleTools()
    {
        toolsExpanded = !toolsExpanded;
        SchedulePersistPanes();
    }

    void ResetToolsPane()
    {
        toolsPane.Reset();
        toolsExpanded = true;
        SchedulePersistPanes();
    }

    // ---- Pane resizing ----

    void OnPaneResize(string resizerId, double fraction, double size) =>
        _ = InvokeAsync(() =>
        {
            var pixels = fraction * size;
            switch (resizerId)
            {
                case "plugin":
                    if (pixels < collapseThreshold)
                    {
                        // Collapsing the plugin pane closes the plugin.
                        visiblePlugin = null;
                        pluginPane.Reset();
                        PersistVisiblePlugin();
                    }
                    else
                    {
                        pluginPane.Ratio = Math.Clamp(fraction, 0.1, 0.8);
                    }

                    break;
                case "session":
                    sessionPane.Ratio = Math.Clamp(fraction, 0.1, 0.9);
                    break;
                case "tools":
                    if (size - pixels < collapseThreshold)
                    {
                        toolsExpanded = false;
                    }
                    else
                    {
                        toolsExpanded = true;
                        toolsPane.Ratio = Math.Clamp(fraction, 0.15, 0.95);
                    }

                    break;
            }

            SchedulePersistPanes();
            StateHasChanged();
        });

    static void ResetPane(PaneState pane) =>
        pane.Reset();

    static string Grow(double ratio) =>
        $"flex: {ratio.ToString("0.####", CultureInfo.InvariantCulture)} 1 0%";

    // ---- Tabs ----

    async Task ActivateTab(int index)
    {
        if (index == tabs.ActiveIndex)
        {
            return;
        }

        // A run in flight belongs to the old tab; stop it before the editors change hands.
        AbandonRun();
        pickerOpen = false;
        await SaveActiveTab();
        tabs.Activate(index);
        await LoadActiveTab();
        SchedulePersist();
    }

    async Task AddTab()
    {
        // As with duplicating: before the editors exist there is no tab to save first, and the
        // stored tabs are about to replace the strip.
        if (operationEditor is null)
        {
            return;
        }

        AbandonRun();
        pickerOpen = false;
        await SaveActiveTab();
        // New tabs start empty; only the very first default tab carries the welcome text.
        tabs.Add("", DefaultHeaders ?? "");
        await LoadActiveTab();
        SchedulePersist();
    }

    async Task DuplicateTab()
    {
        // The strip is rendered before the store is hydrated, while there is still no tab to copy;
        // the editors exist only after hydration, so their absence is the sign.
        if (operationEditor is null)
        {
            return;
        }

        AbandonRun();
        pickerOpen = false;
        // From the editors rather than the tab: an edit reaches the tab only once its debounce
        // window has passed, and the copy should not lose the last few keystrokes.
        await SaveActiveTab();
        tabs.Duplicate(tabs.ActiveIndex);
        await LoadActiveTab();
        SchedulePersist();
    }

    async Task CloseTab(int index)
    {
        if (ConfirmCloseTab is not null)
        {
            var id = tabs.Tabs[index].Id;
            if (!await ConfirmCloseTab(index))
            {
                return;
            }

            // The host answers in its own time, and the strip can change while it does — a
            // duplicate inserts a tab ahead of every tab after its source — so the tab is found
            // again rather than trusted to still be at the index it was asked about. One closed
            // meanwhile leaves nothing to close.
            index = tabs.IndexOf(id);
            if (index < 0)
            {
                return;
            }
        }

        var closingActive = index == tabs.ActiveIndex;
        if (!tabs.Close(index))
        {
            return;
        }

        if (closingActive)
        {
            AbandonRun();
            pickerOpen = false;
            await LoadActiveTab();
        }

        SchedulePersist();
    }

    void RenameTab((int Index, string? Title) rename)
    {
        tabs.Tabs[rename.Index].RenameOverride = rename.Title;
        SchedulePersist();
    }

    async Task SaveActiveTab()
    {
        if (operationEditor is null)
        {
            return;
        }

        var tab = tabs.Active;
        tab.Query = await operationEditor.GetValue();
        if (editorTools?.VariablesEditor is { } variablesEditor)
        {
            tab.Variables = await variablesEditor.GetValue();
        }

        if (IsHeadersEditorEnabled &&
            editorTools?.HeadersEditor is { } headersEditor)
        {
            tab.Headers = await headersEditor.GetValue();
        }

        // Not the response: the editor is read-only, so its text is always the one SetResponse or
        // LoadActiveTab recorded on the tab, and reading it back marshalled the whole response
        // across the interop boundary on every switch, as a new string that then had its errors
        // parsed all over again.
    }

    async Task LoadActiveTab()
    {
        if (operationEditor is null)
        {
            return;
        }

        var tab = tabs.Active;
        await operationEditor.SetValue(tab.Query);
        if (editorTools?.VariablesEditor is { } variablesEditor)
        {
            await variablesEditor.SetValue(tab.Variables);
        }

        if (IsHeadersEditorEnabled &&
            editorTools?.HeadersEditor is { } headersEditor)
        {
            await headersEditor.SetValue(tab.Headers);
        }

        // As bytes, the way SetResponse writes it: a string argument is JSON-escaped into the
        // interop call, quote by quote, and a JSON response is mostly quotes.
        if (responseModel is not null)
        {
            await module!.Invoke("setModelText", responseModelUri, Encoding.UTF8.GetBytes(tab.Response));
        }

        // The status line described the previous tab's run.
        statusLine = null;
        // Tools open themselves for a tab that has content in them, close otherwise.
        toolsExpanded =
            !string.IsNullOrWhiteSpace(tab.Variables) ||
            (IsHeadersEditorEnabled && !string.IsNullOrWhiteSpace(tab.Headers));
    }

    // ---- Execution ----

    /// <summary>Document-level shortcuts registered with the host module.</summary>
    void OnGlobalShortcut(string id) =>
        _ = InvokeAsync(() =>
        {
            switch (id)
            {
                case "refetch":
                    if (!refetching)
                    {
                        return RefetchSchema();
                    }

                    break;
                case "doc-search":
                    visiblePlugin = PluginKind.Docs;
                    PersistVisiblePlugin();
                    // Focus lands after the pane has rendered — see OnAfterRenderAsync.
                    docSearchFocusPending = true;
                    StateHasChanged();
                    break;
                case "settings":
                    settingsOpen = !settingsOpen;
                    StateHasChanged();
                    break;
            }

            return Task.CompletedTask;
        });

    // ---- Toolbar operations ----

    /// <summary>Prettifies every editor, in GraphiQL's order: variables, headers, then the query.</summary>
    async Task PrettifyEditors()
    {
        await PrettifyJson(editorTools?.VariablesEditor);
        if (IsHeadersEditorEnabled)
        {
            await PrettifyJson(editorTools?.HeadersEditor);
        }

        if (operationEditor is null)
        {
            return;
        }

        var text = await operationEditor.GetValue();
        if (text.Trim().Length == 0)
        {
            return;
        }

        var formatted = Formatter.FormatGraphQL(text);
        if (formatted != text)
        {
            await operationEditor.SetValue(formatted);
        }
    }

    static async Task PrettifyJson(StandaloneCodeEditor? editor)
    {
        if (editor is null)
        {
            return;
        }

        var text = await editor.GetValue();
        if (text.Trim().Length == 0)
        {
            return;
        }

        var formatted = Formatter.FormatJson(text);
        if (formatted != text)
        {
            await editor.SetValue(formatted);
        }
    }

    /// <summary>Inlines named fragments into the operations. A parse failure becomes the response.</summary>
    async Task MergeFragments()
    {
        if (operationEditor is null)
        {
            return;
        }

        var text = await operationEditor.GetValue();
        var (ok, merged, error) = FragmentMerger.Merge(text);
        if (!ok)
        {
            await SetResponse(ErrorJson(error ?? "Merge failed."));
            return;
        }

        if (merged != text)
        {
            await operationEditor.SetValue(merged!);
        }
    }

    async Task CopyQuery()
    {
        // The toolbar renders before the editors do, so a click can land while there is nothing to
        // copy from.
        if (operationEditor is null)
        {
            return;
        }

        var query = await operationEditor.GetValue();
        await module!.Invoke("copyText", query);
    }

    /// <summary>
    /// Copies a link to this page carrying the query and variables in its fragment. The page's own
    /// url is left alone: a fragment written there would be opened again by the next reload.
    /// </summary>
    async Task ShareQuery()
    {
        if (operationEditor is null)
        {
            return;
        }

        var variables = editorTools?.VariablesEditor is { } variablesEditor
            ? await variablesEditor.GetValue()
            : "";
        var shared = new SharedQuery(await operationEditor.GetValue(), variables);
        var href = await module!.Invoke<string>("shareUrl", ShareLinkCodec.Encode(shared));
        await module.Invoke("copyText", href);
    }

    async Task CopyResponse()
    {
        var response = await responseEditor!.GetValue();
        await module!.Invoke("copyText", response);
    }

    async Task DownloadResponse()
    {
        var response = await responseEditor!.GetValue();
        await module!.Invoke("downloadText", "response.json", response, "application/json");
    }

    /// <summary>Ctrl-Enter: with several operations in the document the caret decides.</summary>
    async Task RunFromKeyboard()
    {
        // The caret has just decided, so the picker has nothing left to ask.
        pickerOpen = false;
        if (running)
        {
            execution?.Cancel();
            return;
        }

        var query = await operationEditor!.GetValue();
        var operations = DocumentInfo.Parse(query).Operations;
        string? operationName = null;
        if (operations.Count > 1)
        {
            var position = await operationEditor.GetPosition();
            var offset = position is null ? 0 : new LineIndex(query).Offset(position.LineNumber, position.Column);
            var at = operations.FirstOrDefault(_ => _.Start <= offset && offset <= _.End);
            operationName = (at ?? operations[0]).Name;
        }
        else if (operations.Count == 1)
        {
            operationName = operations[0].Name;
        }

        await Run(query, operationName, operations.Count > 1);
    }

    /// <summary>The execute button: one operation runs it; several open the picker.</summary>
    async Task ExecuteClicked()
    {
        if (running)
        {
            execution?.Cancel();
            return;
        }

        if (pickerOpen)
        {
            pickerOpen = false;
            return;
        }

        // The toolbar renders at boot's first await, well before the editors exist.
        if (operationEditor is null)
        {
            return;
        }

        var query = await operationEditor.GetValue();
        var operations = DocumentInfo.Parse(query).Operations;
        if (operations.Count > 1)
        {
            pickerOperations = operations;
            pickerOpen = true;
            return;
        }

        await Run(query, operations.Count == 1 ? operations[0].Name : null, multipleOperations: false);
    }

    async Task RunPicked(OperationFact operation)
    {
        pickerOpen = false;
        // The picker can still be on screen when a run has started some other way (Ctrl-Enter).
        // Picking then is not a request to replace that run.
        if (running)
        {
            return;
        }

        var query = await operationEditor!.GetValue();
        await Run(query, operation.Name, multipleOperations: true);
    }

    /// <summary>
    /// Cancels the run in flight and disowns it. A run stopped by the user still gets to report
    /// "stopped" in the footer; one whose tab is going away does not — that status line would
    /// appear under a tab it says nothing about, after <see cref="LoadActiveTab"/> cleared it.
    /// </summary>
    void AbandonRun()
    {
        // A run waiting on the user belongs to the tab too
        pendingRun = null;
        if (execution is null)
        {
            return;
        }

        execution.Cancel();
        execution = null;
        running = false;
        runGeneration++;
    }

    /// <summary>
    /// Runs the query, unless the validator finds errors in it: then the user is asked first.
    /// <paramref name="confirmed"/> is true once the user has been asked, and chose to run it anyway.
    /// </summary>
    async Task Run(string query, string? operationName, bool multipleOperations, bool confirmed = false)
    {
        // Whatever was running belongs to an earlier ask. Cancel it, and take the generation with
        // it: from here the older run owns none of the response pane, the status line or the
        // running flag, whether it has noticed the cancellation yet or not.
        execution?.Cancel();
        var generation = ++runGeneration;

        // Fill in default leaf selections first; the filled text is what runs (and what the user
        // sees, briefly highlighted).
        query = await FillLeafs(query);

        // The parse errors short-circuit: nothing is sent, the error is the response.
        var variables = await ParseEditorJson(editorTools?.VariablesEditor, "Variables");
        if (variables.Error is not null)
        {
            await SetResponse(ErrorJson(variables.Error));
            return;
        }

        var (headers, headersError) = await CurrentHeaders();
        if (headersError is not null)
        {
            await SetResponse(ErrorJson(headersError));
            return;
        }

        // An error the editor marks is one the server is likely to refuse, so the user is asked
        // before it is sent. After the leaf filling, which is what fixes a bare object field, and
        // before anything is recorded: a run the user cancels never happened. The whole document
        // counts, not just the operation run, because a server validates the whole document.
        if (!confirmed &&
            ErrorsIn(DocumentInfo.Parse(query)) is { Count: > 0 } errors)
        {
            pendingRun = new(query, operationName, multipleOperations, errors);
            StateHasChanged();
            return;
        }

        // The operation actually run names the tab (only meaningful when the caret or picker had
        // to disambiguate). It also decides which declarations the variables pane is checked
        // against, so a change to it has to re-run the diagnostics that pane shows.
        if (multipleOperations &&
            tabs.Active.OperationName != operationName)
        {
            tabs.Active.OperationName = operationName;
            SchedulePersist();
            ScheduleDiagnostics();
        }

        // The history records every execution start, whether or not its pane is open.
        var variablesText = editorTools?.VariablesEditor is { } variablesEditor
            ? await variablesEditor.GetValue()
            : "";
        var headersText = IsHeadersEditorEnabled && editorTools?.HeadersEditor is { } headersEditor
            ? await headersEditor.GetValue()
            : "";
        history?.Record(
            query,
            string.IsNullOrWhiteSpace(variablesText) ? null : variablesText,
            string.IsNullOrWhiteSpace(headersText) ? null : headersText,
            operationName);

        // The pre-flight above awaits the editors several times over, which is room enough for
        // another run to have started and made this one stale.
        if (generation != runGeneration)
        {
            return;
        }

        var source = new CancelSource();
        execution = source;
        running = true;
        StateHasChanged();

        var graphQLRequest = new GraphQLRequest(query, variables.Value, operationName);
        var merger = new IncrementalMerger();
        // Every part merges as it arrives, but the document is rendered at most once a frame: each
        // render serializes all of it and writes it to the editor, which per part made a long
        // @stream or a busy subscription quadratic.
        var throttle = new RenderThrottle(
            TimeSpan.FromMilliseconds(16),
            async () =>
            {
                if (generation == runGeneration)
                {
                    await SetResponse(merger.Render(), merger.PlainErrors);
                }
            });
        // Elapsed covers the full fetch; the status text is what the footer line shows. An HTTP
        // fetcher contributes its status code; elsewhere "OK" stands in for success.
        var stopwatch = Stopwatch.StartNew();
        var status = "OK";
        try
        {
            await foreach (var payload in Fetcher.FetchAsync(graphQLRequest, headers, source.Token))
            {
                if (generation != runGeneration)
                {
                    break;
                }

                merger.Add(payload);
                await throttle.Changed();
            }

            await throttle.Flush();
            if (merger.HasErrors)
            {
                status = "error";
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user; whatever arrived stays on screen.
            status = "stopped";
            await throttle.Flush();
        }
        catch (Exception exception)
        {
            status = "error";
            throttle.Discard();
            await SetResponse(ErrorJson(exception.Message));
        }
        finally
        {
            stopwatch.Stop();
            source.Dispose();
            if (generation == runGeneration)
            {
                // The decorators are transparent for the footer — look through them at whatever
                // this request actually reached.
                var transport = Transport(Fetcher, graphQLRequest);
                // The HTTP status code replaces "OK" outright; error/stopped wording still wins a slot.
                statusLine = transport is HttpFetcher { LastStatus: { } httpStatus }
                    ? status == "OK"
                        ? $"{httpStatus.StatusCode} · {stopwatch.ElapsedMilliseconds} ms"
                        : $"{httpStatus.StatusCode} · {status} · {stopwatch.ElapsedMilliseconds} ms"
                    : $"{status} · {stopwatch.ElapsedMilliseconds} ms";
                execution = null;
                running = false;
                StateHasChanged();
            }
        }
    }

    /// <summary>
    /// The fetcher a request actually reaches. The footer's HTTP status belongs to the transport,
    /// not to whatever the host app configured, and a split fetcher's answer depends on the
    /// request: reading the http one's last status after a subscription would report the status of
    /// a request that is not this one.
    /// </summary>
    static IGraphQLFetcher Transport(IGraphQLFetcher fetcher, GraphQLRequest request) =>
        fetcher switch
        {
            SidecarFetcher sidecar => Transport(sidecar.Inner, request),
            SplitFetcher split => Transport(split.For(request), request),
            _ => fetcher
        };

    /// <summary>
    /// Fills in default leaf selections for fields that need them, returning the text the run
    /// sends. Inserted ranges are highlighted for a few seconds so the user sees what was added.
    /// The cursor keeps its position rather than being remapped through the insertion offsets.
    /// </summary>
    async Task<string> FillLeafs(string query)
    {
        if (Schema is null ||
            operationEditor is null)
        {
            return query;
        }

        try
        {
            var (result, insertions) = LeafFiller.Fill(Schema, query);
            if (insertions.Count == 0)
            {
                return query;
            }

            var position = await operationEditor.GetPosition();
            await operationEditor.SetValue(result);
            if (position is not null)
            {
                await operationEditor.SetPosition(position, "blazorql");
            }

            await DecorateInsertions(result, insertions);
            return result;
        }
        catch
        {
            return query;
        }
    }

    async Task DecorateInsertions(string text, IReadOnlyList<LeafFiller.Insertion> insertions)
    {
        // Insertion indices address the original text; earlier insertions shift the later ones.
        var shift = 0;
        var lines = new LineIndex(text);
        var decorations = new List<ModelDeltaDecoration>();
        foreach (var insertion in insertions.OrderBy(_ => _.Index))
        {
            var start = insertion.Index + shift;
            decorations.Add(new()
            {
                Range = lines.Range(start, start + insertion.Text.Length),
                Options = new()
                {
                    ClassName = "blazorql-auto-inserted-leaf",
                    HoverMessage =
                    [
                        new()
                        {
                            Value = "Automatically added leaf fields"
                        }
                    ]
                }
            });
            shift += insertion.Text.Length;
        }

        var ids = await operationEditor!.DeltaDecorations(null, [.. decorations]);
        _ = ClearDecorations(ids);
    }

    async Task ClearDecorations(string[] ids)
    {
        await Task.Delay(TimeSpan.FromSeconds(7));
        try
        {
            await operationEditor!.DeltaDecorations(ids, []);
        }
        catch
        {
            // The editor may be gone; the highlight going with it is fine.
        }
    }

    /// <summary>Runs the given editor's content through the shared JSONC parser.</summary>
    static async Task<(JsonElement? Value, string? Error)> ParseEditorJson(StandaloneCodeEditor? editor, string what)
    {
        var text = editor is null
            ? ""
            : await editor.GetValue();
        var (ok, value, error) = Formatter.ParseJsonc(text, what);
        return ok
            ? (value, null)
            : (null, error);
    }

    /// <summary>One synthesized error, rendered into the response pane like any other result.</summary>
    static string ErrorJson(string message) =>
        JsonSerializer.Serialize(ErrorDocument.From(message), WebJson.Default.ErrorDocument);

    /// <summary>
    /// The headers for an outgoing request. The headers editor is the live source once it exists;
    /// before that, and whenever the tool is turned off, the tab carries them -- which is where
    /// <see cref="DefaultHeaders"/> and a restored session land. The error is for a caller that has
    /// somewhere to show it; introspection sends what parsed and lets the request fail on its own.
    /// </summary>
    async Task<(Dictionary<string, string> Headers, string? Error)> CurrentHeaders()
    {
        if (IsHeadersEditorEnabled &&
            editorTools?.HeadersEditor is {} editor)
        {
            var (value, error) = await ParseEditorJson(editor, "Request headers");
            return error is null
                ? (ToHeaderDictionary(value), null)
                : (emptyHeaders, error);
        }

        var (ok, parsed, tabError) = Formatter.ParseJsonc(tabs.Active.Headers, "Request headers");
        return ok
            ? (ToHeaderDictionary(parsed), null)
            : (emptyHeaders, tabError);
    }

    static Dictionary<string, string> ToHeaderDictionary(JsonElement? parsed)
    {
        Dictionary<string, string> headers = [];
        if (parsed is not { ValueKind: JsonValueKind.Object } element)
        {
            return headers;
        }

        foreach (var property in element.EnumerateObject())
        {
            headers[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : property.Value.GetRawText();
        }

        return headers;
    }

    /// <param name="text">The response as the pane shows it.</param>
    /// <param name="errors">
    /// Its errors, when the caller already has them from the parsed document; otherwise they are
    /// parsed out of <paramref name="text"/> when the pane first asks.
    /// </param>
    ValueTask SetResponse(string text, IReadOnlyList<ResponseError>? errors = null)
    {
        // Recorded here, and the response editor has no content-change handler: it is read-only,
        // so this and LoadActiveTab are the only writers. A handler had BlazorMonaco stringify
        // every change, the whole response included, and send it across the interop boundary for
        // a string this side already holds; a subscription paid that per event.
        tabs.Active.Response = text;
        // The response actions appear with the first response, a moment later rather than per part.
        responseChangeDebounce.Run(() => InvokeAsync(StateHasChanged));
        if (errors is not null)
        {
            responseErrors.AddOrUpdate(text, errors);
        }

        // Before the response editor has its model, the swap that gives it one reads the text
        // recorded above.
        if (responseModel is not null)
        {
            // As UTF-8 bytes rather than through the editor's SetValue. A string argument is
            // written into the interop call's JSON, which escapes every quote in it - and a JSON
            // response is mostly quotes, so a large one took longer to send than to render. A byte
            // array crosses as-is and the browser decodes it natively.
            return module!.Invoke("setModelText", responseModelUri, Encoding.UTF8.GetBytes(text));
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Whether the response pane shows anything — gates the copy/download overlay.</summary>
    bool HasResponse =>
        ready && !string.IsNullOrWhiteSpace(tabs.Active.Response);

    /// <summary>
    /// The errors the current response carried. Parsed from the response text unless the caller
    /// of <see cref="SetResponse"/> had them already, so a response arriving by any route —
    /// executed, merged from an incremental payload, restored from storage — is covered by the same
    /// code.
    /// </summary>
    IReadOnlyList<ResponseError> ResponseFieldErrors
    {
        get
        {
            if (!ready)
            {
                return [];
            }

            // Cached against the text it was parsed from. This is read from the markup, so without
            // it the whole response is re-parsed on every render of the IDE — including each
            // pointer-move render of a pane drag and each event of a subscription. One entry per
            // response text rather than one slot, so switching back to a tab finds its errors
            // still parsed; keyed weakly, so a response replaced or closed takes its entry with it.
            return responseErrors.GetValue(tabs.Active.Response, ResponseErrors.Parse);
        }
    }

    readonly ConditionalWeakTable<string, IReadOnlyList<ResponseError>> responseErrors = new();

    /// <summary>
    /// Takes the field an error points at out of the operation. Useful after a broad exploratory
    /// query where a few fields failed and the rest returned: this gets to the subset that works
    /// without hand-editing, which is the whole reason a generated query is worth running.
    /// </summary>
    /// <remarks>
    /// Deliberately per error rather than one button that strips them all. Removal is not always
    /// the right answer — a field that failed for want of an argument wants the argument — so the
    /// choice stays with the reader, one field at a time.
    /// </remarks>
    async Task RemoveErroredField(ResponseError error)
    {
        if (operationEditor is null)
        {
            return;
        }

        var text = await operationEditor.GetValue();
        // The tab records the operation a run chose whenever the document held more than one, and
        // the error belongs to that operation alone.
        var removed = FieldRemover.Remove(text, error.Path, tabs.Active.OperationName);
        if (removed is null)
        {
            // The operation that ran is gone, the path does not resolve against what the editor
            // holds now, or the field is all the operation selects. Either way there is no edit to
            // make that leaves a valid document.
            statusLine = $"Could not remove {error.PathText} from the operation.";
            return;
        }

        await operationEditor.SetValue(removed);
        statusLine = $"Removed {error.PathText} from the operation.";
    }

    // ---- Query builder ----

    /// <summary>
    /// Applies a query builder edit to what the operation editor holds right now — which can be a
    /// keystroke or two ahead of the tab the tree was drawn from — as one step of the editor's undo.
    /// </summary>
    /// <remarks>
    /// Only the span that changed is replaced, through ExecuteEdits rather than SetValue: SetValue
    /// would wipe the undo stack, which is the obvious way back from a click on the wrong box, and put
    /// the caret back at the start of the document. Read with LF line ends, which is what the edits
    /// splice and what the offsets are counted in; monaco writes the model's own line ends back.
    /// </remarks>
    async Task ApplyBuilderEdit(Func<string, string?> edit)
    {
        if (operationEditor is null ||
            operationModel is null)
        {
            return;
        }

        var text = await operationModel.GetValue(EndOfLinePreference.LF, false);
        var edited = edit(text);
        if (edited is null ||
            edited == text)
        {
            return;
        }

        var limit = Math.Min(text.Length, edited.Length);
        var prefix = 0;
        while (prefix < limit &&
               text[prefix] == edited[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < limit - prefix &&
               text[text.Length - 1 - suffix] == edited[edited.Length - 1 - suffix])
        {
            suffix++;
        }

        var inserted = edited[prefix..^suffix];
        await operationEditor.PushUndoStop();
        await operationEditor.ExecuteEdits(
            "blazorql-builder",
            [
                new()
                {
                    Range = new LineIndex(text).Range(prefix, text.Length - suffix),
                    Text = inserted
                }
            ],
            (List<Selection>?) null);
        await operationEditor.PushUndoStop();

        // What went in is brought into view; a removal leaves the view where the reader was. By line
        // only: revealing the span itself scrolls sideways to the end of a long argument list, and
        // leaves every shorter line looking empty.
        if (inserted.Length > 0)
        {
            var (line, _) = new LineIndex(edited).LineColumn(prefix);
            await operationEditor.RevealLineInCenterIfOutsideViewport(line, null);
        }

        // Recorded now rather than when the editor's change debounce lands, so the tree redraws
        // from the edited text on this render instead of flickering back to the old one first.
        tabs.Active.Query = edited;
        SchedulePersist();
    }

    /// <summary>
    /// Keeps the variables document in step with a builder edit that declared or dropped a variable.
    /// Written whole, as one undoable edit, since the document is rewritten as JSON.
    /// </summary>
    async Task ApplyBuilderVariablesEdit(Func<string, string?> edit)
    {
        if (editorTools?.VariablesEditor is not { } editor ||
            variablesModel is null)
        {
            return;
        }

        var text = await variablesModel.GetValue(EndOfLinePreference.LF, false);
        var edited = edit(text);
        if (edited is null ||
            edited == text)
        {
            return;
        }

        await editor.PushUndoStop();
        await editor.ExecuteEdits(
            "blazorql-builder",
            [
                new()
                {
                    Range = new LineIndex(text).Range(0, text.Length),
                    Text = edited
                }
            ],
            (List<Selection>?) null);
        await editor.PushUndoStop();

        tabs.Active.Variables = edited;
        SchedulePersist();
    }

    // ---- History + dialogs ----

    /// <summary>Clicking a history item loads it into the active tab's editors.</summary>
    async Task LoadHistoryItem(HistoryItem item)
    {
        // A persisted-open history pane is on screen for the render that creates the editors, so a
        // click can arrive before there is anywhere to put the item.
        if (operationEditor is null)
        {
            return;
        }

        var tab = tabs.Active;
        tab.Query = item.Query;
        tab.Variables = item.Variables ?? "";
        if (IsHeadersEditorEnabled && item.Headers is not null)
        {
            tab.Headers = item.Headers;
        }

        await operationEditor.SetValue(tab.Query);
        if (editorTools?.VariablesEditor is { } variablesEditor)
        {
            await variablesEditor.SetValue(tab.Variables);
        }

        if (IsHeadersEditorEnabled &&
            editorTools?.HeadersEditor is { } headersEditor)
        {
            await headersEditor.SetValue(tab.Headers);
        }

        SchedulePersist();
    }

    /// <summary>
    /// A document generated from the documentation explorer goes into a new tab, unless the active
    /// tab is blank — then it takes the blank tab rather than leaving it behind.
    /// </summary>
    /// <summary>
    /// Puts a generated document on the clipboard rather than in the editor. The route a fragment
    /// takes, since a document of one fragment has no operation to run - and a shortcut for a query
    /// that is wanted somewhere other than this tab.
    /// </summary>
    async Task CopyGenerated(string generated)
    {
        await module!.Invoke("copyText", generated);
        statusLine = "Copied to the clipboard.";
    }

    async Task LoadGeneratedQuery(string query)
    {
        if (operationEditor is null)
        {
            return;
        }

        AbandonRun();
        pickerOpen = false;
        await SaveActiveTab();
        if (!string.IsNullOrWhiteSpace(tabs.Active.Query))
        {
            tabs.Add("", DefaultHeaders ?? "");
        }

        tabs.Active.Query = query;
        await LoadActiveTab();
        SchedulePersist();
    }

    // The dialogs wait for boot too: settings would show values the stored ones are about to
    // replace, and an import would open tabs the stored ones are about to replace. Short keys has
    // nothing to wait for, and waits only so that every control behaves alike during boot.

    void OpenSettings() =>
        settingsOpen = hydrated;

    void CloseSettings() =>
        settingsOpen = false;

    void OpenShortKeys() =>
        shortKeysOpen = hydrated;

    void CloseShortKeys() =>
        shortKeysOpen = false;

    void OpenImport() =>
        importOpen = operationEditor is not null;

    void CloseImport() =>
        importOpen = false;

    void CancelPendingRun() =>
        pendingRun = null;

    /// <summary>
    /// Sends the held run: the query the errors were listed for, which is what the user agreed to
    /// send.
    /// </summary>
    Task RunAnyway()
    {
        if (pendingRun is not { } run)
        {
            return Task.CompletedTask;
        }

        pendingRun = null;
        return Run(run.Query, run.OperationName, run.MultipleOperations, confirmed: true);
    }

    /// <summary>
    /// Turns imported requests into tabs, one each, the way a generated document becomes one: the
    /// active tab is taken while it is still blank rather than being stranded behind the import.
    /// </summary>
    async Task ImportRequests(IReadOnlyList<ImportedRequest> requests)
    {
        importOpen = false;
        if (operationEditor is null ||
            requests.Count == 0)
        {
            return;
        }

        AbandonRun();
        pickerOpen = false;
        await SaveActiveTab();
        foreach (var request in requests)
        {
            if (!string.IsNullOrWhiteSpace(tabs.Active.Query))
            {
                tabs.Add("", DefaultHeaders ?? "");
            }

            var tab = tabs.Active;
            tab.Query = request.Query;
            tab.Variables = request.Variables;
            tab.OperationName = request.OperationName;
            if (IsHeadersEditorEnabled &&
                request.Headers.Length > 0)
            {
                // Imported headers replace the host's defaults rather than merging into them: a
                // hybrid of the two describes no request that was ever sent, and the merge rule
                // that looks most sensible (imported wins) would make a default Authorization
                // appear or vanish depending on whether the capture happened to mention one. A
                // request whose headers were all filtered away keeps the defaults, since nothing
                // there is being contradicted.
                tab.Headers = request.Headers;
            }
        }

        await LoadActiveTab();
        // After LoadActiveTab, which clears the status line for the tab it has just loaded.
        statusLine = ImportStatus(requests);
        SchedulePersist();
    }

    string ImportStatus(IReadOnlyList<ImportedRequest> requests)
    {
        var text = requests.Count == 1
            ? "Imported 1 request"
            : $"Imported {requests.Count} requests";

        // The dialog is gone by now, so this is the only place the filtered-header count can be
        // reported — and it is the one fact the editors themselves do not show.
        var request = requests[0];
        if (IsHeadersEditorEnabled &&
            request.HeadersFound > 0)
        {
            return $"{text} · {request.HeadersImported} of {request.HeadersFound} headers imported";
        }

        return text;
    }

    static readonly Dictionary<string, string> emptyHeaders = [];

    // ---- Coordinate helpers (Monaco is 1-based line/column; the language services use offsets) ----

    public async ValueTask DisposeAsync()
    {
        callbacks.PaneResize -= OnPaneResize;
        callbacks.GlobalShortcut -= OnGlobalShortcut;
        // A schema load or a run still in flight belongs to this component, so it stops, and is
        // disowned too: one that lands anyway would otherwise parse a schema, build a validator
        // and write to the response editor of a component that is gone, which throws on the
        // disposed module and throws again from the catch that reports it.
        schemaLoad?.Cancel();
        schemaGeneration++;
        AbandonRun();
        statePersist.Dispose();
        paneDebounce.Dispose();
        operationChangeDebounce.Dispose();
        variablesChangeDebounce.Dispose();
        headersChangeDebounce.Dispose();
        responseChangeDebounce.Dispose();
        diagnosticsDebounce.Dispose();
        if (providers.TryGetValue(JS, out var registration) &&
            ReferenceEquals(registration.Active, this))
        {
            registration.Active = null;
        }

        reference?.Dispose();
        // The editors can close and reopen — a route change is enough. The models must go with
        // them or the next instance would collide with the leaked models' uris.
        await NamedModels.Dispose(operationModel);
        await NamedModels.Dispose(variablesModel);
        await NamedModels.Dispose(headersModel);
        await NamedModels.Dispose(responseModel);
        if (module is not null)
        {
            await module.DisposeAsync();
        }
    }

    /// <summary>
    /// The standard introspection query, as graphql-js emits it: descriptions, deprecated members,
    /// and nine levels of type nesting.
    /// </summary>
    /// <param name="draftAdditions">
    /// Whether to ask for the four members later spec drafts added - <c>__Schema.description</c>,
    /// <c>__Type.specifiedByURL</c>, <c>__Directive.isRepeatable</c>, and deprecation on input
    /// values, which is the isDeprecated/deprecationReason pair plus the <c>includeDeprecated</c>
    /// arguments that reach them.
    /// </param>
    /// <remarks>
    /// graphql-js leaves every one of these off by default, because a server is free not to
    /// implement them and one that has not rejects the entire document rather than omitting a
    /// field - GraphQL.NET, for one, gates them behind schema features that default to off. They
    /// are worth asking for, because they are what the doc explorer shows; they are not worth
    /// failing over, hence the retry in <see cref="LoadSchema"/>.
    /// </remarks>
    internal static string IntrospectionQuery(bool draftAdditions)
    {
        var schemaDescription = draftAdditions ? "description" : "";
        var specifiedBy = draftAdditions ? "specifiedByURL" : "";
        var isRepeatable = draftAdditions ? "isRepeatable" : "";
        // fields() and enumValues() have carried this argument since long before the drafts; only
        // args() and inputFields() are part of the input-value deprecation addition.
        var deprecatedInputs = draftAdditions ? "(includeDeprecated: true)" : "";
        var inputDeprecation = draftAdditions ? "isDeprecated deprecationReason" : "";

        return $$"""
            query IntrospectionQuery {
              __schema {
                {{schemaDescription}}
                queryType { name kind }
                mutationType { name kind }
                subscriptionType { name kind }
                types { ...FullType }
                directives {
                  name
                  description
                  {{isRepeatable}}
                  locations
                  args{{deprecatedInputs}} { ...InputValue }
                }
              }
            }

            fragment FullType on __Type {
              kind
              name
              description
              {{specifiedBy}}
              fields(includeDeprecated: true) {
                name
                description
                args{{deprecatedInputs}} { ...InputValue }
                type { ...TypeRef }
                isDeprecated
                deprecationReason
              }
              inputFields{{deprecatedInputs}} { ...InputValue }
              interfaces { ...TypeRef }
              enumValues(includeDeprecated: true) {
                name
                description
                isDeprecated
                deprecationReason
              }
              possibleTypes { ...TypeRef }
            }

            fragment InputValue on __InputValue {
              name
              description
              type { ...TypeRef }
              defaultValue
              {{inputDeprecation}}
            }

            fragment TypeRef on __Type {
              kind
              name
              ofType {
                kind
                name
                ofType {
                  kind
                  name
                  ofType {
                    kind
                    name
                    ofType {
                      kind
                      name
                      ofType {
                        kind
                        name
                        ofType {
                          kind
                          name
                          ofType {
                            kind
                            name
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
            """;
    }

    // Adapted from GraphiQL's welcome comment, with BlazorQL's shortcut spellings.
    internal const string WelcomeQuery =
        """
        # Welcome to BlazorQL
        #
        # BlazorQL is an in-browser tool for writing, validating, and testing
        # GraphQL queries.
        #
        # Type queries into this side of the screen, and you will see intelligent
        # typeaheads aware of the current GraphQL type schema and live syntax and
        # validation errors highlighted within the text.
        #
        # GraphQL queries typically start with a "{" character. Lines that start
        # with a # are ignored.
        #
        # An example GraphQL query might look like:
        #
        #     {
        #       field(arg: "value") {
        #         subField
        #       }
        #     }
        #
        # Keyboard shortcuts:
        #
        #   Prettify query:  Shift-Ctrl-P (or press the prettify button)
        #
        #  Merge fragments:  Shift-Ctrl-M (or press the merge button)
        #
        #        Run Query:  Ctrl-Enter (or press the play button)
        #
        #    Auto Complete:  Space (or just start typing)
        #

        """;
}
