using Flow.Analysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Flow.Tests;

[TestClass]
public sealed class AnnotationDependencyTests
{
    [TestMethod]
    public void CompilationEvidenceUsesParseOptionsReferencesAndOtherSourceTrees()
    {
        const string source = "class App { int Read() => Lib.Value; }";
        var path = Path.GetFullPath("App.cs");
        var reference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var libTree = CSharpSyntaxTree.ParseText("public class Lib { public const int Value = 1; }", path: "Lib.cs");
        var lib = CSharpCompilation.Create("Library", [libTree], [reference], options);
        var app = CSharpCompilation.Create("Application", [tree], [reference, lib.ToMetadataReference()], options);
        var expected = Hash(app);
        Assert.IsNotNull(expected);
        Assert.AreEqual(expected, Hash(app.Clone()));

        var defines = ((CSharpParseOptions)tree.Options).WithPreprocessorSymbols("REVIEW");
        Assert.AreNotEqual(expected, Hash(app.ReplaceSyntaxTree(tree, CSharpSyntaxTree.ParseText(source, defines, path))));
        Assert.AreNotEqual(expected, Hash(app.AddSyntaxTrees(CSharpSyntaxTree.ParseText("partial class Other {}", path: "Other.cs"))));
        Assert.AreNotEqual(expected, Hash(app.WithOptions(options.WithOverflowChecks(true))));
        Assert.AreNotEqual(expected, AnnotationInputEvidence.CompilationHash(app, [], default));
        var changedLib = lib.ReplaceSyntaxTree(libTree, CSharpSyntaxTree.ParseText(
            "public class Lib { public const int Value = 2; }", path: "Lib.cs"));
        Assert.AreNotEqual(expected, Hash(app.WithReferences(reference, changedLib.ToMetadataReference())));
        Assert.AreNotEqual(Hash(app.WithReferences(reference, Image(lib))),
            Hash(app.WithReferences(reference, Image(changedLib))));
        Assert.AreNotEqual(AnnotationInputEvidence.TrackingHash([]), AnnotationInputEvidence.TrackingHash(["Lib"]));

        string? Hash(Compilation compilation) => AnnotationInputEvidence.CompilationHash(compilation, [path], default);
        static MetadataReference Image(Compilation compilation)
        {
            using var image = new MemoryStream();
            Assert.IsTrue(compilation.Emit(image).Success);
            return MetadataReference.CreateFromImage(image.ToArray(), filePath: "same.dll");
        }
    }
}
