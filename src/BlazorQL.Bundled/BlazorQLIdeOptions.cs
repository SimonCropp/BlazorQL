namespace BlazorQL;

/// <summary>
/// Configures the hosted IDE. Everything here is serialized into the page, so it is visible to
/// anyone who can reach the endpoint — never put a secret in <see cref="DefaultHeaders"/>.
/// </summary>
public sealed class BlazorQLIdeOptions
{
    /// <summary>
    /// Where the IDE posts queries and mutations. Root-relative (the default) or absolute. A ws://
    /// or wss:// url makes the whole session run over graphql-transport-ws.
    /// </summary>
    /// <remarks>
    /// Root-relative is relative to the app, the way routes are: under a path base or an IIS virtual
    /// directory <c>/app</c>, <c>/graphql</c> is <c>/app/graphql</c>. Give an absolute url to reach
    /// anywhere else on the origin.
    /// </remarks>
    public string Endpoint { get; set; } = "/graphql";

    /// <summary>
    /// A separate graphql-transport-ws endpoint for subscriptions, the way GraphiQL pairs url with
    /// subscriptionUrl. Null runs everything through <see cref="Endpoint"/>.
    /// </summary>
    public string? SubscriptionEndpoint { get; set; }

    /// <summary>The query a fresh tab starts with.</summary>
    public string? DefaultQuery { get; set; }

    /// <summary>The request headers a fresh tab starts with, as a JSON object.</summary>
    public string? DefaultHeaders { get; set; }

    public bool IsHeadersEditorEnabled { get; set; } = true;

    /// <summary>
    /// Whether headers survive a reload. Off by default because headers usually hold credentials,
    /// and persisting them writes those to local storage.
    /// </summary>
    public bool ShouldPersistHeaders { get; set; }

    public int MaxHistoryLength { get; set; } = 20;

    /// <summary>
    /// Namespaces the IDE's local-storage keys. Null, the default, derives it from the app and the
    /// mount — <c>blazorql/Orders/blazorql</c> for an app named Orders at
    /// <see cref="BlazorQLIdeEndpointRouteBuilderExtensions.DefaultPattern"/>. localStorage is
    /// scoped to an origin rather than to a path, so a constant default would hand every IDE ever
    /// served from a host the same keys — which is how a mount here ends up opening the tabs of an
    /// unrelated app that once ran on the same port.
    /// </summary>
    /// <remarks>
    /// The app is <see cref="IHostEnvironment.ApplicationName"/>, which is the entry assembly's
    /// name unless the app sets the <c>applicationName</c> configuration key. Name a namespace here
    /// to keep storage across an assembly rename, or to share one deliberately between two mounts.
    /// </remarks>
    public string? StorageNamespace { get; set; }

    public IdeTheme DefaultTheme { get; set; } = IdeTheme.System;

    /// <summary>Pins the theme and hides the setting. Null lets the user choose.</summary>
    public IdeTheme? ForcedTheme { get; set; }

    /// <summary>The browser tab title.</summary>
    public string DocumentTitle { get; set; } = "GraphQL IDE";

    /// <summary>
    /// The GitHub repository to report a failed start to, as <c>owner/name</c> or a url for GitHub
    /// Enterprise. The loading screen then links to a new issue there, filled in with the error and
    /// its stack trace, when the IDE cannot start. Null, the default, shows the error with no link, and
    /// so does a browser with WebAssembly turned off, which nothing in the app can put right.
    /// </summary>
    /// <remarks>
    /// Mounting the IDE throws an <see cref="ArgumentException"/> for anything else: a url needs its
    /// scheme, and cannot have credentials in it.
    /// <para>
    /// The app's own repository rather than BlazorQL's: a start that fails is usually down to how the
    /// page is hosted. The stack trace names the address the page was served from, so for an app on a
    /// private network this should be a private repository.
    /// </para>
    /// </remarks>
    public string? GitHubRepo { get; set; }

    /// <summary>
    /// Overrides the base path baked into the page, and the one the bare mount redirects to. Only
    /// needed behind a reverse proxy that strips a prefix without sending X-Forwarded-Prefix; prefer
    /// UseForwardedHeaders where you can.
    /// </summary>
    public string? BasePathOverride { get; set; }

    /// <summary>
    /// Serves the IDE for unknown extensionless paths under the mount rather than 404ing. Off by
    /// default: the IDE has no client-side routes, and share links travel in the fragment.
    /// </summary>
    public bool MapUnknownPathsToIde { get; set; }

    /// <summary>
    /// The CSP nonce for a request, stamped onto every script element in the page. Only needed to
    /// serve the IDE under an app-wide policy that names a nonce and no host source: the page has
    /// no inline script, so <c>script-src 'self'</c> already runs it and null, the default, renders
    /// no nonce attributes at all.
    /// </summary>
    /// <remarks>
    /// The value has to be the one in that response's own Content-Security-Policy header. Returning
    /// null or an empty string for a request renders that page without the attributes.
    /// <para>
    /// A nonce-only policy also needs <c>'strict-dynamic'</c> to reach the script elements Monaco's
    /// AMD loader injects at runtime, which cannot carry one.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>_.Nonce = context =&gt; (string?) context.Items["CspNonce"];</code>
    /// </example>
    public Func<HttpContext, string?>? Nonce { get; set; }

    /// <summary>
    /// Sends the Content-Security-Policy the IDE needs on the page this mount serves. Off by
    /// default, because a policy is the app's to decide - but knowing which directives the IDE
    /// needs is not, so this is the one line that gets them right.
    /// </summary>
    /// <remarks>
    /// The header is written on the page only, not on the assets, and replaces any policy the
    /// response already carries - an app-wide one assigned by middleware would otherwise block the
    /// IDE's scripts. An app that wants its own policy for the mount leaves this off. The policy
    /// is the same bytes on every request, because the page has nothing in it that a nonce would
    /// cover; setting <see cref="Nonce"/> as well adds that nonce to the header and the page both.
    /// <para>
    /// See <see cref="BlazorQL.ContentSecurityPolicy"/> to fold the same directives into a policy
    /// the app writes on its own.
    /// </para>
    /// </remarks>
    public bool WriteContentSecurityPolicy { get; set; }

    /// <summary>
    /// Applied to the directives before <see cref="WriteContentSecurityPolicy"/> sends them, for
    /// the app's own hardening or to widen one the IDE leaves narrow. Keyed by directive name so an
    /// entry can be added or replaced - appending a duplicate to the header would not override
    /// anything, because the first occurrence of a directive is the one that counts. The order they
    /// come back in carries no meaning; a policy is a set.
    /// </summary>
    /// <example>
    /// <code>
    /// _.ConfigureContentSecurityPolicy = _ =>
    /// {
    ///     _["connect-src"] = "'self' https://api.example.com";
    ///     _["frame-ancestors"] = "'none'";
    /// };
    /// </code>
    /// </example>
    public Action<IDictionary<string, string>>? ConfigureContentSecurityPolicy { get; set; }
}
