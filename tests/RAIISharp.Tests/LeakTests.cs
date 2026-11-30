using Xunit;

namespace RAIISharp.Tests
{
    public sealed class LeakTests
    {
        [Fact]
        public Task ReportsLeakWhenOwnerIsNeverDisposed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    d.Use();
                }
            }
            """,
            "RAII0003@7");

        [Fact]
        public Task ReportsNothingWhenOwnerIsDisposed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    d.Dispose();
                }
            }
            """);

        [Fact]
        public Task UsingStatementIsDisposedImplicitly() => Verify.DiagnosticsAsync(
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
        public Task UsingDeclarationIsDisposedImplicitly() => Verify.DiagnosticsAsync(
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
        public Task ReturningAVariableTransfersOwnership() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M()
                {
                    var d = new SD();
                    return d;
                }
            }
            """);

        [Fact]
        public Task DisposableClassesAreNotTracked() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new D();
                    d.Use();
                }
            }
            """);

        [Fact]
        public Task ReportsPossibleLeakWhenDisposedOnSomePathsOnly() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(bool condition)
                {
                    var d = new SD();
                    if (condition)
                    {
                        d.Dispose();
                    }
                }
            }
            """,
            "RAII0004@7");

        [Fact]
        public Task TryFinallyDisposesTheOwner() => Verify.DiagnosticsAsync(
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
                        d.Dispose();
                    }
                }
            }
            """);

        [Fact]
        public Task ReportsLeakOfOwnerDeclaredInNestedBlock() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    {
                        var d = new SD();
                        d.Use();
                    }
                }
            }
            """,
            "RAII0003@8");

        [Fact]
        public Task StoringAnOwnerIntoAFieldThroughAReferenceIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            { public void Dispose() { }
                private SD _field;

                void M()
                {
                    var d = new SD();
                    _field = d;
                }
            }
            """,
            "RAII0012@10");

        [Fact]
        public Task GuardClauseThatThrowsLeaksTheOwner() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(bool condition)
                {
                    var d = new SD();
                    if (condition)
                    {
                        throw new System.InvalidOperationException();
                    }

                    d.Dispose();
                }
            }
            """,
            "RAII0003@7");
    }
}
