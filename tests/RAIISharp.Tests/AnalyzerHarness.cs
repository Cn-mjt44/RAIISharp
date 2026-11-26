using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace RAIISharp.Tests
{
    internal static class AnalyzerHarness
    {
        private const string Helpers = """
            using System;
            using System.Threading.Tasks;

            namespace Helpers
            {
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
            }
            """;

        private static readonly ImmutableArray<MetadataReference> References = CreateReferences();

        public static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
        {
            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var tree = CSharpSyntaxTree.ParseText(source, parseOptions, path: "Test.cs");
            var helpers = CSharpSyntaxTree.ParseText(Helpers, parseOptions, path: "Helpers.cs");

            var compilation = CSharpCompilation.Create(
                "OwnershipUnderTest",
                new[] { helpers, tree },
                References,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable,
                    allowUnsafe: true));

            var errors = compilation
                .GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToArray();

            if (errors.Length > 0)
            {
                throw new InvalidOperationException(
                    "The test source does not compile:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => e.ToString())));
            }

            var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new DisposableOwnershipAnalyzer());
            var diagnostics = await compilation.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync();

            return diagnostics
                .Where(d => d.Location.SourceTree == tree)
                .ToImmutableArray();
        }

        private static ImmutableArray<MetadataReference> CreateReferences()
        {
            var assemblies = new[]
            {
                typeof(object).Assembly,
                typeof(IDisposable).Assembly,
                typeof(IAsyncDisposable).Assembly,
                typeof(Console).Assembly,
                typeof(Enumerable).Assembly,
                typeof(Task).Assembly,
                typeof(ValueTask).Assembly,
            };

            var builder = ImmutableArray.CreateBuilder<MetadataReference>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var assembly in assemblies)
            {
                if (!string.IsNullOrEmpty(assembly.Location) && seen.Add(assembly.Location))
                {
                    builder.Add(MetadataReference.CreateFromFile(assembly.Location));
                }
            }

            // The analyzer targets netstandard2.0, so the facades it compiles against are needed too.
            foreach (var name in new[] { "System.Runtime", "netstandard", "System.Collections", "System.Threading.Tasks" })
            {
                Assembly facade;
                try
                {
                    facade = Assembly.Load(new AssemblyName(name));
                }
                catch (Exception)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(facade.Location) && seen.Add(facade.Location))
                {
                    builder.Add(MetadataReference.CreateFromFile(facade.Location));
                }
            }

            return builder.ToImmutable();
        }
    }
}
