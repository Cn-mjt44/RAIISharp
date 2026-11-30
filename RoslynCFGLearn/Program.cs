// See https://aka.ms/new-console-template for more information

using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
var source = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Demo;

// ---------------------------------------------------------------------------
// Support types
// ---------------------------------------------------------------------------

public struct Tracker : IDisposable
{
    public void Dispose() { }
}

public struct AsyncTracker : IAsyncDisposable
{
    public ValueTask DisposeAsync() => default;
}

// Pattern-based Dispose() without IDisposable: the CFG never models it.
public struct PatternEnumerator
{
    public int Current => 0;

    public bool MoveNext() => false;

    public void Dispose() { }
}

public struct PatternEnumerable
{
    public PatternEnumerator GetEnumerator() => default;
}

// Same shape, but the enumerator implements IDisposable.
public struct DisposableEnumerator : IDisposable
{
    public int Current => 0;

    public bool MoveNext() => false;

    public void Dispose() { }
}

public struct DisposableEnumerable
{
    public DisposableEnumerator GetEnumerator() => default;
}

public sealed class Person
{
    public required string Name { get; init; }
}

public readonly record struct Circle(double Radius);

// ---------------------------------------------------------------------------
// Branches
// ---------------------------------------------------------------------------

public static class Branches
{
    public static int IfStatement(int value)
    {
        if (value > 0)
        {
            return 1;
        }
        return 0;
    }

    public static int IfElseStatement(int value)
    {
        if (value > 0) { return 1; }
        else { return -1; }
    }

    public static int ConditionalOperator(int value) => value > 0 ? 1 : -1;

    public static int ConditionalNested(int value) => value > 0 ? 1 : value < 0 ? -1 : 0;

    public static int NullConditional(string? text) => text?.Length ?? 0;

    public static string NullCoalescingAssignment(string? text)
    {
        text ??= "fallback";
        return text;
    }

    public static bool ShortCircuitAnd(int left, int right) => left > 0 && right > 0;

    public static bool ShortCircuitOr(int left, int right) => left > 0 || right > 0;

    public static int SwitchStatement(int code)
    {
        switch (code)
        {
            case 0:
                return 1;
            case 1:
            case 2:
                return 2;
            default:
                return 3;
        }
    }

    public static int SwitchGotoCase(int code)
    {
        var result = 0;
        switch (code)
        {
            case 1:
                result = 1;
                goto case 2;
            case 2:
                result += 2;
                break;
        }
        return result;
    }

    public static string SwitchExpression(object? shape) => shape switch
    {
        null => "none",
        Circle { Radius: > 10 } => "big circle",
        Circle => "circle",
        _ => "other",
    };

    public static bool RelationalPatterns(int value) => value is > 0 and < 10;

    public static bool ListPattern(int[] values) => values is [1, .., 5];
}

// ---------------------------------------------------------------------------
// Loops
// ---------------------------------------------------------------------------

public static class Loops
{
    public static int ForLoop(int count)
    {
        var total = 0;
        for (var i = 0; i < count; i++)
        {
            total += i;
        }
        return total;
    }

    public static int ForLoopBreakContinue(int count)
    {
        var total = 0;
        for (var i = 0; i < count; i++)
        {
            if (i % 2 == 0) { continue; }
            if (total > 10) { break; }
            total += i;
        }
        return total;
    }

    public static int WhileLoop(int count)
    {
        var index = 0;
        while (index < count) { index++; }
        return index;
    }

    public static int DoWhileLoop(int count)
    {
        var index = 0;
        do { index++; } while (index < count);
        return index;
    }

    public static int GotoLabel(int value)
    {
        if (value < 0) { goto negative; }
        return value;
    negative:
        return -value;
    }

    public static int ForeachArray(int[] values)
    {
        var total = 0;
        foreach (var value in values) { total += value; }
        return total;
    }

    public static int ForeachPattern(PatternEnumerable source)
    {
        var total = 0;
        foreach (var item in source) { total += item; }
        return total;
    }

    public static int ForeachDisposable(DisposableEnumerable source)
    {
        var total = 0;
        foreach (var item in source) { total += item; }
        return total;
    }

    public static int ForeachString(string text)
    {
        var total = 0;
        foreach (var character in text) { total += character; }
        return total;
    }

    public static int ForeachRefSpan(int[] values)
    {
        var total = 0;
        foreach (ref var element in values.AsSpan()) { total += element; }
        return total;
    }

    public static int ForeachDeconstruction(Dictionary<int, string> map)
    {
        var total = 0;
        foreach (var (key, text) in map) { total += key + text.Length; }
        return total;
    }
}

