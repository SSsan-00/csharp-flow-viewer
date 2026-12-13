namespace Flow.Analysis;

/// <summary>Reuses the immutable Razor projection within a project, not external scripts or analysis results.</summary>
internal sealed class RazorMarkupCache
{
    private const int MaxEntries = 2;
    private const int MaxInputCharacters = 256 * 1024;
    private sealed record Entry(string Path, string Text, RazorImport[] Imports, RazorMarkupDocument Markup);
    private readonly List<Entry> entries = [];

    public RazorMarkupDocument Get(string text, string path, IReadOnlyList<RazorImport> imports, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (text.Length + imports.Sum(import => (long)import.Text.Length) > MaxInputCharacters)
            return new(text, path, imports, token, collectSourceBrackets: true);

        lock (entries)
        {
            var index = entries.FindIndex(entry => entry.Path == path && entry.Text == text
                && entry.Imports.SequenceEqual(imports));
            if (index >= 0)
            {
                var hit = entries[index];
                entries.RemoveAt(index);
                entries.Add(hit);
                return hit.Markup;
            }
        }

        // Never hold the cache lock while running the Razor SDK.
        var markup = new RazorMarkupDocument(text, path, imports, token, collectSourceBrackets: true);
        token.ThrowIfCancellationRequested();
        lock (entries)
        {
            entries.RemoveAll(entry => entry.Path == path);
            if (entries.Count == MaxEntries) entries.RemoveAt(0);
            entries.Add(new(path, text, imports.ToArray(), markup));
        }
        return markup;
    }
}
