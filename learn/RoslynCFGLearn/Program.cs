// See https://aka.ms/new-console-template for more information

using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
var source = """
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Demo;

// ---------------------------------------------------------------------------
// Support types
// ---------------------------------------------------------------------------

public struct Tracker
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
    retry:;
        if (value < 0) { goto negative; }
        return value;
    negative:
        value = -value;
        goto retry;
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
        var tracker = new Tracker();
        tracker.Dispose();
        using (tracker = new Tracker()) { return 1; }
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

    public static int TryCatchFinally(ref int value)
    {
        try { return 100 / value; }
        catch (DivideByZeroException ex) { return 0; }
        finally { value++; }
    }

    public static int TryCatchFilterFinally(ref int value)
    {
        try { return 100 / value; }
        catch (DivideByZeroException ex) when (ex.Message.Length > 0) { return 0; }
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
// Member references, arrays and ranges
// ---------------------------------------------------------------------------

public sealed class Target
{
    public int Field;

    public int Property { get; set; }
    public int PropertyWithBody{get => Field;}

    public event Action? Changed;

    public int Method() => 0;

    public void Raise() => Changed?.Invoke();
}

public static class References
{
    public static int FieldReference(Target target)
    {
        var result = target.Field;
        return result;
    }

    public static int PropertyReference(Target target)
    {
        var result = target.Property;
        return result;
    }

    public static int MethodReference(Target target)
    {
        Func<int> bound = target.Method;
        var result = bound();
        return result;
    }

    public static int EventReference(Target target)
    {
        Action handler = () => { };
        target.Changed += handler;
        return 0;
    }

    public static int ArrayElementReference(int[] values)
    {
        var result = values[0];
        return result;
    }

    public static int ImplicitIndexerReference(List<int> values)
    {
        var result = values[^1];
        return result;
    }

    public static int[] RangeSlice(int[] values)
    {
        var result = values[1..^1];
        return result;
    }

    public static int[] ArrayCreation()
    {
        var result = new int[3];
        return result;
    }

    public static int[] ArrayInitializer()
    {
        var result = new[] { 1, 2, 3 };
        return result;
    }
}

// ---------------------------------------------------------------------------
// Patterns: each one is its own pattern operation
// ---------------------------------------------------------------------------

public static class Patterns
{
    public static bool IsType(object value)
    {
        var result = value is string;
        return result;
    }

    public static bool IsNull(object? value)
    {
        var result = value is null;
        return result;
    }

    public static bool DeclarationPattern(object value)
    {
        var result = value is int number;
        return result;
    }

    public static bool ConstantPattern(object value)
    {
        var result = value is 5;
        return result;
    }

    public static bool RelationalPattern(int value)
    {
        var result = value is > 5;
        return result;
    }

    public static bool NegatedPattern(int value)
    {
        var result = value is not 5;
        return result;
    }

    public static bool BinaryPattern(int value)
    {
        var result = value is > 0 and < 5;
        return result;
    }

    public static bool RecursivePattern(object value)
    {
        var result = value is string { Length: > 0 };
        return result;
    }

    public static bool DiscardPattern(object value)
    {
        var result = value is var _;
        return result;
    }

    public static bool ListPattern(int[] values)
    {
        var result = values is [1, .., 5];
        return result;
    }

    public static int Discard(int value)
    {
        _ = value + 1;
        return value;
    }
}

// ---------------------------------------------------------------------------
// Values: anonymous objects, generics, tuples, interpolation, typeof, UTF-8
// ---------------------------------------------------------------------------

public static class Values
{
    public static int AnonymousObjectCreation(int value)
    {
        var result = new { value, Doubled = value * 2 };
        return result.Doubled;
    }

    public static T TypeParameterObjectCreation<T>() where T : new()
    {
        var result = new T();
        return result;
    }

    public static bool TupleBinary((int, int) left, (int, int) right)
    {
        var result = left == right;
        return result;
    }


    public static (int, int) TupleConstructAndDeconstruct((int, int) value)
    {
        int x, y;
        (x, y) = value;
        return (y , x);
    }

    public static string InterpolatedString(int value)
    {
        var result = $"value {value,5:F2}";
        return result;
    }

    public static ReadOnlySpan<byte> Utf8String()
    {
        var result = "abc"u8;
        return result;
    }

    public static Type TypeOf()
    {
        var result = typeof(int);
        return result;
    }
}

// ---------------------------------------------------------------------------
// unsafe: address-of, sizeof, function pointer, inline array
// ---------------------------------------------------------------------------

[InlineArray(4)]
public struct Quad
{
    private int _element0;
}

public static unsafe class Unsafe
{
    public static int AddressOf(int value)
    {
        var local = value;
        int* pointer = &local;
        var result = *pointer;
        return result;
    }

    public static int SizeOf()
    {
        var result = sizeof(int);
        return result;
    }

    public static int FunctionPointer(int value)
    {
        delegate*<int, int> pointer = &Twice;
        var result = pointer(value);
        return result;

        static int Twice(int input) => input * 2;
    }

    public static int InlineArrayAccess()
    {
        var buffer = new Quad();
        buffer[0] = 1;
        var result = buffer[0];
        return result;
    }
}

// ---------------------------------------------------------------------------
// dynamic
// ---------------------------------------------------------------------------

public static class Dynamics
{
    public static int DynamicInvocation(dynamic target)
    {
        var result = target.Method();
        return result;
    }

    public static int DynamicIndexerAccess(dynamic target)
    {
        var result = target[0];
        return result;
    }

    public static void DynamicMemberReference(dynamic target)
    {
        target.Field = 1;
    }
}

// ---------------------------------------------------------------------------
// Query translation and a caught exception
// ---------------------------------------------------------------------------

public static class Queries
{
    public static int TranslatedQuery(List<int> values)
    {
        var query = from value in values where value > 0 select value;
        var result = 0;
        foreach (var item in query) { result += item; }
        return result;
    }
}

public static class Exceptions
{
    public static int CaughtException()
    {
        try { return 1; }
        catch (Exception ex) { return ex.Message.Length; }
    }

    // A throwing arm is the only place a None operation shows up in a CFG.
    public static int ThrowArm(int value)
    {
        var result = value switch
        {
            0 => 1,
            _ => throw new ArgumentException(),
        };
        return result;
    }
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
// The whole shared framework. A hand-picked subset leaves types such as decimal, Span<T> or
// System.Linq.Expressions unresolved, which silently turns sample code into invalid operations
// and hides the CFGs it should have produced.
var assemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
    .Split(Path.PathSeparator)
    .Select(path => MetadataReference.CreateFromFile(path))
    .ToArray();
var compilation = CSharpCompilation.Create("MyCompilation",
    syntaxTrees: new[] { tree },
    references: assemblies,
    // Unsafe is needed for address-of, sizeof, function pointers and inline arrays in the sample.
    options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
foreach(var diagnostic in compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error))
{
    Console.WriteLine($"sample error {diagnostic.Id}: {diagnostic.GetMessage()}");
}
SemanticModel model = compilation.GetSemanticModel(tree);

var operationInterfaces = typeof(IOperation).Assembly.GetTypes()
    .Where(interfaceType => interfaceType.IsInterface
        && typeof(IOperation).IsAssignableFrom(interfaceType))
    .Select(x=>new KeyValuePair<Type, bool>(x, false))
    .ToDictionary();

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    // Keep source text readable instead of escaping it into \u003C style sequences.
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

// Every string is newline-checked: a multi-line string becomes an array with one element per line,
// so "ABC\nEFG" is written as ["ABC", "EFG"]. A single-line string stays a plain string.
static object Lines(string text)
{
    string[] lines = text.ReplaceLineEndings("\n").Split('\n');
    return lines.Length == 1 ? lines[0] : lines;
}

// foreach (var statement in tree.GetRoot().DescendantNodes().OfType<StatementSyntax>())
// {
//     Console.WriteLine($"{statement.GetType()}: {statement}");
// }
// ControlFlowGraph? cfg = ControlFlowGraph.Create(tree.GetRoot().DescendantNodes().Last(x => x.Parent == null), model);
// if(cfg != null)
// {
//     Console.WriteLine(cfg.Blocks);
// }

Dictionary<string, object?> BuildSyntaxNode(SyntaxNode node)
{
    var result = new Dictionary<string, object?>
    {
        ["type"] = Lines(node.GetType().Name),
    };
    if(node is MethodDeclarationSyntax method)
    {
        result["symbol"] = Lines(method.Identifier.Text);
    }
    result["child"] = node.ChildNodes().Select(BuildSyntaxNode).ToList();
    return result;
}

var syntaxTreePath = Path.GetFullPath("./output_syntax.json");
File.WriteAllText(syntaxTreePath, JsonSerializer.Serialize(BuildSyntaxNode(tree.GetRoot()), jsonOptions));
Console.WriteLine($"write to{syntaxTreePath}");

Dictionary<string, object?> BuildOperation(ControlFlowGraph cfg, IOperation operation)
{
    string info = operation.Kind.ToString();
    if(operation.ConstantValue.HasValue)
    {
        info += $"({operation.ConstantValue.Value})";
    }
    
    if(operation.Type != null)
    {
        info += $" -> {operation.Type.ContainingNamespace}.{operation.Type}";
    }
    var result = new Dictionary<string, object?>
    {
        ["info"] = Lines(info),
    };
    result["type"] = operation.GetType().ToString();
    // Synthesized by the CFG lowering: `src` is the construct it came from, not an operation you can point at.
    if(operation.IsImplicit)
    {
        result["implicit"] = true;
    }
    if(operation is IFlowAnonymousFunctionOperation anonymous)
    {
        result["anonymous_function"] = BuildCfgRegion(cfg.GetAnonymousFunctionControlFlowGraph(anonymous));
    }
    else
    {
        result["src"] = Lines(operation.Syntax.ToFullString());
    }
    result["child"] = operation.ChildOperations.Select(x => BuildOperation(cfg, x)).ToList();
    var types = operation.GetType().GetInterfaces();
    foreach(var type in types)
    {
        if(operationInterfaces.ContainsKey(type))
        {
            operationInterfaces[type] = true;
        }
    }
    return result;
}

Dictionary<string, object?>? BuildCfgBranch(ControlFlowGraph cfg, ControlFlowBranch? branch)
{
    if(branch == null) return null;
    int index = branch.Destination != null ? cfg.Blocks.IndexOf(branch.Destination) : -1;
    return new Dictionary<string, object?>
    {
        ["semantics"] = Lines(branch.Semantics.ToString()),
        ["hash"] = branch.GetHashCode(),
        ["destination"] = index >= 0 ? $"block[{index}]" : null,
    };
}

Dictionary<string, object?> BuildCfgBlock(ControlFlowGraph cfg, BasicBlock block)
{
    var result = new Dictionary<string, object?>
    {
        ["kind"] = Lines(block.Kind.ToString()),
        ["condition_kind"] = Lines(block.ConditionKind.ToString()),
        ["hash"] = block.GetHashCode(),
        ["conditional"] = BuildCfgBranch(cfg, block.ConditionalSuccessor),
        ["fall_through"] = BuildCfgBranch(cfg, block.FallThroughSuccessor),
        ["operations"] = block.Operations.Select(x => BuildOperation(cfg, x)).ToList(),
    };
    if(block.BranchValue != null)
    {
        result["branch_value"] = BuildOperation(cfg, block.BranchValue);
    }
    return result;
}

Dictionary<string, object?> BuildCfgRegion(ControlFlowGraph cfg, ControlFlowRegion? region = null)
{
    region ??= cfg.Root;
    var locals = new Dictionary<string, object?>(StringComparer.Ordinal);
    var anonymousIndex = 0;
    foreach(var local in region.Locals)
    {
        // Lowered constructs (foreach/using/deconstruction) introduce synthetic locals without a name.
        string name = local.Name ?? $"anonymous{anonymousIndex++}";
        string type = local.RefKind > RefKind.None ? (local.RefKind.ToString() + " ") : "";
        locals[name] = Lines($"{type}{local.Type.ContainingNamespace}.{local.Type}");
    }
    // Nested regions claim their blocks first, so a shared block is written at its innermost region.
    var blocks = new Dictionary<string, object?>(region.LastBlockOrdinal - region.FirstBlockOrdinal + 1);
    for(int i = region.FirstBlockOrdinal; i <= region.LastBlockOrdinal; i++)
    {
        bool blockOfThisLevel = true;
        foreach(var child in region.NestedRegions)
        {
            if(i >= child.FirstBlockOrdinal && i <= child.LastBlockOrdinal)
            {
                blocks[$"block[{child.FirstBlockOrdinal} .. {child.LastBlockOrdinal}]"] = BuildCfgRegion(cfg, child);
                blockOfThisLevel = false;
                i = child.LastBlockOrdinal;
                break;
            }
        }
        if(blockOfThisLevel)
        {
            blocks[$"block[{i}]"] = BuildCfgBlock(cfg, cfg.Blocks[i]);
        }
    }
    var result = new Dictionary<string, object?>(6);
    result["kind"] = Lines(region.Kind.ToString());
    if(region.Kind == ControlFlowRegionKind.Root)
    {
        result["src"] = Lines(cfg.OriginalOperation.Syntax.ToFullString());
    }
    result["ids"] = region.CaptureIds.Select(x => Lines(x.ToString() ?? string.Empty)).ToList();
    result["locals"] = locals;
    result["blocks"] = blocks;
    // region.EnclosingRegion is parent region, not need to show
    result["local_functions"] = region.LocalFunctions
        .Select(func => BuildCfgRegion(cfg.GetLocalFunctionControlFlowGraph(func)))
        .ToList();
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
    var cfgPath = Path.GetFullPath($"./output_cfg{cfgIndex++:00}.{DescribeBody(node)}.json");
    File.WriteAllText(cfgPath, JsonSerializer.Serialize(BuildCfgRegion(cfg), jsonOptions));
    Console.WriteLine($"write to{cfgPath}");
}


IEnumerable<Type> GetDirectBaseInterfaces(Type interfaceType)
{
    var inheritedInterfaces = interfaceType.GetInterfaces();
    return inheritedInterfaces.Where(candidate =>
        !inheritedInterfaces.Any(other => other != candidate && candidate.IsAssignableFrom(other)));
}

Dictionary<string, object?> BuildInterfaceTree(Type parent, bool cfgOnly = false)
{
    return operationInterfaces
        .Where(candidate => (!cfgOnly || candidate.Value) && candidate.Key != parent && GetDirectBaseInterfaces(candidate.Key).Contains(parent))
        .OrderBy(candidate => candidate.Key.Name, StringComparer.Ordinal)
        .ToDictionary(
            candidate => candidate.Key.Name,
            candidate => (object?)BuildInterfaceTree(candidate.Key, cfgOnly),
            StringComparer.Ordinal);
}

var operationTreePath = Path.GetFullPath("./output_IOperationTree.json");
File.WriteAllText(operationTreePath, JsonSerializer.Serialize(
    new Dictionary<string, object?> { [nameof(IOperation)] = BuildInterfaceTree(typeof(IOperation)) },
    jsonOptions));
Console.WriteLine($"write to{operationTreePath}");
var operationTreePath_cfgOnly = Path.GetFullPath("./output_IOperationTree.cfgOnly.json");
File.WriteAllText(operationTreePath_cfgOnly, JsonSerializer.Serialize(
    new Dictionary<string, object?> { [nameof(IOperation)] = BuildInterfaceTree(typeof(IOperation), true) },
    jsonOptions));
Console.WriteLine($"write to{operationTreePath_cfgOnly}");


// StatementSyntax[] firstFor = tree.GetRoot().DescendantNodes().OfType<StatementSyntax>().ToArray();
// ControlFlowAnalysis? result = model.AnalyzeControlFlow(firstFor);

// Console.WriteLine(result?.Succeeded ?? false);            //True
// Console.WriteLine(result?.ExitPoints.Count() ?? 0);    //2 - continue, and break