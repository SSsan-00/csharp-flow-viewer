using Acornima;
using Acornima.Ast;
using Flow.Model;
using JsProgram = Acornima.Ast.Program;

namespace Flow.Analysis;

/// <summary>
/// JavaScriptの選択した本体を図へ投影する。非同期コールバックは同期処理の続きにしない。
/// </summary>
internal sealed class RazorJavaScriptProjector(RazorJavaScript owner, RazorJavaScript.EntryData entry,
    CancellationToken token, bool omitBrowserDetails,
    Func<CallExpression, RazorJavaScript.CallProjection>? describeGeneratedCall = null,
    Func<MemberExpression, bool>? isHiddenGeneratedHandler = null,
    Func<Expression, SourceRange?>? opaqueGeneratedExpression = null,
    SourceRange? unresolvedGeneratedTail = null)
{
    private readonly List<FlowNode> nodes = [];
    private readonly List<FlowEdge> edges = [];
    private readonly List<string> notices = [];
    private readonly bool pre63 = Pre63Projection.Active;
    private const int MaxNodes = 1500;
    private int readyNodesRemaining = 200;
    private int nodeLimit = MaxNodes;
    private bool inReadyCallback;
    private string end = "";
    private string nodePrefix = "js";
    private int nextId;
    private int depth;
    private bool partial;
    internal bool HasOtherPartialEvidence { get; private set; }
    public HashSet<int> ExpandedReadyCallbacks { get; } = [];

    public FlowDiagram Build()
    {
        end = Add(NodeKind.End, "JavaScript 終了", entry.Body);
        if (entry.Unit.ContainsRazor)
            MarkPartial("Razorが生成するJavaScriptの値と実行経路は確定できません。この図は静的に抽出できた処理の候補を表示します。", projectionOnly: true);
        if (entry.Unit.Recovery is not null)
            MarkPartial("元のJavaScriptに構文エラーがあります。読み取れた定義や呼び出しは確認できますが、実行結果は確定できません。");
        if (entry.Body is null)
        {
            var unavailable = Add(NodeKind.Exception, entry.Failure ?? "JavaScript解析未解決", null);
            Connect(unavailable, end);
            var start = Add(NodeKind.Start, entry.Entry.Signature, null);
            Connect(start, unavailable);
            MarkPartial(entry.Failure ?? "JavaScript解析未解決");
        }
        else
        {
            string first;
            try
            {
                if (unresolvedGeneratedTail is { } tail)
                {
                    var boundary = Add(NodeKind.Exception, "残りの生成JS（未確定）", null, source: tail);
                    Connect(boundary, end, "続行する場合");
                    first = Statement(entry.Body, boundary, null, null);
                }
                else first = Body(entry.Body);
            }
            catch (AnalysisLimitException)
            {
                MarkPartial("JavaScriptの図が大きいため、詳細の展開を中断しました。");
                first = Add(NodeKind.Exception, "解析範囲の上限", null, ignoreLimit: true);
                Connect(first, end);
            }
            var start = Add(NodeKind.Start, entry.Entry.Signature, null, ignoreLimit: true, source: entry.Entry.NavigationSource);
            Connect(start, first);
        }
        return new FlowDiagram(nodes, edges, notices, partial);
    }

    private string Body(Node node)
    {
        return node is Expression expression ? Return(expression, expression) : Statement(node, end, null, null);
    }

    private string Return(Expression? value, Node source)
    {
        if (pre63)
        {
            var returning = Add(NodeKind.Transfer, source == value ? "return " + Text(source) : Text(source), source);
            Connect(returning, end);
            return value is null ? returning : Expression(value, returning);
        }
        if (value is null) return end;
        var destination = end;
        foreach (var part in RazorJavaScript.Descendants(value, skipFunctionBodies: true))
        {
            token.ThrowIfCancellationRequested();
            if (part is not (CallExpression or TaggedTemplateExpression)) continue;
            destination = Add(NodeKind.Transfer, source == value ? "return " + Text(value) : Text(source), source);
            Connect(destination, end);
            break;
        }
        return Expression(value, destination);
    }

    private string Statement(Node statement, string next, string? breakTarget, string? continueTarget)
    {
        token.ThrowIfCancellationRequested();
        if (++depth > 128) throw new AnalysisLimitException();
        try
        {
            switch (statement)
            {
                case JsProgram program:
                    return Sequence(program.Body.ToArray(), next, breakTarget, continueTarget);
                case BlockStatement block:
                    return Sequence(block.Body.ToArray(), next, breakTarget, continueTarget);
                case EmptyStatement when entry.Unit.RenderingSlots?.TryGetValue(statement.Start, out var slot) == true:
                    var boundary = Add(NodeKind.Exception, "Razorが生成するJavaScript · 実行経路未解決", statement,
                        source: slot);
                    Connect(boundary, next, "続行する場合");
                    return boundary;
                case ExportNamedDeclaration { Declaration: { } declaration }:
                    return Statement(declaration, next, breakTarget, continueTarget);
                case ExportDefaultDeclaration { Declaration: { } declaration }:
                    return Statement(declaration, next, breakTarget, continueTarget);
                case ExportNamedDeclaration:
                case ExportAllDeclaration:
                case ImportDeclaration:
                case FunctionDeclaration:
                case EmptyStatement:
                    return next;
                case VariableDeclaration declaration:
                    var after = next;
                    for (var i = declaration.Declarations.Count - 1; i >= 0; --i)
                    {
                        var variable = declaration.Declarations[i];
                        if (variable.Init is null or IFunction) continue;
                        after = Expression(variable.Init, Pattern(variable.Id, after));
                    }
                    return after;
                case ExpressionStatement expression:
                    return Expression(expression.Expression, next);
                case IfStatement conditional:
                    return Condition(conditional.Test,
                        Statement(conditional.Consequent, next, breakTarget, continueTarget),
                        conditional.Alternate is { } alternate ? Statement(alternate, next, breakTarget, continueTarget) : next);
                case ReturnStatement returning:
                    return Return(returning.Argument, returning);
                case ThrowStatement throwing:
                    var throwNode = Add(NodeKind.Exception, Text(throwing), throwing);
                    MarkPartial("JavaScriptの例外伝播先はこの図では解決しません。");
                    Connect(throwNode, end, "例外");
                    return Expression(throwing.Argument, throwNode);
                case BreakStatement { Label: null }:
                    if (breakTarget is null) MarkPartial("breakの移動先を解決できません。");
                    if (pre63)
                    {
                        var breaking = Add(NodeKind.Transfer, "break", statement);
                        Connect(breaking, breakTarget ?? end);
                        return breaking;
                    }
                    return breakTarget ?? end;
                case ContinueStatement { Label: null }:
                    var continuing = Add(NodeKind.Transfer, "continue", statement);
                    Connect(continuing, continueTarget ?? end);
                    if (continueTarget is null) MarkPartial("continueの移動先を解決できません。");
                    return continuing;
                case WhileStatement loop:
                    var whileAnchor = Add(NodeKind.Junction, "while 判定へ", loop.Test);
                    var whileBody = Statement(loop.Body, whileAnchor, next, whileAnchor);
                    Connect(whileAnchor, Condition(loop.Test, whileBody, next));
                    return whileAnchor;
                case DoWhileStatement loop:
                    var doAnchor = Add(NodeKind.Junction, "do / while 判定へ", loop.Test);
                    var doBody = Statement(loop.Body, doAnchor, next, doAnchor);
                    Connect(doAnchor, Condition(loop.Test, doBody, next));
                    return doBody;
                case ForStatement loop:
                    var forAnchor = Add(NodeKind.Junction, "for 判定へ", loop.Test ?? (Node)loop);
                    var update = loop.Update is { } increment ? Expression(increment, forAnchor) : forAnchor;
                    var forBody = Statement(loop.Body, update, next, update);
                    Connect(forAnchor, loop.Test is { } test ? Condition(test, forBody, next) : forBody);
                    return loop.Init is { } initialize ? Statement(initialize, forAnchor, breakTarget, continueTarget) : forAnchor;
                case SwitchStatement switching:
                    return Switch(switching, next, continueTarget);
                case Expression expression:
                    return Expression(expression, next);
                case TryStatement:
                    return Unsupported(statement, next, "try/catch/finallyの例外経路は展開しません。");
                default:
                    return Unsupported(statement, next, $"{statement.TypeText}の詳細な制御フローは未対応です。");
            }
        }
        finally { --depth; }
    }

    private string Sequence(IReadOnlyList<Statement> statements, string next, string? breakTarget, string? continueTarget)
    {
        for (var i = statements.Count - 1; i >= 0; --i)
            next = Statement(statements[i], next, breakTarget, continueTarget);
        return next;
    }

    private string Switch(SwitchStatement statement, string next, string? continueTarget)
    {
        // caseの本体はfall-throughを保ち、照合は記述順に行う。defaultは一致なしの場合だけ選ぶ。
        var bodyStarts = new string[statement.Cases.Count];
        var bodyNext = next;
        var defaultTarget = next;
        for (var i = statement.Cases.Count - 1; i >= 0; --i)
        {
            var current = statement.Cases[i];
            bodyStarts[i] = bodyNext = Sequence(current.Consequent.ToArray(), bodyNext, next, continueTarget);
            if (current.Test is null) defaultTarget = bodyStarts[i];
        }
        var compareNext = defaultTarget;
        for (var i = statement.Cases.Count - 1; i >= 0; --i)
        {
            if (statement.Cases[i].Test is not { } test) continue;
            var comparison = Add(NodeKind.Condition, "case " + Text(test) + " に一致", test);
            Connect(comparison, bodyStarts[i], "True");
            Connect(comparison, compareNext, "False");
            compareNext = Expression(test, comparison);
        }
        var input = Add(NodeKind.Transfer, "switch (" + Text(statement.Discriminant) + ")", statement.Discriminant);
        Connect(input, compareNext);
        return Expression(statement.Discriminant, input);
    }

    private string Condition(Expression expression, string yes, string no)
    {
        token.ThrowIfCancellationRequested();
        if (opaqueGeneratedExpression?.Invoke(expression) is { } opaque)
        {
            var unknown = Add(NodeKind.Condition, "Razorで生成される条件（未確定）", expression, source: opaque);
            Connect(unknown, yes, "True");
            Connect(unknown, no, "False");
            return unknown;
        }
        if ((expression is LogicalExpression { Operator: Operator.LogicalAnd or Operator.LogicalOr }
                || expression is UnaryExpression { Argument: LogicalExpression })
            && !pre63 && CanGroup(expression))
        {
            var whole = Add(NodeKind.Condition, Text(expression), expression);
            Connect(whole, yes, "True");
            Connect(whole, no, "False");
            return whole;
        }
        if (expression is LogicalExpression logical)
        {
            if (logical.Operator == Operator.LogicalAnd)
                return Condition(logical.Left, Condition(logical.Right, yes, no), no);
            if (logical.Operator == Operator.LogicalOr)
                return Condition(logical.Left, yes, Condition(logical.Right, yes, no));
        }
        if (expression is ConditionalExpression ternary)
            return Condition(ternary.Test, Condition(ternary.Consequent, yes, no), Condition(ternary.Alternate, yes, no));
        var condition = Add(NodeKind.Condition, Text(expression), expression);
        Connect(condition, yes, "True");
        Connect(condition, no, "False");
        return Expression(expression, condition);
    }

    private bool CanGroup(Expression expression, int nesting = 0)
    {
        token.ThrowIfCancellationRequested();
        if (nesting >= 128 || opaqueGeneratedExpression?.Invoke(expression) is not null) return false;
        return expression switch
        {
            Identifier or Literal or ThisExpression => true,
            UnaryExpression unary => CanGroup(unary.Argument, nesting + 1),
            LogicalExpression logical => logical.Operator is Operator.LogicalAnd or Operator.LogicalOr
                && CanGroup(logical.Left, nesting + 1) && CanGroup(logical.Right, nesting + 1),
            BinaryExpression binary => CanGroup(binary.Left, nesting + 1) && CanGroup(binary.Right, nesting + 1),
            MemberExpression member => CanGroup(member.Object, nesting + 1)
                && (!member.Computed || CanGroup(member.Property, nesting + 1)),
            _ => false
        };
    }

    private string Expression(Expression expression, string next)
    {
        token.ThrowIfCancellationRequested();
        if (++depth > 128) throw new AnalysisLimitException();
        try
        {
            if (expression is not IFunction && opaqueGeneratedExpression?.Invoke(expression) is { } opaque)
            {
                var unknown = Add(NodeKind.Exception, "Razorで生成される処理（未確定）", expression, source: opaque);
                Connect(unknown, next, "続行する場合");
                return unknown;
            }
            switch (expression)
            {
                case IFunction:
                case Literal:
                case Identifier:
                case ThisExpression:
                    return next;
                case LogicalExpression logical when logical.Operator == Operator.LogicalAnd:
                    return Condition(logical.Left, Expression(logical.Right, next), next);
                case LogicalExpression logical when logical.Operator == Operator.LogicalOr:
                    return Condition(logical.Left, next, Expression(logical.Right, next));
                case LogicalExpression logical:
                    var nullish = Add(NodeKind.Condition, Text(logical.Left) + " is null / undefined", logical.Left);
                    Connect(nullish, Expression(logical.Right, next), "True");
                    Connect(nullish, next, "False");
                    return Expression(logical.Left, nullish);
                case ConditionalExpression ternary:
                    return Condition(ternary.Test, Expression(ternary.Consequent, next), Expression(ternary.Alternate, next));
                case CallExpression call:
                    var request = owner.Request(call);
                    var callInfo = ProjectCall(call);
                    var callFirst = next;
                    if (!callInfo.Omit)
                    {
                        var label = callInfo.ReadyCallback is not null ? "jQuery ready を登録"
                            : request is null ? CallLabel(call) : $"HTTP {request.HttpMethod} {request.Url}" +
                            (request.IsAsync ? "（非同期送信）" : "（同期送信）") + (request.IsResolved ? "" : " · 未解決");
                        callFirst = Add(request is null ? NodeKind.Call : NodeKind.Transfer, label, call, callInfo.Target);
                        Connect(callFirst, next);
                        if (callInfo.ReadyCallback is { } ready && !inReadyCallback)
                            AddReadyCallback(callFirst, ready);
                        if (call.Callee is Identifier { Name: "eval" }) MarkPartial("evalで生成される処理は解析しません。");
                    }
                    if (request is { IsResolved: false }) MarkPartial("XMLHttpRequestの送信内容に未解決の値があります。");
                    for (var i = call.Arguments.Count - 1; i >= 0; --i) callFirst = Expression(call.Arguments[i], callFirst);
                    if (!omitBrowserDetails && callInfo.Omit && call.Callee is MemberExpression
                        { Object: CallExpression { Callee: Identifier { Name: "$" or "jQuery" }, Arguments: [StringLiteral selector] } }
                        && !selector.Value.TrimStart().StartsWith('<'))
                        return callFirst;
                    return Expression(call.Callee, callFirst);
                case AssignmentExpression assignment:
                    if (assignment.Left is not Expression left)
                        return Expression(assignment.Right, Pattern(assignment.Left, next));
                    var assignmentNode = ShowEventWrite(left) ? AddTransfer(assignment, next) : next;
                    var right = Expression(assignment.Right, assignmentNode);
                    if (assignment.Operator == Operator.LogicalAndAssignment) return Condition(left, right, next);
                    if (assignment.Operator == Operator.LogicalOrAssignment) return Condition(left, next, right);
                    if (assignment.Operator == Operator.NullishCoalescingAssignment)
                    {
                        var nullishAssignment = Add(NodeKind.Condition, Text(left) + " is null / undefined", left);
                        Connect(nullishAssignment, right, "True");
                        Connect(nullishAssignment, next, "False");
                        return Expression(left, nullishAssignment);
                    }
                    return Expression(left, right);
                case AwaitExpression awaiting:
                    var awaitNode = Add(NodeKind.Transfer, "await 完了後に継続", awaiting);
                    Connect(awaitNode, next);
                    MarkPartial("awaitの拒否・キャンセル経路は解決しません。");
                    return Expression(awaiting.Argument, awaitNode);
                case MemberExpression member:
                    var memberNext = member.Computed ? Expression(member.Property, next) : next;
                    return Expression(member.Object, memberNext);
                case UpdateExpression update:
                    return Expression(update.Argument, next);
                case NewExpression creation:
                    var createNode = Add(NodeKind.Call, Text(creation), creation);
                    Connect(createNode, next);
                    var createFirst = createNode;
                    for (var i = creation.Arguments.Count - 1; i >= 0; --i) createFirst = Expression(creation.Arguments[i], createFirst);
                    return Expression(creation.Callee, createFirst);
                case ChainExpression:
                    return Unsupported(expression, next, "optional chainingの詳細な評価経路は未対応です。");
                case YieldExpression:
                    return Unsupported(expression, next, "generatorの中断・再開の詳細な経路は未対応です。");
                case TaggedTemplateExpression:
                    return Unsupported(expression, next, "タグ付きテンプレートの詳細な呼び出し評価は未対応です。");
                default:
                    // 算術式等は子式の評価順を保つ。関数本体はIFunctionの分岐で除外する。
                    var children = ChildExpressions(expression).ToArray();
                    for (var i = children.Length - 1; i >= 0; --i) next = Expression(children[i], next);
                    return next;
            }
        }
        finally { --depth; }
    }

    private static IEnumerable<Expression> ChildExpressions(Node node)
    {
        foreach (var child in node.ChildNodes)
        {
            if (child is Expression expression) yield return expression;
            else foreach (var nested in ChildExpressions(child)) yield return nested;
        }
    }

    private string Unsupported(Node node, string next, string notice)
    {
        MarkPartial(notice);
        var unknown = Add(NodeKind.Exception, Text(node) + " · 詳細未解決", node);
        Connect(unknown, next, "継続候補");
        return unknown;
    }

    private void AddReadyCallback(string registration, RazorJavaScript.EntryData callback)
    {
        if (callback.Body is not { } body) return;
        var firstNode = nodes.Count;
        var firstEdge = edges.Count;
        var synchronousEnd = end;
        var synchronousNextId = nextId;
        var synchronousDepth = depth;
        nodePrefix = registration + "_ready_";
        nextId = 0;
        nodeLimit = Math.Min(MaxNodes, firstNode + readyNodesRemaining);
        inReadyCallback = true;
        try
        {
            end = Add(NodeKind.End, "ready コールバック終了", body);
            Connect(registration, Body(body), "DOM 準備完了時");
            readyNodesRemaining -= nodes.Count - firstNode;
            ExpandedReadyCallbacks.Add(callback.Entry.Id);
        }
        catch (AnalysisLimitException)
        {
            nodes.RemoveRange(firstNode, nodes.Count - firstNode);
            edges.RemoveRange(firstEdge, edges.Count - firstEdge);
            MarkPartial("jQuery ready の詳細は展開上限のため、登録ノードから定義に移動して確認してください。");
        }
        finally
        {
            inReadyCallback = false;
            nodeLimit = MaxNodes;
            end = synchronousEnd;
            nodePrefix = "js";
            nextId = synchronousNextId;
            depth = synchronousDepth;
        }
    }

    private RazorJavaScript.CallProjection ProjectCall(CallExpression call) => describeGeneratedCall is null
        ? owner.ProjectCall(call, entry, omitBrowserDetails) : describeGeneratedCall(call);

    private string CallLabel(CallExpression call)
    {
        if (call.Callee is MemberExpression { Object: CallExpression { Callee: MemberExpression previous } receiver } member
            && RazorJavaScript.PropertyName(previous) is { } name && RazorBrowserCalls.IsJQueryRoutineMember(name)
            && ProjectCall(receiver).Omit)
            return "." + RazorJavaScript.Slice(entry.Unit, member.Property, call);
        return Text(call);
    }

    private string Pattern(Node left, string next)
    {
        token.ThrowIfCancellationRequested();
        if (++depth > 128) throw new AnalysisLimitException();
        try
        {
            switch (left)
            {
                case Expression target:
                    return Expression(target, EventWrite(target, next));
                case ArrayPattern array:
                    for (var i = array.Elements.Count - 1; i >= 0; i--)
                        if (array.Elements[i] is { } element) next = Pattern(element, next);
                    return next;
                case ObjectPattern obj:
                    for (var i = obj.Properties.Count - 1; i >= 0; i--) next = Pattern(obj.Properties[i], next);
                    return next;
                case AssignmentProperty property:
                    var value = Pattern(property.Value, next);
                    return property.Computed ? Expression(property.Key, value) : value;
                case RestElement rest:
                    return Pattern(rest.Argument, next);
                case AssignmentPattern initializer when initializer.Left is Expression target:
                    // A member reference is evaluated before its optional default value.
                    return Expression(target, DefaultValue(initializer, EventWrite(target, next)));
                case AssignmentPattern initializer:
                    return DefaultValue(initializer, Pattern(initializer.Left, next));
                default:
                    return Unsupported(left, next, "分割代入の書き込み先を解析できません。");
            }
        }
        finally { --depth; }
    }

    private string DefaultValue(AssignmentPattern initializer, string next)
    {
        var value = Expression(initializer.Right, next);
        if (value == next) return next;
        var condition = Add(NodeKind.Condition, "値が未定義", initializer.Left);
        Connect(condition, value, "True");
        Connect(condition, next, "False");
        return condition;
    }

    private bool ShowEventWrite(Expression target) => target is MemberExpression member
        && JavaScriptWriteTargets.IsEventTarget(target) && (!omitBrowserDetails
            || !(isHiddenGeneratedHandler?.Invoke(member) ?? owner.IsHiddenXhrHandler(member, entry)));

    private string EventWrite(Expression target, string next) => ShowEventWrite(target)
        ? AddTransfer(target, next) : next;

    private string AddTransfer(Node node, string next)
    {
        var id = Add(NodeKind.Transfer, Text(node), node);
        Connect(id, next);
        return id;
    }

    private string Add(NodeKind kind, string label, Node? node, int? target = null, bool ignoreLimit = false,
        SourceRange? source = null)
    {
        token.ThrowIfCancellationRequested();
        if (!ignoreLimit && nodes.Count >= nodeLimit) throw new AnalysisLimitException();
        var id = nodePrefix + nextId++;
        var navigation = owner.ResolveNavigationTarget(target);
        nodes.Add(new FlowNode(id, kind, label, source ?? (node is null ? entry.Entry.Source : owner.Range(entry.Unit, node)),
            TargetMethod: navigation.Method, TargetFilePath: navigation.Path) { SyntaxRole = node?.Type.ToString() });
        return id;
    }

    private void Connect(string from, string to, string? label = null) => edges.Add(new FlowEdge(from, to, label));
    private string Text(Node node) => RazorJavaScript.Slice(entry.Unit, node);
    private void MarkPartial(string message, bool projectionOnly = false)
    {
        partial = true;
        HasOtherPartialEvidence |= !projectionOnly;
        if (!notices.Contains(message)) notices.Add(message);
    }
    private sealed class AnalysisLimitException : Exception;
}