// ---------------------------------------------------------------------------
// Resources and exceptions
// ---------------------------------------------------------------------------

public static class Resources
{
    public static int LockStatement(object gate)
    {
        lock (gate) { return 1; }
    }

    public static int UsingStatement()
    {
        using (var tracker = new Tracker()) { return 1; }
    }

    public static int UsingDeclaration()
    {
        using var tracker = new Tracker();
        return 1;
    }

    public static int TryCatch()
    {
        try { return 1; }
        catch (InvalidOperationException) { return 2; }
    }

    public static int TryCatchFilter(int divisor)
    {
        try { return 100 / divisor; }
        catch (DivideByZeroException ex) when (ex.Message.Length > 0) { return 0; }
    }

    public static int TryFinally(int value)
    {
        try { return value; }
        finally { value++; }
    }

    public static int CheckedBlock(int value)
    {
        checked { return value * 2; }
    }
}

// ---------------------------------------------------------------------------
// ref / stackalloc
// ---------------------------------------------------------------------------

public static class Refs
{
    public static int RefLocal(int value)
    {
        var slot = value;
        ref var alias = ref slot;
        alias++;
        return slot;
    }

    public static ref int RefReturn(ref int slot) => ref slot;

    public static int RefReadonly(int value)
    {
        ref readonly var alias = ref value;
        return alias;
    }

    public static int StackAlloc(int seed)
    {
        Span<int> buffer = stackalloc int[2];
        buffer[0] = seed;
        return buffer[0];
    }
}

// ---------------------------------------------------------------------------
// Anonymous functions and local functions
// ---------------------------------------------------------------------------

public static class Functions
{
    public static int ExpressionLambda(int factor)
    {
        Func<int, int> expression = value => value * factor;
        return expression(1);
    }

    public static int StatementLambda()
    {
        Func<List<int>, int> statement = list =>
        {
            var total = 0;
            foreach (var value in list)
            {
                if (value > 0) { total += value; }
            }
            return total;
        };
        return statement(new List<int>());
    }

    public static int LambdaWithTry(int divisor)
    {
        Func<int, string> guarded = value =>
        {
            try
            {
                using var tracker = new Tracker();
                return (100 / value).ToString();
            }
            catch (DivideByZeroException) { return "inf"; }
        };
        return guarded(divisor).Length;
    }

    public static int CurriedLambda()
    {
        Func<int, Func<int, int>> curried = x => y => x + y;
        return curried(1)(2);
    }

    public static int NestedLambdaInBlock()
    {
        Func<int, Func<int, int>> outer = x =>
        {
            var offset = x;
            Func<int, int> inner = y => y + offset;
            return inner;
        };
        return outer(1)(2);
    }

    public static async Task<int> AsyncLambda(Task<int> pending)
    {
        Func<Task<int>> deferred = async () =>
        {
            var awaited = await pending;
            return awaited + 1;
        };
        return await deferred();
    }

    public static int ExpressionTree()
    {
        System.Linq.Expressions.Expression<Func<int, int>> expression = value => value + 1;
        return expression.Compile()(1);
    }

    public static int StaticLambda()
    {
        Func<int, int> stateless = static value => value * 3;
        return stateless(1);
    }

    public static int AnonymousMethod()
    {
        Func<int, int> anonymous = delegate (int value) { return value - 1; };
        return anonymous(1);
    }

    public static int LocalFunction(int value)
    {
        return Doubled(value);

        static int Doubled(int input) => input * 2;
    }

    public static int LambdaInLocalFunction(List<int> values, int limit)
    {
        Predicate<int> below = item => item < limit;
        return values.FindAll(below).Count;
    }

    public static int Closure()
    {
        var captured = 1;
        Func<int, int> closure = value => value + captured;
        captured++;
        return closure(1);
    }

    // Contrast: the lambda is dropped together with the return, so it never reaches the CFG.
    public static Func<int, int> ReturnedLambda() => value => value + 1;
}

// ---------------------------------------------------------------------------
// Objects and initializers
// ---------------------------------------------------------------------------

public static class Objects
{
    public static Person ObjectInitializer() => new Person { Name = "Ada" };

    public static Tracker TargetTypedNew() => new();

    public static Circle WithExpression(Circle circle) => circle with { Radius = 2 };

    public static int AnonymousType(int value) => new { value, Doubled = value * 2 }.Doubled;

    public static int[] CollectionExpression() => [1, 2, 3];

    public static string Interpolation(Tracker tracker) => $"{tracker}";
}

