# Getting started

BlazorQL ships as a Razor Class Library for Blazor WebAssembly. One component, one required parameter.

The component runs under WebAssembly only. It reads its stored state (tabs, history, settings) with synchronous JS calls, which only WebAssembly's in-process runtime allows, so under Blazor Server, or the Auto render mode while it is still running on the server, it fails as it boots. To put the IDE in any other ASP.NET Core app, Blazor Server included, use [BlazorQL.Bundled](bundled.md), which serves the same IDE as a WebAssembly page of its own from one `MapBlazorQL` call.


## Install

```
dotnet add package BlazorQL
dotnet add package BlazorBoot
```

BlazorQL starts the app through [BlazorBoot](https://github.com/SimonCropp/BlazorBoot) and depends on it, so BlazorBoot's scripts and stylesheet reach the app through BlazorQL alone. The second package reference is for BlazorBoot's build target, which runs only in a project that references BlazorBoot directly: it writes `blazor-boot-version.js`, the version the loading screen shows, and the file sizes behind its download percentage. Without it the app still starts, but `blazor-boot-version.js` is a 404 and the loading screen shows neither.


## Wire up index.html

The editors are Monaco, delivered by the BlazorMonaco package the component depends on. The host page links the stylesheets, puts BlazorBoot's loading screen inside the app's root element (the app replaces it once it renders), and loads Monaco before Blazor starts (the editor components need `window.monaco` the moment they first render):

```html
<head>
    ...
    <link rel="stylesheet" href="_content/BlazorBoot/boot.css" />
    <link rel="stylesheet" href="_content/BlazorQL/blazorql.css" />
    <link rel="stylesheet" href="_content/BlazorMonaco/lib/monaco-editor/min/vs/editor/editor.main.css" />
</head>
<body>
    <div id="app">
        <div class="blazor-boot">
            <div class="blazor-boot-spinner"></div>
            <p class="blazor-boot-message">Loading…</p>
            <p class="blazor-boot-progress"></p>
            <p class="blazor-boot-version"></p>
            <p class="blazor-boot-error" hidden></p>
        </div>
    </div>
    ...
    <script src="_content/BlazorMonaco/jsInterop.js"></script>
    <script src="_content/BlazorMonaco/lib/monaco-editor/min/vs/loader.js"></script>
    <script src="_content/BlazorMonaco/lib/monaco-editor/min/vs/editor/editor.main.js"></script>
    <script src="_framework/blazor.webassembly.js" autostart="false"></script>
    <script src="blazor-boot-version.js"></script>
    <script src="_content/BlazorBoot/boot.js"></script>
    <script src="_content/BlazorQL/blazorql-boot.js"></script>
</body>
```

`blazorql-boot.js` is shipped in the package: `autostart="false"` plus its `require` call removes the race between the AMD loader publishing Monaco and Blazor rendering the first editor, and once Monaco is in, it calls `BlazorBoot.start` (or, on a page that does not load `boot.js`, Blazor's own start). It is a file rather than an inline script so the page runs under `script-src 'self'` — inline it instead and the app needs `'unsafe-inline'` or a nonce. See the sample's `wwwroot/index.html` for the full page.

BlazorBoot keeps a failed start from looking like a slow one. It retries a framework download that fails, and its loading screen shows the build's version, the percentage downloaded, and, when the app cannot start — a download that keeps failing, or a browser with WebAssembly turned off, as Lockdown Mode does on an iPhone — the reason, instead of leaving the spinner up with the error only in the console. Each part of the loading screen is optional: leave out `blazor-boot-progress`, say, for no percentage. `blazorql.css` colours it in the IDE's palette; a page that sets BlazorBoot's `--blazor-boot-*` custom properties itself overrides that (see BlazorBoot's readme, Theming).

To let a reader report a failed start, name a GitHub repository on the script's tag, as `owner/name` or a url for GitHub Enterprise. The loading screen then links to a new issue there, filled in with the error, its stack trace, the build and the browser:

```html
<script src="_content/BlazorQL/blazorql-boot.js" data-github-repo="owner/app"></script>
```

There is no link when the browser has WebAssembly turned off, since nothing in the app can put that right. The attribute is not checked, so give a url its scheme (`https://github.example.com/owner/app`): without one the link goes to the wrong page.

It is off without the attribute, because the stack trace names the address the page was served from: for an app on a private network, name a private repository.

If the app sends a `Content-Security-Policy` header, it needs widening before any of this runs — a `'self'` policy blocks the .NET runtime, Monaco's icon font and its language workers. See [Content Security Policy](csp.md).


## Render the IDE

Pick a fetcher and hand it to the component. Against an HTTP endpoint:

```razor
@using BlazorQL

<BlazorQLIde Fetcher="fetcher" />

@code {
    readonly IGraphQLFetcher fetcher = new HttpFetcher("https://example.com/graphql");
}
```

The component fills its container — give it a full-height parent. The sample wraps it like this:

```css
.sample-shell {
    display: flex;
    flex-direction: column;
    height: 100%;
}
```

On boot the component introspects through the fetcher, feeds the schema to the editors, and everything lights up: completion, validation, docs, execution.


## Parameters

| Parameter | Default | Purpose |
| --- | --- | --- |
| `Fetcher` (required) | — | Transports requests, introspection included. |
| `DefaultQuery` | welcome text | Seed for the first tab. |
| `DefaultHeaders` | — | Headers seed for new tabs. |
| `ShouldPersistHeaders` | `false` | Persist the headers editor across reloads (opt-in — headers often carry tokens). |
| `IsHeadersEditorEnabled` | `true` | `false` hides the Headers tab entirely. |
| `ForcedTheme` / `DefaultTheme` | system | Pin or seed the theme. |
| `MaxHistoryLength` | 20 | Non-favorite history cap. |
| `StorageNamespace` | `blazorql` | localStorage key prefix. |
| `ConfirmCloseTab` | — | Async veto for tab closes. |
| `Logo` / `ToolbarContent` / `FooterContent` | — | Render fragments for the header logo, extra toolbar buttons, and the response footer. |

One `<BlazorQLIde/>` per page. The language providers are registered with the page's monaco and routed to the live instance by model uri, so a second one on the same page would answer for the first.
