using System.Net;
using Flow.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Flow.Analysis;

/// <summary>
/// Reads elements from Razor's markup-only projection. This small HTML reader never
/// sees C# strings, Razor comments, or script contents as HTML elements.
/// </summary>
internal sealed class RazorMarkupReader
{
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr"
    };
    private static readonly HashSet<string> RawTextElements = new(StringComparer.OrdinalIgnoreCase)
        { "script", "style", "textarea", "title" };

    // https://mimesniff.spec.whatwg.org/#javascript-mime-type
    private static readonly HashSet<string> ClassicScriptTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/ecmascript", "application/javascript", "application/x-ecmascript", "application/x-javascript",
        "text/ecmascript", "text/javascript", "text/javascript1.0", "text/javascript1.1", "text/javascript1.2",
        "text/javascript1.3", "text/javascript1.4", "text/javascript1.5", "text/jscript", "text/livescript",
        "text/x-ecmascript", "text/x-javascript"
    };

    public RazorMarkupReader(RazorMarkupDocument? document, string original, CancellationToken token, bool collectGuides)
    {
        var html = document?.Html ?? original;
        var tagPairs = new List<SourceTagPair>();
        var cssBrackets = new List<SourceBracket>();
        var guideStack = new Stack<(string Tag, int Start, int End, int NameLength, int Scope, bool IsCss)>();
        var guideRawTextEnd = 0;
        var elements = new List<RazorElement>();
        var stack = new List<RazorElement>();
        var scripts = new List<RazorJavaScriptFragment>();
        var references = new List<RazorScriptReference>();
        var notices = new List<string>();
        var position = 0;
        while (position < html.Length)
        {
            token.ThrowIfCancellationRequested();
            if (html[position] != '<') { position++; continue; }
            if (html.AsSpan(position).StartsWith("<!--", StringComparison.Ordinal))
            {
                var commentEnd = html.IndexOf("-->", position + 4, StringComparison.Ordinal);
                position = commentEnd < 0 ? html.Length : commentEnd + 3;
                continue;
            }
            var start = position++;
            if (collectGuides && position < html.Length && html[position] is '!' or '?')
            {
                var declarationEnd = html.AsSpan(start).StartsWith("<![CDATA[", StringComparison.Ordinal)
                    ? html.IndexOf("]]>", position, StringComparison.Ordinal) : html.IndexOf('>', position);
                guideRawTextEnd = Math.Max(guideRawTextEnd, declarationEnd < 0 ? html.Length : declarationEnd + 1);
            }
            var closing = position < html.Length && html[position] == '/';
            if (closing) position++;
            if (position >= html.Length || !char.IsLetter(html[position])) continue;
            var nameStart = position;
            while (position < html.Length && IsName(html[position])) position++;
            var nameEnd = position;
            var tag = html[nameStart..nameEnd].ToLowerInvariant();
            var validTag = position < html.Length && (char.IsWhiteSpace(html[position]) || html[position] is '>' or '/');
            var completeTag = false;
            var attributes = new Dictionary<string, RazorAttribute>(StringComparer.OrdinalIgnoreCase);
            var selfClosing = false;
            while (position < html.Length)
            {
                SkipWhite();
                if (position >= html.Length) break;
                if (html[position] == '>') { position++; completeTag = true; break; }
                if (html[position] == '/' && position + 1 < html.Length && html[position + 1] == '>')
                { position += 2; completeTag = true; selfClosing = true; break; }
                var attributeStart = position;
                while (position < html.Length && !char.IsWhiteSpace(html[position]) && html[position] is not '=' and not '>' and not '/')
                {
                    if (html[position] is '<' or '\'' or '"') validTag = false;
                    position++;
                }
                if (position == attributeStart) { validTag = false; position++; continue; }
                var attributeName = html[attributeStart..position].ToLowerInvariant();
                SkipWhite();
                var valueStart = position;
                var valueEnd = position;
                if (position < html.Length && html[position] == '=')
                {
                    position++;
                    SkipWhite();
                    var quote = position < html.Length && html[position] is '\'' or '"' ? html[position++] : '\0';
                    valueStart = position;
                    while (position < html.Length && (quote == '\0'
                               ? !char.IsWhiteSpace(html[position]) && html[position] != '>'
                               : html[position] != quote))
                    {
                        if (quote == '\0' && html[position] is '<' or '\'' or '"' or '=' or '`')
                            validTag = false;
                        position++;
                    }
                    valueEnd = position;
                    if (quote == '\0' && valueEnd == valueStart) validTag = false;
                    if (quote != '\0' && position < html.Length) position++;
                }
                var rawValue = original[valueStart..valueEnd];
                // HTML keeps the first duplicate attribute. Do the same so a second
                // handler/action attribute cannot silently override the displayed one.
                attributes.TryAdd(attributeName, new RazorAttribute(attributeName,
                    WebUtility.HtmlDecode(rawValue), rawValue, attributeStart, position - attributeStart,
                    valueStart, valueEnd - valueStart, document?.IsDynamic(valueStart, valueEnd - valueStart) == true));
            }
            if (collectGuides && start >= guideRawTextEnd && !VoidElements.Contains(tag))
                ReadGuideTag(start, position, nameStart, nameEnd, tag, closing, selfClosing, validTag && completeTag, attributes);
            if (closing)
            {
                var match = stack.FindLastIndex(element => element.TagName.Equals(tag, StringComparison.OrdinalIgnoreCase));
                if (match >= 0)
                {
                    stack[match].End = position;
                    stack[match].ContentEnd = start;
                    stack.RemoveRange(match, stack.Count - match);
                }
                continue;
            }
            var element = new RazorElement(tag, start, position, attributes, stack.LastOrDefault());
            elements.Add(element);
            if (RawTextElements.Contains(tag))
            {
                var contentEnd = FindRawTextEnd(html, tag, position);
                element.ContentEnd = contentEnd;
                element.End = contentEnd;
                if (tag == "script" && document is not null)
                {
                    if (GetScriptKind(element, token) is { } kind)
                    {
                        var module = kind == ScriptKind.Module;
                        if (element.Attribute("src") is { } scriptSource)
                        {
                            var literalPath = LiteralContentPath(scriptSource.RawValue);
                            references.Add(new RazorScriptReference(literalPath ?? scriptSource.Value,
                                document.Range(scriptSource.ValueStart, scriptSource.ValueLength), module,
                                literalPath is null && HasDynamicScriptPath(document, scriptSource),
                                element.Attributes.Keys.Any(name => name is "async" or "defer" or "nomodule"),
                                element.Attribute("defer") is { IsDynamic: false }
                                    && element.Attribute("async") is null && element.Attribute("nomodule") is null));
                        }
                        else scripts.Add(document.ProjectScript(position, contentEnd - position, module, token));
                    }
                    else if (element.Attribute("language") is { } language && !language.Value.Equals("javascript", StringComparison.OrdinalIgnoreCase))
                        notices.Add($"L{document.Range(start, 1).Line}: {language.Value} のスクリプトはJavaScriptとして解析しません。");
                }
                position = contentEnd;
            }
            else if (!selfClosing && !VoidElements.Contains(tag)) stack.Add(element);
        }
        Elements = elements;
        Scripts = scripts;
        References = references;
        Notices = notices;
        TagPairs = tagPairs;
        CssBrackets = cssBrackets;

        void ReadGuideTag(int start, int end, int nameStart, int nameEnd, string tag,
            bool closing, bool selfClosing, bool validTag, IReadOnlyDictionary<string, RazorAttribute> attributes)
        {
            // The flow analysis can recover through mismatches; visual pairs must be explicit.
            if (!validTag || closing && (selfClosing || !original.AsSpan(nameEnd, end - nameEnd - 1).Trim().IsEmpty))
            {
                guideStack.Clear();
                return;
            }

            var scope = document?.GuideScopeAt(start) ?? 0;
            if (closing)
            {
                if (!guideStack.TryPop(out var open) || open.Tag != tag || open.Scope != scope || open.NameLength != nameEnd - nameStart)
                {
                    guideStack.Clear();
                    return;
                }
                tagPairs.Add(new SourceTagPair(open.Start, open.End, start, end, open.NameLength));
                if (open.IsCss)
                {
                    var dynamicBody = document?.IsDynamic(open.End, start - open.End) == true;
                    foreach (var bracket in CssSourceBrackets.Read(html, open.End, start, token))
                        if (!dynamicBody || !document!.IsDynamic(bracket.Open, bracket.Close - bracket.Open + 1)
                            && document.GuideScopeAt(bracket.Open) == document.GuideScopeAt(bracket.Close))
                            cssBrackets.Add(bracket);
                }
                return;
            }

            if (selfClosing) return;
            var isCss = tag == "style" && (!attributes.TryGetValue("type", out var type)
                || !type.IsDynamic && (string.IsNullOrWhiteSpace(type.Value) || type.Value.Trim().Equals("text/css", StringComparison.OrdinalIgnoreCase)));
            guideStack.Push((tag, start, end, nameEnd - nameStart, scope, isCss));
            if (tag == "plaintext")
                guideRawTextEnd = html.Length;
            else if (tag is "iframe" or "xmp" or "noembed" or "noframes")
                guideRawTextEnd = FindRawTextEnd(html, tag, end);
        }

        void SkipWhite() { while (position < html.Length && char.IsWhiteSpace(html[position])) position++; }
    }

    public IReadOnlyList<SourceTagPair> TagPairs { get; }
    public IReadOnlyList<SourceBracket> CssBrackets { get; }
    public IReadOnlyList<RazorElement> Elements { get; }
    public IReadOnlyList<RazorJavaScriptFragment> Scripts { get; }
    public IReadOnlyList<RazorScriptReference> References { get; }
    public IReadOnlyList<string> Notices { get; }

    private static string? LiteralContentPath(string value)
    {
        if (!value.StartsWith("@Url.Content(", StringComparison.Ordinal) || value[^1] != ')') return null;
        var expression = SyntaxFactory.ParseExpression(value[1..], consumeFullText: true);
        if (expression.ContainsDiagnostics || expression.Span.End != value.Length - 1 || expression is not InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Url" },
                    Name: IdentifierNameSyntax { Identifier.ValueText: "Content" } },
                ArgumentList.Arguments: [{ Expression: LiteralExpressionSyntax literal, NameColon: null }]
            } || !literal.IsKind(SyntaxKind.StringLiteralExpression)) return null;
        var path = literal.Token.ValueText;
        return path.StartsWith("~/", StringComparison.Ordinal) ? path : null;
    }

    private static bool HasDynamicScriptPath(RazorMarkupDocument document, RazorAttribute source)
    {
        if (!source.IsDynamic) return false;
        var delimiter = source.RawValue.IndexOfAny(['?', '#']);
        if (delimiter < 0 || document.IsDynamic(source.ValueStart, delimiter + 1)) return true;
        var prefix = WebUtility.HtmlDecode(source.RawValue[..(delimiter + 1)]);
        return !source.Value.StartsWith(prefix, StringComparison.Ordinal)
            || source.Value.IndexOfAny(['?', '#']) != prefix.Length - 1;
    }

    private static bool IsName(char value) => char.IsLetterOrDigit(value) || value is '-' or '_' or ':' or '.';

    private static int FindRawTextEnd(string html, string tag, int position)
    {
        while ((position = html.IndexOf("</" + tag, position, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = position + tag.Length + 2;
            if (end == html.Length || char.IsWhiteSpace(html[end]) || html[end] == '>') return position;
            position = end;
        }
        return html.Length;
    }

    private enum ScriptKind { Classic, Module }

    private static ScriptKind? GetScriptKind(RazorElement element, CancellationToken token)
    {
        if (element.Attribute("type") is { } type)
        {
            if (StaticValue(type) is not { } value) return null;
            if (value.Equals("module", StringComparison.OrdinalIgnoreCase)) return ScriptKind.Module;
            return value.Length == 0 || ClassicScriptTypes.Contains(value.Trim(' ', '\t', '\n', '\r', '\f'))
                ? ScriptKind.Classic : null;
        }
        if (element.Attribute("language") is not { } language) return ScriptKind.Classic;
        return StaticValue(language) is { } name && (name.Length == 0 || ClassicScriptTypes.Contains("text/" + name))
            ? ScriptKind.Classic : null;

        string? StaticValue(RazorAttribute attribute) => attribute.IsDynamic
            ? InlineScriptText.TryDecodeRazorLiteral(attribute.RawValue, token)?.Text : attribute.Value;
    }
}

internal sealed class RazorElement(string tagName, int start, int openEnd,
    IReadOnlyDictionary<string, RazorAttribute> attributes, RazorElement? parent)
{
    public string TagName { get; } = tagName;
    public int Start { get; } = start;
    public int OpenEnd { get; } = openEnd;
    public int ContentEnd { get; set; } = openEnd;
    public int End { get; set; } = openEnd;
    public RazorElement? Parent { get; } = parent;
    public IReadOnlyDictionary<string, RazorAttribute> Attributes { get; } = attributes;
    public RazorAttribute? Attribute(string name) => Attributes.TryGetValue(name, out var value) ? value : null;
}

internal sealed record RazorAttribute(string Name, string Value, string RawValue, int Start, int Length,
    int ValueStart, int ValueLength, bool IsDynamic);