// ---------------------------------------------------------------------------
// async
// ---------------------------------------------------------------------------

public static class AsyncFlows
{
    public static async Task<int> AwaitValue(Task<int> pending)
    {
        var value = await pending;
        return value + 1;
    }

    public static async Task<int> AwaitUsing(AsyncTracker tracker)
    {
        await using (tracker) { }
        return 1;
    }

    public static async Task<int> AwaitForeach(IAsyncEnumerable<int> stream)
    {
        var total = 0;
        await foreach (var item in stream) { total += item; }
        return total;
    }

    public static async Task<int> AsyncLocalFunction(Task<int> pending)
    {
        async Task<int> Local() => await pending;
        return await Local();
    }
}

// ---------------------------------------------------------------------------
// Iterators
// ---------------------------------------------------------------------------

public static class Iterators
{
    public static IEnumerable<int> YieldReturn(int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return i;
        }
    }

    public static IEnumerable<int> YieldBreak(int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (i == 2) { yield break; }
            yield return i;
        }
    }

    public static async IAsyncEnumerable<int> AsyncYieldReturn(int count)
    {
        await Task.Yield();
        yield return count;
    }
}

// ---------------------------------------------------------------------------
// Member bodies: the CFG exists for these too, not just for methods
// ---------------------------------------------------------------------------

public sealed class Members
{
    private readonly Func<int, int> _field = value => value * 3;

    private int _value;

    // Property initializer.
    public Func<int, int> Property { get; } = value => value + 1;

    public int Getter
    {
        get { return _value; }
    }

    public int Setter
    {
        set { _value = value; }
    }

    public int this[int index]
    {
        get { return index + _value; }
        set { _value = value - index; }
    }

    // No CFG: Roslyn exposes no body operation for an arrow-bodied property or indexer.
    public int ArrowProperty => _value;

    public event Action? Changed
    {
        add { _value++; }
        remove { _value--; }
    }

    public Members(int start)
    {
        _value = start;
    }

    static Members()
    {
        Console.WriteLine("static ctor");
    }

    ~Members()
    {
        _value = 0;
    }

    public static Members operator +(Members left, Members right) => left;

    public void WithDefault(int value = 5)
    {
        _value = value;
    }

