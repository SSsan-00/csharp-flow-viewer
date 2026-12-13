using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Flow.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace Flow.Analysis;

public sealed class ProjectLoadException(string message) : Exception(message);

public sealed record ProjectOptions(string Configuration, string? TargetFramework)
{
    public override string ToString() => $"{Configuration}  /  {TargetFramework ?? "既定 TFM"}";
}

public sealed record ProjectSettings(string SdkVersion, IReadOnlyList<ProjectOptions> Options);

public sealed record ProjectFile(DocumentId? Id, string Label, string Path)
{
    public bool IsRazor => Path.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase);
    public bool IsJavaScript => Path.EndsWith(".js", StringComparison.OrdinalIgnoreCase);
    public bool IsHtml => Path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
        || Path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
    public bool IsCss => Path.EndsWith(".css", StringComparison.OrdinalIgnoreCase);
    public bool IsWebSource => IsHtml || IsCss;
    public override string ToString() => Label;
}

public sealed record WebSourceFile(string Text, IReadOnlyList<SourceTagPair> TagPairs, IReadOnlyList<SourceBracket> CssBrackets);

public sealed partial class ProjectSession(MSBuildWorkspace workspace, Project project, string[] notices, string? intermediateDirectory,
    ProjectOptions options, IReadOnlyList<string>? razorFiles = null, IReadOnlyList<string>? javaScriptFiles = null,
    IReadOnlyList<string>? webSourceFiles = null) : IDisposable
{
    public ProjectOptions Options { get; } = options;
    public string ProjectPath => project.FilePath!;
    public IReadOnlyList<string> Notices { get; } = notices;
    public IReadOnlyList<ProjectFile> Files { get; } = project.Documents
        .Where(doc => doc.FilePath is { } path && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
            && (intermediateDirectory is null || !Path.GetRelativePath(intermediateDirectory, path).IsWithinDirectory()))
        .Select(doc => new ProjectFile(doc.Id,
            Path.GetRelativePath(Path.GetDirectoryName(project.FilePath!)!, doc.FilePath!), doc.FilePath!))
        .Concat((razorFiles ?? []).Concat(javaScriptFiles ?? []).Concat(webSourceFiles ?? []).Where(File.Exists)
            .Where(path => intermediateDirectory is null || !Path.GetRelativePath(intermediateDirectory, path).IsWithinDirectory())
            .Select(path => new ProjectFile(null, Path.GetRelativePath(Path.GetDirectoryName(project.FilePath!)!, path), path)))
        .DistinctBy(file => file.Path, PathHelpers.Comparer)
        .OrderBy(file => file.Label, StringComparer.OrdinalIgnoreCase).ToArray();

    private readonly RazorMarkupCache razorMarkup = new();
    private IReadOnlySet<string>? navigableCSharpPaths;
    private IReadOnlySet<string>? javaScriptPaths;
    private IReadOnlyDictionary<string, ProjectFile>? filesByPath;

    private IReadOnlyDictionary<string, ProjectFile> FilesByPath =>
        filesByPath ??= Files.ToDictionary(file => file.Path, PathHelpers.Comparer);

    private LocalJavaScriptFiles LocalScripts() => new(project.FilePath!,
        javaScriptPaths ??= Files.Where(file => file.IsJavaScript).Select(file => file.Path).ToHashSet(PathHelpers.Comparer));

    private IReadOnlySet<string> NavigableCSharpPaths => navigableCSharpPaths ??= Files
        .Where(file => file.Id is not null).Select(file => file.Path)
        .ToHashSet(PathHelpers.Comparer);

    private (Compilation Compilation, Diagnostic[] Diagnostics)? declarationDiagnostics;
    private readonly object declarationLock = new();

    private Diagnostic[] DeclarationDiagnostics(Compilation compilation, CancellationToken token)
    {
        lock (declarationLock)
            if (declarationDiagnostics is { } cached && ReferenceEquals(cached.Compilation, compilation))
                return cached.Diagnostics;
        var diagnostics = compilation.GetDeclarationDiagnostics(token)
            .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning).ToArray();
        token.ThrowIfCancellationRequested();
        lock (declarationLock) declarationDiagnostics = (compilation, diagnostics);
        return diagnostics;
    }

    public async Task<SourceFile> ReadAsync(ProjectFile file, CancellationToken token)
    {
        var document = file.Id is { } id ? project.GetDocument(id) : null;
        if (document is null) throw new ProjectLoadException("対象の C# ファイルが見つかりません。");
        var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false)
            ?? throw new ProjectLoadException("コンパイルとセマンティックモデルを取得できません。");
        var diagnostics = model.GetDiagnostics(cancellationToken: token)
            .Concat(DeclarationDiagnostics(model.Compilation, token))
            .Where(item => item.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .DistinctBy(item => (item.Id, item.Location))
            .GroupBy(item => (item.Id, item.Severity))
            .Select(group =>
            {
                var lines = group.Where(item => item.Location.SourceTree == model.SyntaxTree)
                    .Select(item => item.Location.GetLineSpan().StartLinePosition.Line + 1).Distinct().Take(8).ToArray();
                return $"{(group.Key.Severity == DiagnosticSeverity.Error ? "解析は部分的" : "警告")} · {group.Key.Id} × {group.Count()}" +
                    (lines.Length == 0 ? "" : $"（選択ファイル L{string.Join(", L", lines)}）");
            }).ToList();
        if (workspace.Diagnostics.Any(item => item.Kind == WorkspaceDiagnosticKind.Failure)
            && !Notices.Any(item => item.StartsWith("解析は部分的", StringComparison.Ordinal)))
            diagnostics.Add("解析は部分的 · プロジェクトの参照解決に失敗しました。");
        var dependencies = AnnotationInputEvidence.CompilationHash(model.Compilation, NavigableCSharpPaths, token);
        return new SourceFile(model, diagnostics, token, NavigableCSharpPaths)
        {
            AnnotationInput = new(file.Path, AnnotationInputEvidence.TextHash(model.SyntaxTree.GetText(token).ToString()),
                dependencies, dependencies is not null && Notices.Count == 0 &&
                !workspace.Diagnostics.Any(item => item.Kind == WorkspaceDiagnosticKind.Failure), false)
        };
    }

    /// <summary>Reads a Razor document without executing it, then resolves its PageModel using the loaded compilation.</summary>
    public Task<RazorSourceFile> ReadRazorAsync(ProjectFile file, CancellationToken token) =>
        PageModelResolver.ReadAsync(project, file, Files, LocalScripts(), token, markupCache: razorMarkup);

    public Task<JavaScriptSourceFile> ReadJavaScriptAsync(ProjectFile file, CancellationToken token,
        RazorSourceFile? razorContext = null, JavaScriptSourceFile? jsContext = null) =>
        ReadJavaScriptAsync(file, token, razorContext, jsContext, collectSourceBrackets: true);

    private Task<JavaScriptSourceFile> ReadJavaScriptAsync(ProjectFile file, CancellationToken token,
        RazorSourceFile? razorContext, JavaScriptSourceFile? jsContext, bool collectSourceBrackets)
    {
        token.ThrowIfCancellationRequested();
        if (!file.IsJavaScript || !Files.Contains(file))
            throw new ProjectLoadException("対象の JavaScript ファイルが見つかりません。");
        if ((razorContext?.OpenScript(file.Path) ?? jsContext?.OpenScript(file.Path)) is { } existing)
            return Task.FromResult(existing);
        var local = LocalScripts();
        var fragment = local.Read(file.Path, module: false, token)
            ?? throw new ProjectLoadException("JavaScript ファイルを読み込めません。サイズまたはファイルの場所を確認してください。");
        return Task.FromResult(JavaScriptSourceFile.Open(fragment, local, token, collectSourceBrackets));
    }

    public WebSourceFile ReadWebSource(ProjectFile file, CancellationToken token)
    {
        if (!file.IsWebSource || !Files.Contains(file))
            throw new ProjectLoadException("対象の HTML/CSS ファイルが見つかりません。");
        var local = new LocalJavaScriptFiles(project.FilePath!, new HashSet<string>(PathHelpers.Comparer) { file.Path });
        var text = local.ReadSourceText(file.Path, token)
            ?? throw new ProjectLoadException("HTML/CSS ファイルを読み込めません。サイズまたはファイルの場所を確認してください。");
        if (file.IsCss) return new(text, [], CssSourceBrackets.Read(text, 0, text.Length, token).ToArray());
        var html = new RazorMarkupReader(null, text, token, collectGuides: true);
        return new(text, html.TagPairs, html.CssBrackets);
    }

    public void Dispose() => workspace.Dispose();
}

