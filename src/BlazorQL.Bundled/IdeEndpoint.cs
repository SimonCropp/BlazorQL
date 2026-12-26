using Microsoft.AspNetCore.Routing.Patterns;

/// <summary>
/// Serves one mount of the IDE. Everything except index.html is written straight out of the
/// assembly as brotli; index.html is rendered per base path and cached.
/// </summary>
sealed class IdeEndpoint(BlazorQLIdeOptions options, string prefix, string application)
{
    /// <summary>
    /// Rendered pages, keyed by resolved base href. PathBase can legitimately vary per request
    /// behind a proxy, so this is a small map rather than a single value — and a capped one,
    /// because behind UseForwardedHeaders honouring X-Forwarded-Prefix from an untrusted hop the
    /// set of base hrefs is the client's to choose. Past the cap a page is rendered per request
    /// instead of cached, which costs time and never correctness.
    /// </summary>
    ConcurrentDictionary<string, RenderedIndex> pages = new(StringComparer.Ordinal);

    /// <summary>
    /// The mount as routing matched it: its path, with each route parameter filled in from the
    /// request, and its pattern, with each parameter left as written.
    /// </summary>
    /// <remarks>
    /// Read from the endpoint rather than from the pattern MapBlazorQL was handed, because a route
    /// group adds its prefix to the routes without touching PathBase:
    /// <c>app.MapGroup("/admin").MapBlazorQL()</c> matches <c>/admin/blazorql</c>, and a base href
    /// built from <c>/blazorql</c> alone sends every asset request outside the group. Both endpoints
    /// of a mount resolve the same thing — the assets endpoint is the mount plus its catch-all,
    /// which is no part of the mount. Without a routed endpoint (a test driving the handler
    /// directly) the pattern MapBlazorQL was handed is all there is.
    /// </remarks>
    internal (string Path, string Pattern) Mount(HttpContext context)
    {
        if (context.GetEndpoint() is not RouteEndpoint {RoutePattern: var route})
        {
            return (prefix, prefix);
        }

        var segments = route.PathSegments;
        var count = segments.Count;
        if (count > 0 &&
            segments[count - 1].Parts is [RoutePatternParameterPart {IsCatchAll: true, Name: "path"}])
        {
            count--;
        }

        var path = new StringBuilder();
        var pattern = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            path.Append('/');
            pattern.Append('/');
            foreach (var part in segments[i].Parts)
            {
                switch (part)
                {
                    case RoutePatternLiteralPart literal:
                        path.Append(literal.Content);
                        pattern.Append(literal.Content);
                        break;

                    case RoutePatternSeparatorPart separator:
                        path.Append(separator.Content);
                        pattern.Append(separator.Content);
                        break;

                    case RoutePatternParameterPart parameter:
                        path.Append(context.Request.RouteValues[parameter.Name]);
                        pattern.Append('{').Append(parameter.Name).Append('}');
                        break;
                }
            }
        }