    public Func<int, int> FieldClosure() => _field;
}
""";
var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
var tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: "Test.cs");
var assemblies = new[]
{
    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
    MetadataReference.CreateFromFile(typeof(IDisposable).Assembly.Location),
    MetadataReference.CreateFromFile(typeof(IAsyncDisposable).Assembly.Location),
    MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
    MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
    MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
    MetadataReference.CreateFromFile(typeof(ValueTask).Assembly.Location),
};
var compilation = CSharpCompilation.Create("MyCompilation",
    syntaxTrees: new[] { tree }, references: assemblies);
SemanticModel model = compilation.GetSemanticModel(tree);

var operationInterfaces = typeof(IOperation).Assembly.GetTypes()
    .Where(interfaceType => interfaceType.IsInterface
        && typeof(IOperation).IsAssignableFrom(interfaceType))
    .ToArray();

IEnumerable<Type> GetDirectBaseInterfaces(Type interfaceType)
{
    var inheritedInterfaces = interfaceType.GetInterfaces();
    return inheritedInterfaces.Where(candidate =>
        !inheritedInterfaces.Any(other => other != candidate && candidate.IsAssignableFrom(other)));
}

XElement BuildInterfaceTree(Type interfaceType)
{
    return new XElement("interface",
        new XAttribute("name", interfaceType.Name),
        operationInterfaces
            .Where(candidate => candidate != interfaceType && GetDirectBaseInterfaces(candidate).Contains(interfaceType))
            .OrderBy(candidate => candidate.Name, StringComparer.Ordinal)
            .Select(BuildInterfaceTree));
}

var xmlSettings = new XmlWriterSettings
{
    Indent = true,
    IndentChars = "  ",
    NewLineChars = "\n",
    // Source text keeps its own newlines; Indent still puts one element per line.
    NewLineHandling = NewLineHandling.None,
};

void WriteXml(string path, XElement root)
{
    using var writer = XmlWriter.Create(path, xmlSettings);
    root.Save(writer);
}

var operationTreePath = Path.GetFullPath("./output_IOperationTree.xml");
WriteXml(operationTreePath, new XElement("interfaces", BuildInterfaceTree(typeof(IOperation))));
Console.WriteLine($"write to{operationTreePath}");

// foreach (var statement in tree.GetRoot().DescendantNodes().OfType<StatementSyntax>())
// {
//     Console.WriteLine($"{statement.GetType()}: {statement}");
// }
// ControlFlowGraph? cfg = ControlFlowGraph.Create(tree.GetRoot().DescendantNodes().Last(x => x.Parent == null), model);
// if(cfg != null)
// {
//     Console.WriteLine(cfg.Blocks);
// }

XElement BuildSyntaxNode(SyntaxNode node)
{
    var result = new XElement("syntax", new XAttribute("type", node.GetType().Name));
    if(node is MethodDeclarationSyntax method)
    {
        result.Add(new XAttribute("symbol", method.Identifier.Text));
    }
    result.Add(node.ChildNodes().Select(BuildSyntaxNode));
    return result;
}

var syntaxTreePath = Path.GetFullPath("./output_syntax.xml");
WriteXml(syntaxTreePath, BuildSyntaxNode(tree.GetRoot()));
Console.WriteLine($"write to{syntaxTreePath}");

// CDATA writes the text verbatim instead of escaping it into &lt;, &gt; and &amp;.
// One section cannot contain "]]>", so split there and keep the pieces adjacent.
static IEnumerable<XNode> Literal(string text, bool surround = false)
{
    if(surround)
        text = $"\n{text}\n";
    int start = 0;
    int index;
    while((index = text.IndexOf("]]>", start, StringComparison.Ordinal)) >= 0)
    {
        yield return new XCData(text[start..(index + 2)]);
        start = index + 2;
    }
    yield return new XCData(text[start..]);
}

XElement BuildOperation(ControlFlowGraph cfg, IOperation operation)
{
    string info = operation.Kind.ToString();
    if(operation.ConstantValue.HasValue)
    {
        info += $"({operation.ConstantValue.Value})";
    }
    if(operation.Type != null)
    {
        info += $"[{operation.Type.ContainingNamespace}.{operation.Type}]";
    }
    var result = new XElement("operation", new XElement("info", info));
    // Synthesized by the CFG lowering: `src` is the construct it came from, not an operation you can point at.
    if(operation.IsImplicit)
    {
        result.Add(new XAttribute("implicit", true));
    }
    // Element content, not an attribute: XML attribute values normalize newlines into spaces.
    if(operation is IFlowAnonymousFunctionOperation anonymous)
    {
        result.Add(BuildCfgRegion(cfg.GetAnonymousFunctionControlFlowGraph(anonymous)));
    }
    else
    {
        result.Add(new XElement("src", operation.Syntax.ToFullString()));
    }
    result.Add(new XElement("child", operation.ChildOperations.Select(x => BuildOperation(cfg, x))));
    return result;
}

XElement? BuildCfgBranch(string name, ControlFlowBranch? branch)
{
    if(branch == null) return null;
    return new XElement(name,
        new XAttribute("semantics", branch.Semantics.ToString()),
        new XAttribute("hash", branch.GetHashCode()),
        new XAttribute("destination", branch.Destination?.GetHashCode() ?? 0));
}

XElement BuildCfgBlock(ControlFlowGraph cfg, BasicBlock block)
{
    return new XElement("block",
        new XAttribute("id", $"block_{block.Ordinal}"),
        new XAttribute("kind", block.Kind.ToString()),
        new XAttribute("hash", block.GetHashCode()),
        BuildCfgBranch("conditional", block.ConditionalSuccessor),
        BuildCfgBranch("fall_through", block.FallThroughSuccessor),
        new XElement("operations", block.Operations.Select(x => BuildOperation(cfg, x))));
}

XElement BuildCfgRegion(ControlFlowGraph cfg, ControlFlowRegion? region = null, HashSet<int>? printedBlock = null)
{
    region ??= cfg.Root;
    printedBlock ??= new HashSet<int>();
    var locals = new XElement("locals");
    var anonymousIndex = 0;
    foreach(var local in region.Locals)
    {
        // Lowered constructs (foreach/using/deconstruction) introduce synthetic locals without a name.
        string name = local.Name ?? $"anonymous{anonymousIndex++}";
        string type = local.RefKind > RefKind.None ? (local.RefKind.ToString() + " ") : "";
        // Child elements, not attributes: an attribute value would escape '<' and '>' of generic types.
        locals.Add(new XElement(name, $"{type}{local.Type.ContainingNamespace}.{local.Type}"));
    }
    // Nested regions claim their blocks first, so a shared block is written at its innermost region.
    var child = region.NestedRegions.Select(x => BuildCfgRegion(cfg, x, printedBlock)).ToList();
    var blocks = new XElement("blocks");
    for(int i = region.FirstBlockOrdinal; i <= region.LastBlockOrdinal; i++)
    {
        if(printedBlock.Add(i))
        {
            blocks.Add(BuildCfgBlock(cfg, cfg.Blocks[i]));
        }
        else
        {
            blocks.Add(new XElement("block_ref",
                new XAttribute("id", $"block_{i}"),
                new XAttribute("hash", cfg.Blocks[i].GetHashCode())));
        }
    }
    var result = new XElement("region", new XAttribute("kind", region.Kind.ToString()));
    if(region.Kind == ControlFlowRegionKind.Root)
    {
        result.Add(new XElement("src", Literal(cfg.OriginalOperation.Syntax.ToFullString(), true)));
    }
    result.Add(new XElement("captures", region.CaptureIds.Select(x => new XElement("capture", x.ToString()))));
    result.Add(locals);
    result.Add(blocks);
    result.Add(child);
    // region.EnclosingRegion is parent region, not need to show
    result.Add(region.LocalFunctions.Select(func => BuildCfgRegion(cfg.GetLocalFunctionControlFlowGraph(func))));
    return result;
}

// A CFG exists for every body, not just for method bodies: accessors, operators, constructors,
// destructors and field/property/parameter initializers all have one. Walking the nodes and keeping
// whichever of those bodies they produce also keeps source order in the file numbering.
// Arrow-bodied properties and indexers are the exception - Roslyn reports no operation for them.
string DescribeBody(SyntaxNode node)
{
    string owner = node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault()?.Identifier.Text ?? "global";
    string member = node switch
    {
        MethodDeclarationSyntax method => method.Identifier.Text,
        ConstructorDeclarationSyntax constructor =>
            constructor.Modifiers.Any(modifier => modifier.IsKind(SyntaxKind.StaticKeyword)) ? ".cctor" : ".ctor",
        DestructorDeclarationSyntax => "~Finalize",
        OperatorDeclarationSyntax @operator => "operator" + @operator.OperatorToken.Text,
        AccessorDeclarationSyntax accessor => $"{DescribeMember(accessor)}.{accessor.Keyword.Text}",
        EqualsValueClauseSyntax initializer => $"{DescribeMember(initializer.Parent)}.init",
        _ => node.Kind().ToString(),
    };
    return $"{owner}.{member}";
}

string DescribeMember(SyntaxNode? node) => node switch
{
    // An accessor hangs off an AccessorListSyntax, which hangs off the property/indexer/event.
    AccessorDeclarationSyntax accessor => DescribeMember(accessor.Parent),
    AccessorListSyntax accessorList => DescribeMember(accessorList.Parent),
    IndexerDeclarationSyntax => "this[]",
    PropertyDeclarationSyntax property => property.Identifier.Text,
    EventDeclarationSyntax @event => @event.Identifier.Text,
    VariableDeclaratorSyntax variable => variable.Identifier.Text,
    ParameterSyntax parameter => parameter.Identifier.Text,
    _ => node?.Kind().ToString() ?? "unknown",
};


var cfgIndex = 0;
var visitedBodies = new HashSet<IOperation>(ReferenceEqualityComparer.Instance);
foreach(var node in tree.GetRoot().DescendantNodes())
{
    IOperation? body = model.GetOperation(node);
    if(body is not (IMethodBodyOperation or IConstructorBodyOperation
        or IFieldInitializerOperation or IPropertyInitializerOperation
        or IParameterInitializerOperation)) continue;
    if(!visitedBodies.Add(body)) continue;
    ControlFlowGraph? cfg = body switch
    {
        IMethodBodyOperation method => ControlFlowGraph.Create(method),
        IConstructorBodyOperation constructor => ControlFlowGraph.Create(constructor),
        IFieldInitializerOperation field => ControlFlowGraph.Create(field),
        IPropertyInitializerOperation property => ControlFlowGraph.Create(property),
        IParameterInitializerOperation parameter => ControlFlowGraph.Create(parameter),
        _ => null,
    };
    if(cfg == null) continue;
    var cfgPath = Path.GetFullPath($"./cfg_{cfgIndex++:00}.{DescribeBody(node)}.xml");
    WriteXml(cfgPath, BuildCfgRegion(cfg));
    Console.WriteLine($"write to{cfgPath}");
}
// StatementSyntax[] firstFor = tree.GetRoot().DescendantNodes().OfType<StatementSyntax>().ToArray();
// ControlFlowAnalysis? result = model.AnalyzeControlFlow(firstFor);

// Console.WriteLine(result?.Succeeded ?? false);            //True
// Console.WriteLine(result?.ExitPoints.Count() ?? 0);    //2 - continue, and break