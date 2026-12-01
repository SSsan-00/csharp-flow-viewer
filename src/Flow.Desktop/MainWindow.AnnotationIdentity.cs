using System.IO;
using System.Runtime.CompilerServices;
using Flow.Analysis;
using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private static readonly ConditionalWeakTable<ProjectSession,
        ConditionalWeakTable<AnalyzedAnnotationInput, ConditionalWeakTable<CallExclusions, AnnotationScope>>> annotationScopes = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<MethodEntry>, Dictionary<int, AnnotationOwner>> annotationOwners = new();

    private AnnotationScope BuildAnnotationScope(ProjectFile file, LoadedSource loaded) =>
        project is not null && path is not null ? BuildAnnotationScope(path, project, file, loaded, excludedCalls)
            : new("", file.Path, "", "", null, "", "", "", false);

    private static AnnotationScope BuildAnnotationScope(string projectPath, ProjectSession session, ProjectFile file,
        LoadedSource loaded, CallExclusions exclusions)
    {
        var input = loaded.CSharp?.AnnotationInput ?? loaded.Razor?.AnnotationInput ?? loaded.JavaScript?.AnnotationInput;
        var options = session.Options;
        var language = file.IsRazor ? "Razor" : file.IsJavaScript ? "JavaScript" : "C#";
        var projectFile = Path.GetFullPath(projectPath);
        var sourceFile = Path.GetFullPath(file.Path);
        if (input is null || !StringComparer.Ordinal.Equals(input.File, sourceFile)
            || !StringComparer.Ordinal.Equals(session.ProjectPath, projectFile))
            return new(projectFile, sourceFile, language, options.Configuration, options.TargetFramework, "", "", "", false);

        // The session, the analyzed file generation and the trace settings each have separate lifetimes.
        // Weak keys keep a closed project or an evicted file out of the review cache.
        return annotationScopes.GetOrCreateValue(session).GetOrCreateValue(input).GetValue(exclusions, settings =>
        {
            using var timing = FlowTiming.Log.Measure("annotation-migration-scope");
            return new(projectFile, sourceFile, language, options.Configuration, options.TargetFramework,
                AnnotationInputEvidence.TrackingHash(settings.Patterns), input.Dependencies ?? "", input.InputHash,
                input.Complete && session.Notices.Count == 0);
        });
    }

    private static AnnotationOwner BuildAnnotationOwner(LoadedSource loaded, MethodEntry entry)
    {
        var owners = annotationOwners.GetValue(loaded.Entries, entries =>
        {
            var all = entries.Select(item =>
            {
                var role = loaded.CSharp is not null ? "csharp-declaration"
                    : loaded.Razor?.AnnotationRole(item.Id)
                    ?? (loaded.JavaScript?.AnnotationInput?.Standalone == true ? "standalone-script" : "contextual-script");
                var owner = new AnnotationOwner(item.Signature, item.Source.Offset, item.Source.Length,
                    AnnotationInputEvidence.OwnerOrigin(role, item.NavigationSource.Offset, item.NavigationSource.Length));
                return (item.Id, Owner: owner);
            });
            var mapped = new Dictionary<int, AnnotationOwner>();
            foreach (var group in all.GroupBy(pair => pair.Owner))
            {
                var unique = group.Count() == 1;
                foreach (var pair in group)
                    mapped[pair.Id] = unique && loaded.JavaScript?.HasUniqueEntry(pair.Id) != false
                        ? pair.Owner : pair.Owner with { Origin = "" };
            }
            return mapped;
        });
        return owners.GetValueOrDefault(entry.Id) ?? new(entry.Signature, entry.Source.Offset, entry.Source.Length, "");
    }
}