public static class ProjectLoader
{
    public static async Task<ProjectSettings> InspectAsync(string path, CancellationToken token)
    {
        var initial = await EvaluateAsync(path, DesignTimeProperties(), token).ConfigureAwait(false);
        var options = DefaultOptions(initial);
        return await FinishInspectionAsync(path, initial, options, token).ConfigureAwait(false);
    }

    public static async Task<(ProjectSettings Settings, ProjectSession Session)> InspectAndOpenAsync(
        string path, ProjectOptions? requested, CancellationToken token)
    {
        var initial = await EvaluateAsync(path, DesignTimeProperties(), token).ConfigureAwait(false);
        var options = DefaultOptions(initial);
        var inspection = FinishInspectionAsync(path, initial, options, token);
        if (requested is not null && !options.Contains(requested))
        {
            var settings = await inspection.ConfigureAwait(false);
            var selected = settings.Options.FirstOrDefault(item => item == requested) ?? settings.Options[0];
            return (settings, await OpenAsync(path, selected, token).ConfigureAwait(false));
        }

        // Remaining configurations don't affect an option already found in the first evaluation.
        var opening = OpenAsync(path, requested ?? options[0], token);
        try
        {
            await Task.WhenAll(inspection, opening).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return (await inspection.ConfigureAwait(false), await opening.ConfigureAwait(false));
        }
        catch
        {
            if (opening.IsCompletedSuccessfully) opening.Result.Dispose();
            throw;
        }
    }

