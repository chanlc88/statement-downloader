using StatementDownloader.Sites.Recipes;

namespace StatementDownloader.Sites;

/// <summary>What the Settings page and <c>accounts add</c> need to know about a site, whether it's a recipe or code.</summary>
/// <param name="Kind">The account kind it downloads: bill, invoice, statement or receipt.</param>
/// <param name="Options">Site options, by name, with what to put in each.</param>
/// <param name="SignIn">"window" when it signs in in a visible window, otherwise "background".</param>
/// <param name="AcceptsFormerAccounts">It matches documents to the account by number, so <c>formerAccounts</c> is allowed.</param>
public sealed record SiteDescription(string Id, string Name, string Kind, string? Website, string? Notes,
    IReadOnlyDictionary<string, string> Options, string SignIn, bool AcceptsFormerAccounts = false)
{
    public static SiteDescription From(SiteRecipe r) => new(r.Id, r.Name, r.Kind, r.Website, r.Notes, r.Options,
        r.SignIn.YourBrowser || r.SignIn.Attended ? "window" : "background", r.Parse.AccountOption is not null);
}

/// <summary>A site that can describe itself for adding accounts.</summary>
public interface IDescribedSite
{
    SiteDescription Description { get; }
}
