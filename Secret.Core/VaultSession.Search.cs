namespace Secret.Core;

public sealed record SearchHit(Entry Entry, string Title, string Location);

public sealed partial class VaultSession
{
    public Task<SearchHit[]> SearchAsync(string query, CancellationToken token = default)
    {
        string term = query.Trim();
        lock (gate)
        {
            RequireOpen();
            token.ThrowIfCancellationRequested();
            if (term.Length == 0) return Task.FromResult(Array.Empty<SearchHit>());

            Catalog index = current;
            var draftTitles = drafts.ToDictionary(pair => pair.Key, pair => pair.Value.Note.Title);
            return ReaderLocked(ct => Task.FromResult(SearchNames(index, draftTitles, term, ct)), token);
        }
    }

    private static SearchHit[] SearchNames(Catalog index, IReadOnlyDictionary<Guid, string> draftTitles,
        string term, CancellationToken token)
    {
        var hits = new List<SearchHit>();
        var folders = index.Folders.ToDictionary(folder => folder.Id);
        var locations = new Dictionary<Guid, string>();
        foreach (Entry entry in index.Entries)
        {
            token.ThrowIfCancellationRequested();
            string title = draftTitles.TryGetValue(entry.Id, out string? draftTitle) && !string.IsNullOrWhiteSpace(draftTitle)
                ? draftTitle.Trim() : entry.Title;
            if (!Contains(title) && !Contains(entry.OriginalName)) continue;

            if (!locations.TryGetValue(entry.FolderId, out string? location))
                locations.Add(entry.FolderId, location = FolderLocation(entry.FolderId, folders));
            hits.Add(new(entry, title, location));
        }
        token.ThrowIfCancellationRequested();
        return hits.OrderBy(hit => hit.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(hit => hit.Location, StringComparer.OrdinalIgnoreCase).ToArray();

        bool Contains(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
    }
}
