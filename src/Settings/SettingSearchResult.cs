namespace LauncherVI;

// No dependency on the visual tree. A setting's action resolves its current row after the
// destination page has built its content, including pages that recreate controls on entry.
internal sealed record SettingSearchResult(int Category, string Page, string Title, string Description,
    Action? Reveal, string Keywords = "")
{
    public string Context => Reveal is null ? Description :
        string.IsNullOrEmpty(Description) || Description == Page ? Page : Page + "\n" + Description;

    // ListView uses the item's string representation as its default accessible name.
    public override string ToString() =>
        string.IsNullOrWhiteSpace(Context) || Context == Title ? Title : $"{Title}\n{Context}";

    internal static SettingSearchResult[] Find(IEnumerable<SettingSearchResult> entries, string query)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        return entries.Select(item => (Item: item, Score: item.Score(words, query)))
            .Where(hit => hit.Score >= 0).OrderBy(hit => hit.Score)
            // Only break exact-title ties. A field may share a page name, e.g. Updates > Repositories.
            .ThenBy(hit => hit.Score == 0 && hit.Item.Reveal is not null)
            .Select(hit => hit.Item).ToArray();
    }

    private int Score(string[] words, string query)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (Title.Equals(query, comparison)) return 0;
        int score = 0;
        bool direct = false;
        foreach (string word in words)
        {
            if (Title.Contains(word, comparison))
            {
                score += Title.StartsWith(word, comparison) ? 1 : 2;
                direct = true;
            }
            else if (Description.Contains(word, comparison) || Keywords.Contains(word, comparison))
            {
                score += Reveal is null ? 6 : 3;
                direct = true;
            }
            else if (Page.Contains(word, comparison)) score += 4;
            else return -1;
        }
        // A page name by itself should not list every single setting on the page.
        return direct ? score : -1;
    }
}
