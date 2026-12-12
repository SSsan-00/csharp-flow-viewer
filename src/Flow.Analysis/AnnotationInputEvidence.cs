using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Flow.Analysis;

/// <summary>Fingerprints the inputs the parser actually received. Files are never reopened for evidence.</summary>
public static class AnnotationInputEvidence
{
    private sealed record Digest(string? Value);
    private static readonly ActivitySource timing = new("Flow.AnnotationEvidence");
    private static readonly ConditionalWeakTable<Compilation, Digest> compilationDigests = new();
    private static readonly ConditionalWeakTable<ModuleMetadata, Digest> moduleDigests = new();
    private static readonly ConditionalWeakTable<SourceText, Digest> textDigests = new();
    private static readonly ConditionalWeakTable<string, Digest> stringDigests = new();

    private static string DigestOf<T>(T data) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    internal static string TextHash(string text) => stringDigests.GetValue(text, value =>
    {
        // Windows and the supported .NET architectures store chars as little-endian UTF-16.
        // Hash code units verbatim, including any unpaired surrogate.
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        return new(Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(value.AsSpan()))));
    }).Value!;

    public static string TrackingHash(IEnumerable<string> patterns) =>
        DigestOf(new { Version = 1, Patterns = patterns.Order(StringComparer.Ordinal) });

    public static string OwnerOrigin(string role, int navigationOffset, int navigationLength) =>
        DigestOf(new { Version = 1, Role = role, NavigationOffset = navigationOffset, NavigationLength = navigationLength });

    public static string WebHash(string originPath, string originText, bool standalone,
        IEnumerable<KeyValuePair<string, string>> razorImports, IEnumerable<KeyValuePair<string, string>> externalScripts,
        string? compilationHash, Guid parserMvid, Guid? razorMvid)
    {
        using var activity = timing.StartActivity("web-input");
        return DigestOf(new
        {
            Version = 1, Origin = Path.GetFullPath(originPath), Text = TextHash(originText), Standalone = standalone,
            // Import order changes directive precedence. External binding order comes from the page/module text.
            Imports = razorImports.Select(p => new { Path = p.Key, Text = TextHash(p.Value) }),
            Scripts = externalScripts.OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new { Path = p.Key, Text = TextHash(p.Value) }),
            Compilation = compilationHash, Parser = parserMvid, Razor = razorMvid,
            CSharpParser = typeof(CSharpSyntaxTree).Module.ModuleVersionId
        });
    }

    // A top-level single-line Razor comment emits nothing. Preserve its UTF-16
    // width, and never strip comment-like text from arbitrary JavaScript/Razor.
    internal static string? NormalizeLeadingRazorComment(string text)
    {
        var span = text.AsSpan();
        int start = 0;
        while (start < span.Length && span[start] is ' ' or '\t' or '\r' or '\n') start++;
        var remaining = span[start..];
        if (!remaining.StartsWith("@*", StringComparison.Ordinal)) return null;
        int newline = remaining.IndexOfAny('\r', '\n');
        var line = newline < 0 ? remaining : remaining[..newline];
        int end = line.IndexOf("*@", StringComparison.Ordinal);
        if (end < 2 || line[2..end].Contains("@*", StringComparison.Ordinal)
            || !line[(end + 2)..].Trim().IsEmpty) return null;
        return string.Concat(span[..(start + 2)], new string(' ', end - 2), span[(start + end)..]);
    }

    public static string? CompilationHash(Compilation compilation, IEnumerable<string> navigablePaths, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            return CompilationDigest(compilation, token) is { } content
                ? DigestOf(new { Version = 1, Compilation = content, Paths = navigablePaths.Order(StringComparer.Ordinal) })
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? CompilationDigest(Compilation compilation, CancellationToken token) =>
        compilationDigests.GetValue(compilation, key => new(ComputeCompilation(key, token))).Value;

    private static string? ComputeCompilation(Compilation compilation, CancellationToken token)
    {
        using var activity = timing.StartActivity("compilation-input");
        if (compilation is not CSharpCompilation cs || cs.ScriptCompilationInfo is not null) return null;
        var options = cs.Options;
        // A desktop app.config can supply redirection rules in a comparer with the same CLR type.
        // The rules are opaque; only the two built-in, unconfigured instances have a known contract.
        if (!ReferenceEquals(options.AssemblyIdentityComparer, AssemblyIdentityComparer.Default)
            && !ReferenceEquals(options.AssemblyIdentityComparer, DesktopAssemblyIdentityComparer.Default)) return null;
        var trees = new List<string>();
        foreach (var tree in cs.SyntaxTrees)
        {
            token.ThrowIfCancellationRequested();
            if (tree.Options is not CSharpParseOptions { Kind: SourceCodeKind.Regular } parse) return null;
            var text = tree.GetText(token);
            var treeHash = DigestOf(new
            {
                tree.FilePath, Text = textDigests.GetValue(text, value => new(TextHash(value.ToString()))).Value,
                parse.LanguageVersion, parse.DocumentationMode, Symbols = parse.PreprocessorSymbolNames.Order(StringComparer.Ordinal),
                Features = parse.Features.OrderBy(p => p.Key, StringComparer.Ordinal)
            });
            var generated = options.SyntaxTreeOptionsProvider?.IsGenerated(tree, token) ?? GeneratedKind.Unknown;
            trees.Add(generated == GeneratedKind.Unknown ? treeHash : DigestOf(new { Tree = treeHash, Generated = generated }));
        }
        var references = new List<string>();
        foreach (var reference in cs.References)
        {
            token.ThrowIfCancellationRequested();
            var content = reference switch
            {
                CompilationReference other => CompilationDigest(other.Compilation, token),
                PortableExecutableReference pe => pe.GetMetadata() switch
                {
                    AssemblyMetadata assembly => DigestOf(assembly.GetModules().Select(ModuleHash)),
                    ModuleMetadata module => ModuleHash(module),
                    _ => null
                },
                _ => null
            };
            if (content is null) return null;
            references.Add(DigestOf(new { reference.Display, reference.Properties.Kind, reference.Properties.Aliases,
                reference.Properties.EmbedInteropTypes, Content = content }));
        }
        return DigestOf(new
        {
            Version = 1, Compiler = typeof(CSharpCompilation).Module.ModuleVersionId,
            Common = typeof(Compilation).Module.ModuleVersionId, cs.AssemblyName, Identity = cs.Assembly.Identity.ToString(),
            options.OutputKind, options.ModuleName, options.MainTypeName, options.Usings, options.NullableContextOptions,
            options.Platform, options.OptimizationLevel, options.AllowUnsafe, options.CheckOverflow, options.MetadataImportOptions,
            Comparer = options.AssemblyIdentityComparer.GetType().AssemblyQualifiedName,
            Trees = trees, References = references
        });
    }

    private static unsafe string ModuleHash(ModuleMetadata module) => moduleDigests.GetValue(module, value =>
    {
        // Hash the immutable CLR metadata backing this particular compilation. A path/MVID lookup
        // could misidentify a replaced assembly which has the same name and module version.
        var reader = value.GetMetadataReader();
        var hash = SHA256.HashData(new ReadOnlySpan<byte>(reader.MetadataPointer, reader.MetadataLength));
        GC.KeepAlive(value);
        return new(Convert.ToHexString(hash));
    }).Value!;
}
