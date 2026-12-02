using Xunit;

namespace RAIISharp.Tests
{
    public sealed class MoveTests
    {
        [Fact]
        public Task AssignmentMovesTheSource() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var a = new SD();
                    var b = a;
                    a.Use();
                    b.Dispose();
                }
            }
            """,
            "RAII0001@9");

        [Fact]
        public Task ReportsPossibleUseAfterMoveOnPartiallyMovedPaths() => Verify.DiagnosticsAsync(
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

                    d.Use();
                }
            }
            """,
            "RAII0002@13",
            "RAII0014@13");

        [Fact]
        public Task ReportsDoubleDispose() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    d.Dispose();
                    d.Dispose();
                }
            }
            """,
            "RAII0005@9");

        [Fact]
        public Task StructAssignmentTransfersOwnership() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var a = new SD();
                    var b = a;
                    a.Dispose();
                    b.Dispose();
                }
            }
            """,
            "RAII0001@9");

        [Fact]
        public Task StructCanOnlyBeDisposedOnce() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var s = new SD();
                    s.Dispose();
                    s.Dispose();
                }
            }
            """,
            "RAII0005@9");

        [Fact]
        public Task UsingStatementConsumesTheResource() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    using (d)
                    {
                        d.Use();
                    }

                    d.Use();
                }
            }
            """,
            "RAII0001@13");

        [Fact]
        public Task MoveInsideLoopIsReportedAsPossible() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    for (var i = 0; i < 2; i++)
                    {
                        d.Dispose();
                    }
                }
            }
            """,
            "RAII0004@7",
            "RAII0002@10");

        [Fact]
        public Task ReadingDoesNotMove() => Verify.DiagnosticsAsync(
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
    }
}
