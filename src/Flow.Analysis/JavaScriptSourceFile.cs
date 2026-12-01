using Flow.Model;

namespace Flow.Analysis;

/// <summary>A project JavaScript document, optionally sharing the originating Razor page's script context.</summary>
public sealed class JavaScriptSourceFile
{
    private readonly RazorJavaScript analyzer;
    private readonly Func<int, CancellationToken, FlowDiagram>? projectFlow;
    private readonly Dictionary<int, int> analysisIds;
    private readonly HashSet<int> ambiguousOffsets;

    internal JavaScriptSourceFile(string path, string text, RazorJavaScript analyzer,
        Func<int, CancellationToken, FlowDiagram>? projectFlow)
    {
        FilePath = path;
        Text = text;
        this.analyzer = analyzer;
        this.projectFlow = projectFlow;
        var groups = analyzer.Entries.Where(entry => LocalJavaScriptFiles.PathComparer.Equals(entry.Source.FilePath, path))
            .GroupBy(entry => entry.Source.Offset).ToArray();
        var entries = groups.Select(group => group.First()).ToArray();
        ambiguousOffsets = groups.Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        analysisIds = entries.ToDictionary(entry => entry.Source.Offset, entry => entry.Id);
        Entries = entries.Select(entry => entry with { Id = entry.Source.Offset }).ToArray();
    }

    public string FilePath { get; }
    public AnalyzedAnnotationInput? AnnotationInput { get; internal set; }
    public bool HasUniqueEntry(int id) => analysisIds.ContainsKey(id) && !ambiguousOffsets.Contains(id);
    public object NavigationContext => analyzer;
    public string Text { get; }
    public IReadOnlyList<SourceBracket> Brackets => analyzer.GetBrackets(FilePath);
    public IReadOnlyList<MethodEntry> Entries { get; }
    public IReadOnlyList<string> Notices => analyzer.Notices;

    public FlowDiagram Analyze(int entryId, CancellationToken token = default)
    {
        var analysisId = analysisIds[entryId];
        var flow = projectFlow is null ? analyzer.Analyze(analysisId, token) : projectFlow(analysisId, token);
        return flow with { Notices = flow.Notices.Concat(Notices).Distinct(StringComparer.Ordinal).ToArray() };
    }

    internal IEnumerable<RazorJavaScript.CallSite> CallSites(CancellationToken token) => analyzer.CallSites(null, token);

    internal JavaScriptSourceFile? OpenScript(string path)
    {
        var script = analyzer.OpenScript(path, projectFlow);
        if (script is not null) script.AnnotationInput = AnnotationInput?.ForScript(script);
        return script;
    }

    internal static JavaScriptSourceFile Open(RazorJavaScriptFragment fragment, LocalJavaScriptFiles local,
        CancellationToken token, bool collectSourceBrackets)
    {
        var path = fragment.Source.FilePath!;
        var analyzer = new RazorJavaScript(fragment.Text, path, [fragment], (specifier, origin) =>
            local.ResolveImport(specifier, origin, "", null, false) is { } dependency
                ? local.Read(dependency, module: true, token) : null, token, standalone: true,
            collectSourceBrackets: collectSourceBrackets);
        var script = analyzer.OpenScript(path)!;
        if (collectSourceBrackets)
            script.AnnotationInput = new(path, AnnotationInputEvidence.TextHash(fragment.Text),
                AnnotationInputEvidence.WebHash(path, fragment.Text, true, [], local.LoadedScripts, null,
                    typeof(Acornima.Parser).Module.ModuleVersionId, null), analyzer.Notices.Count == 0, true);
        return script;
    }
}