    private static ProjectOptions[] DefaultOptions(JsonElement evaluation)
    {
        var configuration = Property(evaluation, "Configuration");
        return ReadOptions(evaluation, string.IsNullOrWhiteSpace(configuration) ? "Debug" : configuration).ToArray();
    }

    private static IEnumerable<ProjectOptions> ReadOptions(JsonElement evaluation, string configuration) =>
        Split(Property(evaluation, "TargetFrameworks")).Concat(Split(Property(evaluation, "TargetFramework")))
            .Distinct(StringComparer.OrdinalIgnoreCase).DefaultIfEmpty().Select(tfm => new ProjectOptions(configuration, tfm));

    private static async Task<ProjectSettings> FinishInspectionAsync(
        string path, JsonElement initial, ProjectOptions[] defaults, CancellationToken token)
    {
        var configuration = defaults[0].Configuration;
        var configurations = Split(Property(initial, "Configurations")).Distinct(StringComparer.OrdinalIgnoreCase);
        var options = new List<ProjectOptions>(defaults);
        foreach (var candidate in configurations)
        {
            if (string.Equals(configuration, candidate, StringComparison.OrdinalIgnoreCase)) continue;
            var globals = DesignTimeProperties();
            globals["Configuration"] = candidate;
            var evaluated = await EvaluateAsync(path, globals, token).ConfigureAwait(false);
            options.AddRange(ReadOptions(evaluated, candidate));
        }
        var sdk = Property(initial, "NETCoreSdkVersion");
        if (sdk.Length == 0)
            sdk = (await DotnetAsync(Path.GetDirectoryName(Path.GetFullPath(path))!, ["--version"], token).ConfigureAwait(false)).Trim();
        return new ProjectSettings(sdk, options);
    }

