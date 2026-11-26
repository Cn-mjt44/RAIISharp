// See https://aka.ms/new-console-template for more information

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
var source = """

using System;
using System.Threading.Tasks;

// Classes are garbage collected references and are not part of the ownership model.
public sealed class D : IDisposable
{
    public void Dispose() { }

    public void Use() { }
}

// Plain disposable structs own their resource and are tracked.
public struct SD : IDisposable
{
    public void Dispose() { }

    public void Use() { }
}

// Async-only disposal is out of scope.
public struct AD : IAsyncDisposable
{
    public ValueTask DisposeAsync() => default;

    public void Use() { }
}

// Ref structs are bound by their own escape rules and are out of scope.
public ref struct RS : IDisposable
{
    public void Dispose() { }

    public void Use() { }
}

public readonly struct ReadOnlySD : IDisposable
{
    public void Dispose() { }

    public void Use() { }
}

// A struct that owns another disposable struct through a member.
public struct Owner : IDisposable
{
    public SD Field;

    public void Dispose() => Field.Dispose();
}

public struct Box
{
    public SD Value;

    public readonly SD ReadOnlyValue;

    public void Use() => Value.Use();

    public void Consume() => Value.Dispose();
}

struct C : System.IDisposable
{ public void Dispose() { }
    void M()
    {
        var d = new SD();
        ref SD r = ref d;
        d.Dispose();
        r.Use();
        if(r == d)
        {
            Console.WriteLine("Is d!")
        }
    }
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

// foreach (var statement in tree.GetRoot().DescendantNodes().OfType<StatementSyntax>())
// {
//     Console.WriteLine($"{statement.GetType()}: {statement}");
// }
// ControlFlowGraph? cfg = ControlFlowGraph.Create(tree.GetRoot().DescendantNodes().Last(x => x.Parent == null), model);
// if(cfg != null)
// {
//     Console.WriteLine(cfg.Blocks);
// }

void PrintNode(SyntaxNode node, StringBuilder stringBuilder, uint spaceCount = 1)
{
    var prefixChars = new Span<char>(new char[spaceCount]);
    prefixChars.Fill('\t');
    string prefix = new string(prefixChars);
    stringBuilder.AppendLine($"{prefix}\"type\": \"{node.GetType().Name}\",");
    // stringBuilder.AppendLine($"{prefix}\"kind\": \"{node.Kind()}\",");
    if(node is MethodDeclarationSyntax method)
    {
        stringBuilder.AppendLine($"{prefix}\"symbol\": \"{method.Identifier}\",");
    }
    stringBuilder.AppendLine($"{prefix}\"child\": [");
    bool first = true;
    foreach(var child in node.ChildNodes())
    {
        if(!first)
        {
            stringBuilder.AppendLine($"{prefix}\t}},");
        }
        first = false;
        stringBuilder.AppendLine($"{prefix}\t{{");
        PrintNode(child, stringBuilder, spaceCount + 2);
    }
    if(!first)
    {
        stringBuilder.AppendLine($"{prefix}\t}}");
    }
    stringBuilder.AppendLine($"{prefix}]");
}
StringBuilder stringBuilder = new StringBuilder();
stringBuilder.AppendLine("{");
PrintNode(tree.GetRoot(), stringBuilder);
stringBuilder.AppendLine("}");
File.WriteAllText("./output.json", stringBuilder.ToString());
Console.WriteLine($"write to{Path.GetFullPath("./output.json")}");


void PrintNode_CFG(ControlFlowRegion node, StringBuilder stringBuilder, uint spaceCount = 1)
{
    var prefixChars = new Span<char>(new char[spaceCount]);
    prefixChars.Fill('\t');
    string prefix = new string(prefixChars);
    stringBuilder.AppendLine($"{prefix}\"type\": \"{node.GetType().Name}\",");
    stringBuilder.AppendLine($"{prefix}\"kind\": \"{node.Kind}\",");
    // if(node is MethodDeclarationSyntax method)
    // {
    //     stringBuilder.AppendLine($"{prefix}\"symbol\": \"{method.Identifier}\",");
    // }
    stringBuilder.AppendLine($"{prefix}\"child\": [");
    bool first = true;
    foreach(var child in node.NestedRegions)
    {
        if(!first)
        {
            stringBuilder.AppendLine($"{prefix}\t}},");
        }
        first = false;
        stringBuilder.AppendLine($"{prefix}\t{{");
        PrintNode_CFG(child, stringBuilder, spaceCount + 2);
    }
    if(!first)
    {
        stringBuilder.AppendLine($"{prefix}\t}}");
    }
    stringBuilder.AppendLine($"{prefix}]");
}

MethodDeclarationSyntax? type = tree.GetRoot().DescendantNodes().Last(x => x is MethodDeclarationSyntax) as MethodDeclarationSyntax;

if (type == null) return;
Console.WriteLine($"type = {type.Identifier}");
ControlFlowGraph? cfg = ControlFlowGraph.Create(type, model);
if(cfg != null)
{
    stringBuilder.Clear();
    stringBuilder.AppendLine("{");
    PrintNode_CFG(cfg.Root, stringBuilder);
    stringBuilder.AppendLine("}");
    File.WriteAllText("./output_cfg.json", stringBuilder.ToString());
    Console.WriteLine($"write to{Path.GetFullPath("./output_cfg.json")}");
    Console.WriteLine(cfg.Parent);
}
// StatementSyntax[] firstFor = tree.GetRoot().DescendantNodes().OfType<StatementSyntax>().ToArray();
// ControlFlowAnalysis? result = model.AnalyzeControlFlow(firstFor);

// Console.WriteLine(result?.Succeeded ?? false);            //True
// Console.WriteLine(result?.ExitPoints.Count() ?? 0);    //2 - continue, and break