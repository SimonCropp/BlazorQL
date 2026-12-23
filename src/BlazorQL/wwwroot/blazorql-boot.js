// Starts the app through BlazorBoot, once Monaco is actually there. Load it last, after Monaco's
// loader and editor.main.js, blazor.webassembly.js (with autostart="false"),
// blazor-boot-version.js and _content/BlazorBoot/boot.js.
//
// The editor.main.js tag only *registers* the module with the AMD loader; the loader then fetches
// the bundle's chunks and publishes window.monaco some time later. Blazor's own boot races that,
// and the editor components call monaco.editor.create the moment they first render — so whichever
// finishes second decides whether the page gets editors at all. Requiring the module before
// starting removes the race in both directions; the errorback still starts the app if Monaco
// genuinely fails to load.
//
// BlazorBoot does the rest: it retries a framework download that fails, and its loading screen
// (.blazor-boot in the page) shows the build's version, the percentage downloaded, and why the app
// could not start, including a browser with WebAssembly turned off.
//
// With data-github-repo="owner/name" on this script's tag, the loading screen of an app that could
// not start also links to a new issue on that repository, filled in with the error. The page names
// the repository, and there is no default: this file runs in other people's apps, whose failures are
// theirs to hear of.
//
// A page that does not load boot.js, one written for an earlier BlazorQL, still starts: with
// Blazor's own start, so without BlazorBoot's retries or loading screen.
//
// A file rather than an inline script so that no part of the page needs 'unsafe-inline' or a
// nonce: script-src 'self' covers it. See docs/csp.md.
(() => {
    // Read now: once Monaco is in and start runs, there is no current script.
    const gitHubRepo = document.currentScript?.dataset.githubRepo;

    const start = () => {
        if (typeof BlazorBoot === 'undefined') {
            Blazor.start();
            return;
        }

        BlazorBoot.start({ name: 'BlazorQL', gitHubRepo });
    };

    require(['vs/editor/editor.main'], start, start);
})();
