using Flow.Model;

namespace Flow.Analysis;

internal static class CssSourceBrackets
{
    public static IEnumerable<SourceBracket> Read(string text, int start, int end, CancellationToken token)
    {
        var stack = new Stack<int>();
        var groups = new Stack<char>();
        for (var i = start; i < end; i++)
        {
            token.ThrowIfCancellationRequested();
            var ch = text[i];
            if (ch == '/' && i + 1 < end && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, end - i - 2, StringComparison.Ordinal);
                if (close < 0) yield break;
                i = close + 1;
            }
            else if (ch is '"' or '\'')
            {
                var quote = ch;
                while (++i < end && text[i] != quote)
                {
                    if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                    if (text[i] == '\\')
                        i = SkipEscape(text, i, end);
                    else if (text[i] is '\r' or '\n' or '\f')
                        yield break;
                }
            }
            else if (ch == '\\')
                i = SkipEscape(text, i, end);
            else if (ch is '(' or '[')
                groups.Push(ch == '(' ? ')' : ']');
            else if (ch is ')' or ']')
            {
                if (!groups.TryPop(out var expected) || ch != expected) yield break;
            }
            else if (groups.Count == 0)
            {
                if (ch == '{') stack.Push(i);
                else if (ch == '}' && stack.TryPop(out var open))
                    yield return new SourceBracket(open, i);
            }
        }
    }

    private static int SkipEscape(string text, int position, int end) =>
        position + 2 < end && text[position + 1] == '\r' && text[position + 2] == '\n'
            ? position + 2 : position + 1;
}
