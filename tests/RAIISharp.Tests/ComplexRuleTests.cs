using Xunit;

namespace RAIISharp.Tests
{
    public sealed class ComplexRuleTests
    {
        [Fact]
        public Task NestedValidTryScopes() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var outer = new SD();
                    try
                    {
                        var inner = new SD();
                        try { inner.Use(); outer.Use(); }
                        finally { inner.Dispose(); }
                        outer.Use();
                    }
                    finally { outer.Dispose(); }
                }
            }
            """);

        [Fact]
        public Task SequentialValidTryScopes() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var first = new SD();
                    try { first.Use(); } finally { first.Dispose(); }
                    var second = new SD();
                    try { second.Use(); } finally { second.Dispose(); }
                }
            }
            """);

        [Fact]
        public Task UsingStatementIsAValidScope() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    using (var d = new SD())
                    {
                        d.Use();
                    }
                }
            }
            """);

        [Fact]
        public Task UsingAssignmentInsideReleasingFinallyIsAValidScope() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try { }
                    finally
                    {
                        d.Dispose();
                        using (d = new SD()) { }
                    }
                }
            }
            """);

        [Fact]
        public Task UsingAssignmentWithArgumentLocalKeepsTheAssignedSlot() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                static SD Make(int seed) => new SD();

                void M()
                {
                    var d = new SD();
                    try { }
                    finally
                    {
                        d.Dispose();
                        int seed = 1;
                        using (d = Make(seed)) { }
                    }
                }
            }
            """);

        [Fact]
        public Task UsingDeclarationIsAValidScope() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    using var d = new SD();
                    d.Use();
                }
            }
            """);

        [Fact]
        public Task LocalFunctionParameterIsReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Outer()
                {
                    void Inner(SD value) { }
                }
            }
            """,
            "RAII0001@7");

        [Fact]
        public Task LambdaBodyIsAnalyzedSeparately() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    System.Action act = () =>
                    {
                        var d = new SD();
                    };
                    act();
                }
            }
            """,
            "RAII0005@9");

        [Fact]
        public Task MultipleFieldsInOwnedStructAreReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public SD First;
                public SD Second;
                public void Dispose() { }
            }
            """,
            "RAII0014@5",
            "RAII0014@6");

        [Fact]
        public Task TryCatchFinallyIsAValidScope() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try
                    {
                        d.Use();
                    }
                    catch
                    {
                        d.Use();
                    }
                    finally
                    {
                        d.Dispose();
                    }
                }
            }
            """);

        [Fact]
        public Task ConditionalDisposeIsReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(bool condition)
                {
                    var d = new SD();
                    try
                    {
                        d.Use();
                    }
                    finally
                    {
                        if (condition) d.Dispose();
                    }
                }
            }
            """,
            "RAII0005@7",
            "RAII0011@10",
            "RAII0005@14",
            "RAII0011@14");

        [Fact]
        public Task RefRebindInsideValidTryIsNotReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD first, ref SD second)
                {
                    ref SD current = ref first;
                    current = ref second;
                    current.Use();
                }
            }
            """);

        [Fact]
        public Task RefReadOnlyLocalIsNotReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try
                    {
                        ref readonly SD view = ref d;
                        view.Use();
                    }
                    finally
                    {
                        d.Dispose();
                    }
                }
            }
            """);

        [Fact]
        public Task OutAndReturnByValueIsMultipleOutputs() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M(out SD first) => throw new System.Exception();
            }
            """,
            "RAII0002@5");

        [Fact]
        public Task OutAndReturnBodyReportsOutputAndOutPosition() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M(out SD first)
                {
                    first = new SD();
                    return new SD();
                }
            }
            """,
            "RAII0002@5", "RAII0009@8");

        [Fact]
        public Task MultipleInvalidOperationsInOneBlock() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var a = new SD();
                    var b = new SD();
                    a.Use();
                    b.Use();
                }
            }
            """,
            "RAII0005@7",
            "RAII0005@8",
            "RAII0011@9",
            "RAII0011@10");

        [Fact]
        public Task FieldRuleHandlesGenericAndNestedContainers() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Generic<T> : System.IDisposable
            {
                public SD Value;
                public void Dispose() { }
            }

            ref struct Outer : System.IDisposable
            {
                public void Dispose() { }
                ref struct Inner : System.IDisposable
                {
                    public void Dispose() { }
                    public SD Value;
                }
            }
            """,
            "RAII0014@5",
            "RAII0014@15");

        [Fact]
        public Task ReportsDefaultAssignmentInFinally() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try
                    {
                        d.Use();
                    }
                    finally
                    {
                        d = default;
                    }
                }
            }
            """,
            "RAII0005@7",
            "RAII0011@10",
            "RAII0005@14",
            "RAII0015@14");

        [Fact]
        public Task AutoPropertyIsReportedButExecutablePropertiesAreNot() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public SD Value { get; }
                public SD P => Value;
                public SD this[int i] => Value;
                public void Dispose() { }
            }
            """,
            "RAII0014@5",
            "RAII0011@6",
            "RAII0011@7");

        [Fact]
        public Task ExecutablePropertyAndIndexerBodiesAreAnalyzedAsMethods() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public SD Value
                {
                    get
                    {
                        var d = new SD();
                        return d;
                    }
                }

                public SD this[int i]
                {
                    get
                    {
                        var e = new SD();
                        return e;
                    }
                }

                public void Dispose() { }
            }
            """,
            "RAII0005@9",
            "RAII0011@10",
            "RAII0016@10",
            "RAII0005@18",
            "RAII0011@19",
            "RAII0016@19");

        [Fact]
        public Task ExecutablePropertyAndIndexerAccessAreTreatedAsMethodCalls() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public SD Value => new SD();
                public SD this[int i] => new SD();
                public void Dispose() { }
                void M()
                {
                    Value.Use();
                    this[0].Use();
                }
            }
            """,
            "RAII0009@10",
            "RAII0009@11");

        [Fact]
        public Task GetterAndSetterBodiesAreAnalyzedAsMethods() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public int P
                {
                    get { var d = new SD(); return d.Ok ? 1 : 0; }
                    set { var e = new SD(); }
                }
                public void Dispose() { }
            }
            """,
            "RAII0005@7",
            "RAII0011@7",
            "RAII0005@8");

        [Fact]
        public Task AccessorLevelExpressionBodyIsAnalyzedOnce() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public SD Value { get; }
                public SD P { get => Value; }
                public void Dispose() { }
            }
            """,
            "RAII0014@5",
            "RAII0011@6");

        [Fact]
        public Task UnsafeBlockIsSkippedButSurroundingCodeIsAnalyzed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    unsafe
                    {
                        var d = new SD();
                    }
                    var e = new SD();
                }
            }
            """,
            "RAII0005@11");

        [Fact]
        public Task UnsafeBlockWithTryFinallyIsSkipped() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    unsafe
                    {
                        var d = new SD();
                        try { d.Use(); } finally { d.Dispose(); }
                    }
                }
            }
            """);

        [Fact]
        public Task UnsafeMemberIsSkipped() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                unsafe void M()
                {
                    var d = new SD();
                }
            }
            """);

        [Fact]
        public Task UnsafeLocalFunctionIsSkipped() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }
                void M()
                {
                    unsafe
                    {
                        void F(SD x) { }
                    }
                }
            }
            """);

        [Fact]
        public Task UnsafeLambdaIsSkipped() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            delegate void D(SD x);

            struct C : System.IDisposable
            {
                public void Dispose() { }
                void M()
                {
                    unsafe
                    {
                        D d = (SD x) => { };
                    }
                }
            }
            """);

        [Fact]
        public Task ThisReceiverLevelIsChecked() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            {
                public void Dispose() { }
                readonly void M()
                {
                    this.Use();
                }
                void Use() { }
            }
            """,
            "RAII0008@8");

        [Fact]
        public Task ConstructorBodyIsScanned() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            {
                public Box()
                {
                    var d = new SD();
                }
                public void Dispose() { }
            }
            """,
            "RAII0005@7");
    }
}
