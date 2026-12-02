using Xunit;

namespace RAIISharp.Tests
{
    public sealed class ControlFlowTests
    {
        [Fact]
        public Task FinallyRunsWhenTheTryBlockReturns() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(bool condition)
                {
                    var d = new SD();
                    try
                    {
                        if (condition)
                        {
                            return;
                        }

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
        public Task UsingDeclarationRunsOnReturn() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M()
                {
                    using var d = new SD();
                    d.Use();
                    return new SD();
                }
            }
            """);

        [Fact]
        public Task EmptyFinallyDoesNotReleaseTheOwner() => Verify.DiagnosticsAsync(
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
                    }
                }
            }
            """,
            "RAII0014@10");

        [Fact]
        public Task ThrowingInsideFinallyDoesNotLoop() => Verify.DiagnosticsAsync(
            """
            using Helpers;
            using System;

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
                        throw new Exception();
                    }
                }
            }
            """);

        [Fact]
        public Task SwitchBranchesAreJoined() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(int value)
                {
                    var d = new SD();
                    switch (value)
                    {
                        case 0:
                            d.Dispose();
                            break;
                    }

                    d.Use();
                }
            }
            """,
            "RAII0002@15",
            "RAII0014@15");

        [Fact]
        public Task DisposeInCatchIsPossibleDoubleDispose() => Verify.DiagnosticsAsync(
            """
            using Helpers;
            using System;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try
                    {
                        d.Use();
                    }
                    catch (Exception)
                    {
                        d.Dispose();
                    }

                    d.Dispose();
                }
            }
            """,
            "RAII0014@11",
            "RAII0002@18");

        // A filtered handler has no predecessor in the graph either: it starts from the state the
        // `try` was entered with, so a dispose in the handler is visible after the statement.
        [Fact]
        public Task CatchFilterStartsFromTheTryEntryState() => Verify.DiagnosticsAsync(
            """
            using Helpers;
            using System;

            struct C : System.IDisposable
            {
                public void Dispose() { }

                void M()
                {
                    var d = new SD();
                    try
                    {
                        d.Use();
                    }
                    catch (Exception) when (d.Ok)
                    {
                        d.Dispose();
                    }

                    d.Dispose();
                }
            }
            """,
            "RAII0014@13",
            "RAII0014@15",
            "RAII0002@20");

        // A `lock` is a synthesized try/finally whose finally releases the monitor, not the owner, so
        // the body is still outside a releasing try. Leaving it must not be mistaken for a leak either.
        [Fact]
        public Task LockIsNotAReleasingTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }
                private static readonly object s_gate = new object();

                void M()
                {
                    var d = new SD();
                    lock (s_gate)
                    {
                        d.Use();
                    }

                    d.Dispose();
                }
            }
            """,
            "RAII0014@13");

        // The `using` inside the finally region owes its own dispose, and that region runs when the
        // outer one does.
        [Fact]
        public Task UsingDeclarationInsideFinallyIsDisposed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }

                void M()
                {
                    var d = new SD();
                    try
                    {
                        d.Use();
                    }
                    finally
                    {
                        using var cleanup = new SD();
                        cleanup.Use();
                    }

                    d.Dispose();
                }
            }
            """,
            "RAII0014@12");

        [Fact]
        public Task NestedFinallyDisposesBothOwners() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }

                void M()
                {
                    var outer = new SD();
                    try
                    {
                        var inner = new SD();
                        try
                        {
                            inner.Use();
                        }
                        finally
                        {
                            inner.Dispose();
                        }

                        outer.Use();
                    }
                    finally
                    {
                        outer.Dispose();
                    }
                }
            }
            """);

        // Every branch leaves the value disposed, so the merge point knows it was consumed.
        [Fact]
        public Task SwitchThatDisposesOnEveryBranchIsNotALeak() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }

                void M(int value)
                {
                    var d = new SD();
                    switch (value)
                    {
                        case 0:
                            d.Dispose();
                            break;
                        default:
                            d.Dispose();
                            break;
                    }
                }
            }
            """);

        // The loop is iterated to a fixpoint, so a value created and consumed inside the body is not
        // reported as a use after move on the next pass.
        [Fact]
        public Task LoopThatReacquiresTheOwnerIsQuiet() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }

                void M()
                {
                    for (var i = 0; i < 2; i++)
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
            }
            """);

        // `goto` jumps out of the middle of the block, so the two paths disagree afterwards and the
        // merge point only knows that the value may have been disposed.
        [Fact]
        public Task GotoSkipsTheDisposeAndReportsPossibleMisuse() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            {
                public void Dispose() { }

                void M(bool condition)
                {
                    var d = new SD();
                    if (condition)
                    {
                        goto done;
                    }

                    d.Dispose();
            done:
                    d.Use();
                }
            }
            """,
            "RAII0002@17",
            "RAII0014@17");
    }
}
