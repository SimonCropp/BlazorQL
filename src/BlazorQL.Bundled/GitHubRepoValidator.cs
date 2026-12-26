using System.Text.RegularExpressions;

/// <summary>
/// Checks <see cref="BlazorQLIdeOptions.GitHubRepo"/> when the IDE is mounted. BlazorBoot resolves the
/// value against https://github.com/ as it is, so a mistyped one still makes a link, to the wrong page,
/// and nobody would see it until a start had failed.
/// </summary>
static partial class GitHubRepoValidator
{
    // An owner has no dot in it, which is what tells owner/name from a url with its scheme left off.
    [GeneratedRegex(@"\A[A-Za-z0-9_-]+/[A-Za-z0-9._-]+\z")]
    private static partial Regex OwnerAndName();

    public static void Validate(string? repo)
    {
        // Blank is off, the same as null, so an empty configuration value can be passed straight through.
        if (string.IsNullOrWhiteSpace(repo) ||
            OwnerAndName().IsMatch(repo) ||
            IsRepositoryUrl(repo))
        {
            return;
        }

        // The value is left out of the message, as a url can carry credentials.
        throw new ArgumentException(
            $"{nameof(BlazorQLIdeOptions)}.{nameof(BlazorQLIdeOptions.GitHubRepo)} must be 'owner/name', or an http or https url of a repository with no credentials in it, such as 'https://github.example.com/owner/name'.");
    }

    static bool IsRepositoryUrl(string repo)
    {
        if (!Uri.TryCreate(repo, UriKind.Absolute, out var url))
        {
            return false;
        }

        // The page is served to the browser, so credentials in the url would be published with it.
        return (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp) &&
               url.UserInfo.Length == 0 &&
               OwnerAndName().IsMatch(url.AbsolutePath.Trim('/'));
    }
}
