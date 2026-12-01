using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Flow.Analysis;
using Flow.Model;
using Microsoft.CodeAnalysis;

internal static class LegacyProof
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Capture(string original, string originalSha256, string commit, string key,
        string projectPath, ProjectSession project, ProjectFile file, MethodEntry entry,
        SourceFile? csharp, RazorSourceFile? razor, JavaScriptSourceFile? script, CallExclusions exclusions)
    {
        string sourceText, dependencies, language, role;
        if (csharp is not null)
        {
            var model = (SemanticModel)typeof(SourceFile).GetField("model", Private)!.GetValue(csharp)!;
            sourceText = model.SyntaxTree.GetText().ToString();
            dependencies = AnnotationInputEvidence.CompilationHash(model.Compilation,
                project.Files.Where(f => f.Id is not null).Select(f => f.Path), CancellationToken.None)
                ?? throw new InvalidOperationException("Missing historical compilation evidence.");
            language = "C#";
            role = "csharp-declaration";
        }
        else
        {
            var standalone = script is not null;
            sourceText = standalone ? script!.Text : razor!.Text;
            var analyzer = standalone ? script!.NavigationContext : typeof(RazorSourceFile).GetField("javaScript", Private)!.GetValue(razor)!;
            var units = (IDictionary)analyzer.GetType().GetField("externalUnits", Private)!.GetValue(analyzer)!;
            var scripts = units.Keys.Cast<string>().Select(path =>
            {
                var unit = units[path]!;
                return KeyValuePair.Create(path, (string)unit.GetType().GetProperty("OriginalText")!.GetValue(unit)!);
            });
            // The two fixed Razor inputs have neither a @page directive nor inherited imports.
            // This recorder is intentionally limited to these SIX synthetic cases.
            if (Directory.EnumerateFiles(Path.GetDirectoryName(projectPath)!, "_ViewImports.cshtml", SearchOption.AllDirectories).Any()
                || razor?.IsPage == true) throw new InvalidDataException("Unexpected project input.");
            var razorCompiler = standalone ? (Guid?)null : Assembly.Load("Microsoft.CodeAnalysis.Razor.Compiler").ManifestModule.ModuleVersionId;
            dependencies = AnnotationInputEvidence.WebHash(file.Path, sourceText, standalone, [], scripts,
                null, typeof(Acornima.Parser).Module.ModuleVersionId, razorCompiler);
            language = standalone ? "JavaScript" : "Razor";
            role = standalone ? "standalone-script" : "razor-script";
        }
        var tracking = AnnotationInputEvidence.TrackingHash(exclusions.Patterns);
        var origin = AnnotationInputEvidence.OwnerOrigin(role, entry.NavigationSource.Offset, entry.NavigationSource.Length);
        var proof = new
        {
            Version = 1, GeneratorCommit = commit, OriginalSha256 = originalSha256, Diagram = key,
            InputSha256 = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(sourceText))),
            ContextSha256 = FileViewState.Key("legacy-proof-context-v1", projectPath, file.Path, language,
                project.Options.Configuration, project.Options.TargetFramework, tracking, dependencies),
            OwnerSha256 = FileViewState.Key("legacy-proof-owner-v1", entry.Signature,
                entry.Source.Offset.ToString(CultureInfo.InvariantCulture), entry.Source.Length.ToString(CultureInfo.InvariantCulture), origin)
        };
        File.WriteAllBytes(original + ".v1-proof.json", JsonSerializer.SerializeToUtf8Bytes(proof, new JsonSerializerOptions { WriteIndented = true }));
    }
}