    public static async Task<ProjectSession> OpenAsync(string path, ProjectOptions options, CancellationToken token)
    {
        var properties = DesignTimeProperties();
        properties["Configuration"] = options.Configuration;
        if (options.TargetFramework is { } tfm)
            properties["TargetFramework"] = tfm;
        var workspace = MSBuildWorkspace.Create(properties);
        try
        {
            // Item evaluation is read-only and independent of the Roslyn workspace.
            // Both use identical globals; never publish a session until both agree with the requested options.
            var opening = workspace.OpenProjectAsync(path, cancellationToken: token);
            var evaluation = EvaluateAsync(path, properties, token, includeItems: true);
            await Task.WhenAll(opening, evaluation).ConfigureAwait(false);
            var project = await opening.ConfigureAwait(false);
            var evaluated = await evaluation.ConfigureAwait(false);
            var intermediatePath = Property(evaluated, "BaseIntermediateOutputPath");
            var intermediate = string.IsNullOrWhiteSpace(intermediatePath) ? null :
                Path.GetFullPath(intermediatePath.Replace('\\', Path.DirectorySeparatorChar),
                    Path.GetDirectoryName(Path.GetFullPath(path))!);
            var solution = project.Solution;
            foreach (var referenceProject in solution.Projects)
                solution = solution.WithProjectAnalyzerReferences(referenceProject.Id, []);
            project = solution.GetProject(project.Id)!;
            var notices = workspace.Diagnostics.Select(DescribeWorkspaceDiagnostic).Distinct().ToArray();
            var markup = MarkupFiles(evaluated, path);
            return new ProjectSession(workspace, project, notices, intermediate, options, markup.Razor, markup.Scripts, markup.Web);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static string DescribeWorkspaceDiagnostic(WorkspaceDiagnostic diagnostic)
    {
        var code = DiagnosticCode(diagnostic.Message);
        var id = code.Success ? $"（{code.Value}）" : "";
        if (diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
            return $"解析は部分的 · MSBuild の評価または参照解決に失敗しました{id}。SDK、復元済み依存関係、設計時ビルドを確認してください。";
        return $"MSBuild 警告{id} · 一部のプロジェクト設定や参照が取得できなかった可能性があります。";
    }

    private static Match DiagnosticCode(string message) => Regex.Match(message, @"\b(?:MSB|NETSDK)[0-9]{4}\b");

    private static async Task<JsonElement> EvaluateAsync(string path, Dictionary<string, string> globals, CancellationToken token,
        bool includeItems = false)
    {
        path = Path.GetFullPath(path);
        var arguments = new List<string> { "msbuild", path, "-nologo", "-verbosity:quiet",
            "-getProperty:Configuration,Configurations,TargetFramework,TargetFrameworks,BaseIntermediateOutputPath,NETCoreSdkVersion" };
        // Honor evaluated MSBuild items, including linked files and conditional removals.
        // A directory scan would incorrectly reintroduce pages excluded by the selected project configuration.
        if (includeItems) arguments.Add("-getItem:Content,None,AdditionalFiles,RazorGenerate");
        arguments.AddRange(globals.Select(pair => $"-property:{pair.Key}={pair.Value}"));
        var output = await DotnetAsync(Path.GetDirectoryName(path)!, arguments, token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(output);
            _ = json.RootElement.GetProperty("Properties");
            return json.RootElement.Clone();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException)
        {
            throw new ProjectLoadException("MSBuild のプロジェクト評価結果を読み取れません。SDK 8 以降と対象プロジェクトの設定を確認してください。");
        }
    }

    private static string Property(JsonElement evaluation, string name) =>
        evaluation.GetProperty("Properties").TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";

    private static (List<string> Razor, List<string> Scripts, List<string> Web) MarkupFiles(JsonElement evaluation, string projectPath)
    {
        var files = (Razor: new List<string>(), Scripts: new List<string>(), Web: new List<string>());
        if (!evaluation.TryGetProperty("Items", out var items)) return files;
        var root = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var seen = new HashSet<string>(PathHelpers.Comparer);
        foreach (var itemGroup in items.EnumerateObject())
        foreach (var item in itemGroup.Value.EnumerateArray())
        {
            var path = item.TryGetProperty("FullPath", out var fullPath) ? fullPath.GetString()
                : item.TryGetProperty("Identity", out var identity) ? identity.GetString() : null;
            var group = Path.GetExtension(path)?.ToLowerInvariant() switch
            {
                ".cshtml" => files.Razor,
                ".js" => files.Scripts,
                ".html" or ".htm" or ".css" => files.Web,
                _ => null
            };
            if (group is null || path is null) continue;

            var full = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), root);
            if ((full.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) || Path.GetRelativePath(root, full).IsWithinDirectory())
                && seen.Add(full))
                group.Add(full);
        }
        return files;
    }

    private static Dictionary<string, string> DesignTimeProperties() => new()
    {
        ["DesignTimeBuild"] = "true",
        ["BuildingInsideVisualStudio"] = "true",
        ["SkipCompilerExecution"] = "true",
        ["BuildProjectReferences"] = "false",
        ["NuGetAudit"] = "false",
        ["RestoreDuringBuild"] = "false",
        ["MSBuildEnableWorkloadResolver"] = "false"
    };

    private static string[] Split(string value) =>
        value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static async Task<string> DotnetAsync(string directory, IEnumerable<string> arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        info.Environment["DOTNET_NOLOGO"] = "1";
        info.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        info.Environment["MSBUILDDISABLENUGETSDKRESOLVER"] = "true";
        info.Environment["MSBuildEnableWorkloadResolver"] = "false";
        using var process = new Process { StartInfo = info };
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ProjectLoadException(".NET SDK が見つかりません。対象に必要な SDK をインストールし、dotnet を PATH に追加してください。");
        }
        using var registration = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await Task.WhenAll(output, error, process.WaitForExitAsync(token)).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var code = DiagnosticCode(await error.ConfigureAwait(false) + await output.ConfigureAwait(false));
            throw new ProjectLoadException("MSBuild でプロジェクトを評価できません。" +
                (code.Success ? $"（{code.Value}）" : "") +
                " global.json、インストール済み SDK、プロジェクトのインポートを確認してください。");
        }
        return await output.ConfigureAwait(false);
    }
}

internal static class PathHelpers
{
    internal static readonly StringComparer Comparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsWithinDirectory(this string relative) =>
        relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
        !Path.IsPathRooted(relative);
}