        return (path.ToString(), pattern.ToString());
    }

    /// <summary>
    /// The storage namespace a mount takes when the consumer does not name one:
    /// <c>blazorql/{application}/{mount}</c>, e.g. <c>blazorql/Orders/blazorql</c>.
    /// </summary>
    /// <remarks>
    /// localStorage is keyed by origin and not by path, so every IDE ever served from a host shares
    /// one store. The mount alone does not separate them — two apps that each take the default
    /// mount on the default port, which is the ordinary way to run two services locally, would
    /// derive the same thing — so the app's own identity is what carries it, and the mount then
    /// separates two mounts within that app.
    /// <para>
    /// The mount's pattern, so a route group's prefix is part of it and a group parameter stays as
    /// written: two groups taking the default mount are two IDEs, but one group serving many
    /// tenants is one. The mount rather than the request path, because
    /// <see cref="BlazorQLIdeOptions.MapUnknownPathsToIde"/> serves the same IDE from every
    /// extensionless path beneath it — deriving from the request would give one mount a different
    /// namespace per url the user happened to type. PathBase is out for the same reason: behind a
    /// proxy it varies per request.
    /// </para>
    /// </remarks>
    internal static string ForMount(string application, string prefix)
    {
        var builder = new StringBuilder("blazorql");

        // Empty only where there is no entry assembly to name the app after — a host started from
        // unmanaged code. The mount still separates what it can.
        if (application.Length > 0)
        {
            builder.Append('/');
            builder.Append(application);
        }

        builder.Append(prefix);

        return builder.ToString();
    }

    /// <summary>
    /// How many distinct base hrefs are worth holding renders for. Far above what any real
    /// deployment has, and far below what an unbounded map costs.
    /// </summary>
    const int maxCachedPages = 32;

    /// <summary>How many renders are held. The cap is the point of the map, so it is worth asserting.</summary>
    internal int CachedPages => pages.Count;

    /// <summary>
    /// The slot a nonce-carrying render leaves after every <c>&lt;script</c>, which
    /// <see cref="RenderedIndex.Resolve"/> fills with the request's nonce attribute. Chosen so that
    /// nothing a consumer can put in the page reaches the output as this text: every value
    /// substituted into index.html goes through either the html encoder or the json encoder, and
    /// both escape the angle brackets.
    /// </summary>
    const string noncePlaceholder = "<blazorql-nonce>";

    public async Task Handle(HttpContext context)
    {
        var path = context.Request.RouteValues["path"] as string ?? "";

        if (path.Length == 0)
        {
            await WriteIndex(context);
            return;
        }

        if (!IdeAssets.ByRoute.TryGetValue(path, out var asset))
        {
            if (options.MapUnknownPathsToIde &&
                !Path.HasExtension(path))
            {
                await WriteIndex(context);
                return;
            }

            // Deliberately not the ide: answering a .wasm request with html produces a mime error
            // that reads like a mystery instead of a missing file.
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await WriteAsset(context, asset);
    }

    static async Task WriteAsset(HttpContext context, IdeAsset asset)
    {
        var brotli = AcceptsBrotli(context.Request);
        var response = context.Response;
        var etag = brotli ? asset.ETag : asset.IdentityETag;

        response.Headers.Vary = HeaderNames.AcceptEncoding;
        response.Headers.CacheControl = asset.CacheControl;
        response.Headers.ETag = etag;
        response.ContentType = asset.ContentType;

        if (context.Request.Headers.IfNoneMatch.Contains(etag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        if (brotli)
        {
            // Set before the first byte. The response compression middleware skips any response
            // that already carries a Content-Encoding, which is what keeps a consumer's global
            // UseResponseCompression from encoding these a second time.
            response.Headers.ContentEncoding = "br";
            response.ContentLength = asset.CompressedLength;
            if (HttpMethods.IsHead(context.Request.Method))
            {
                return;
            }

            await using var stream = asset.OpenCompressed();
            await stream.CopyToAsync(response.Body, context.RequestAborted);
            return;
        }

        var bytes = asset.Identity();
        response.ContentLength = bytes.Length;
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        await response.Body.WriteAsync(bytes, context.RequestAborted);
    }

    public async Task WriteIndex(HttpContext context)
    {
        var nonce = options.Nonce?.Invoke(context);
        var response = context.Response;

        if (options.WriteContentSecurityPolicy)
        {
            // Replaces rather than fills in. Security-header middleware commonly assigns an app-wide
            // policy on the way in, and that policy - strict-dynamic with the hashes of the app's
            // own shell, say - blocks every script the IDE loads. Opting in is the app speaking for
            // this page; one that wants its own policy here leaves the option off.
            response.Headers.ContentSecurityPolicy =
                ContentSecurityPolicy.Build(nonce, options.ConfigureContentSecurityPolicy);
        }

        var mount = Mount(context);
        var baseHref = BaseHref(context, mount.Path);
        var appBase = AppBase(context, mount.Path);
        // Both, because one base href can split two ways: /a plus a mount of /b/ide, or /a/b plus
        // /ide. The endpoint is under the app's half.
        var key = $"{baseHref}\n{appBase}";
        if (!pages.TryGetValue(key, out var index))
        {
            index = Render(baseHref, appBase, options.StorageNamespace ?? ForMount(application, mount.Pattern));
            // Racing writers can carry the count a little past the cap, by no more than the number
            // of requests in flight. Locking to make it exact would cost more than the entries do.
            if (pages.Count < maxCachedPages)
            {
                index = pages.GetOrAdd(key, index);
            }
        }

        var page = index.Resolve(nonce);

        response.ContentType = "text/html; charset=utf-8";
        // The page carries the configuration, and the configuration is not part of the url.
        response.Headers.CacheControl = "no-store";
        response.ContentLength = page.Length;

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        await response.Body.WriteAsync(page, context.RequestAborted);
    }

    /// <summary>
    /// The mount's public path, with its trailing slash: the page's base href, and where the bare mount
    /// redirects to.
    /// </summary>
    internal string BaseHref(HttpContext context, string mountPath)
    {
        if (options.BasePathOverride is {Length: > 0} over)
        {
            return over.EndsWith('/') ? over : over + '/';
        }

        var mount = context.Request.PathBase + new PathString(mountPath);
        // ToUriComponent percent-encodes, so a mount with a space or a non-ascii segment still
        // produces a valid href.
        return mount.HasValue ? mount.ToUriComponent() + "/" : "/";
    }

    /// <summary>
    /// The app's public path, without a trailing slash: empty for an app at the origin's root. The
    /// request's path base, or, behind a <see cref="BlazorQLIdeOptions.BasePathOverride"/> that ends
    /// in the mount, the override less the mount. An override that does not end in the mount says
    /// nothing about where the app is.
    /// </summary>
    string AppBase(HttpContext context, string mountPath)
    {
        if (options.BasePathOverride is {Length: > 0} over)
        {
            var trimmed = over.TrimEnd('/');
            if (trimmed.EndsWith(mountPath, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[..^mountPath.Length];
            }
        }

        return context.Request.PathBase.ToUriComponent();
    }

    /// <summary>
    /// A root-relative endpoint names a route of the app — MapGraphQL("/graphql") — so it goes under
    /// the app's public path, the same as the IDE's own routes. Anything else is left for the
    /// browser: an absolute url, a protocol-relative one, or a path relative to the page.
    /// </summary>
    [return: NotNullIfNotNull(nameof(url))]
    static string? UnderApp(string? url, string appBase)
    {
        if (url is null ||
            appBase.Length == 0 ||
            !url.StartsWith('/') ||
            url.StartsWith("//", StringComparison.Ordinal))
        {
            return url;
        }

        return appBase + url;
    }

    /// <summary>The start of the tag for the script that starts the app, as index.html has it.</summary>
    const string bootScript = "<script src=\"_content/BlazorQL/blazorql-boot.js\"";

    RenderedIndex Render(string baseHref, string appBase, string storageNamespace)
    {
        var config = new ClientConfig(
            UnderApp(options.Endpoint, appBase),
            UnderApp(options.SubscriptionEndpoint, appBase),
            options.DefaultQuery,
            options.DefaultHeaders,
            options.IsHeadersEditorEnabled,
            options.ShouldPersistHeaders,
            options.MaxHistoryLength,
            storageNamespace,
            options.DefaultTheme.ToString(),
            options.ForcedTheme?.ToString());

        // The default encoder escapes <, > and &, so a DefaultQuery containing "</script>" cannot
        // break out of the element it is written into. That element is a data block rather than a
        // script: a type the browser does not execute is never checked against script-src, so the
        // configuration costs the page neither 'unsafe-inline' nor a nonce. blazorql-host.js reads
        // it back by id.
        var json = JsonSerializer.Serialize(config, IdeJson.Default.ClientConfig);

        var html = IdeAssets.IndexHtml
            .Replace(
                """<base href="/" />""",
                $"""<base href="{HtmlEncoder.Default.Encode(baseHref)}" /><script type="application/json" id="blazorql-config">{json}</script>""",
                StringComparison.Ordinal)
            .Replace(
                "<title>GraphQL IDE</title>",
                $"<title>{HtmlEncoder.Default.Encode(options.DocumentTitle)}</title>",
                StringComparison.Ordinal);

        // An attribute on the script that starts the app, which reads it off its own tag, so a page
        // written by hand turns it on the same way.
        if (!string.IsNullOrWhiteSpace(options.GitHubRepo))
        {
            html = html.Replace(
                bootScript,
                $"{bootScript} data-github-repo=\"{HtmlEncoder.Default.Encode(options.GitHubRepo)}\"",
                StringComparison.Ordinal);
        }

        // A nonce is only ever the consumer's, and it is per request, while this render is cached
        // per base path - so a mount that has one leaves the slot rather than the value. Nothing in
        // the page needs a nonce to run; this is for an app whose own policy names one and no host
        // source.
        if (options.Nonce is null)
        {
            return new(html, carriesNonce: false);
        }

        // Every script element, though none of them is inline. A policy that names a nonce and no
        // host source has to carry it on the src-based scripts too, and an ignored nonce on those
        // costs nothing. The closing tags start "</", so they are not matched.
        html = html.Replace("<script", $"<script{noncePlaceholder}", StringComparison.Ordinal);

        return new(html, carriesNonce: true);
    }

    /// <summary>
    /// One rendered index.html, cached per base path. A nonce is per request and so cannot be baked
    /// into that cache: a nonce-carrying render holds the placeholder instead, and pays a copy on
    /// the way out. Without one the bytes are final and every request writes the same array.
    /// </summary>
    sealed class RenderedIndex(string html, bool carriesNonce)
    {
        byte[]? rendered = carriesNonce ? null : Encoding.UTF8.GetBytes(html);

        public byte[] Resolve(string? nonce)
        {
            if (rendered is not null)
            {
                return rendered;
            }

            var attribute = nonce is {Length: > 0} ? $" nonce=\"{HtmlEncoder.Default.Encode(nonce)}\"" : "";
            return Encoding.UTF8.GetBytes(html.Replace(noncePlaceholder, attribute, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// Parsed rather than substring-matched: "br;q=0" means the client explicitly refuses brotli,
    /// and a Contains("br") check would read it as acceptance.
    /// </summary>
    static bool AcceptsBrotli(HttpRequest request)
    {
        var header = request.Headers.AcceptEncoding;
        if (header.Count == 0)
        {
            return false;
        }

        if (!StringWithQualityHeaderValue.TryParseList(header, out var encodings))
        {
            return false;
        }

        var wildcard = false;
        foreach (var encoding in encodings)
        {
            var acceptable = encoding.Quality is not 0;
            if (encoding.Value.Equals("br", StringComparison.OrdinalIgnoreCase))
            {
                return acceptable;
            }

            if (encoding.Value.Equals("*", StringComparison.Ordinal))
            {
                wildcard = acceptable;
            }
        }

        return wildcard;
    }
}
