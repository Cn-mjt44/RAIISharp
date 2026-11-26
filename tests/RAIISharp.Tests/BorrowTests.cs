using Xunit;

namespace RAIISharp.Tests
{
    public sealed class BorrowTests
    {
        [Fact]
        public Task OwnerCannotBeDisposedWhileBorrowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    ref SD r = ref d;
                    d.Dispose();
                    r.Use();
                }
            }
            """,
            "RAII0007@9");

        [Fact]
        public Task ReadOnlyBorrowAllowsReadsAndEndsAtLastUse() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    ref readonly SD r = ref d;
                    d.Use();
                    r.Use();
                    d.Dispose();
                }
            }
            """);

        [Fact]
        public Task SecondBorrowOfTheSameOwnerIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    ref SD first = ref d;
                    ref SD second = ref d;
                    first.Use();
                    second.Use();
                    d.Dispose();
                }
            }
            """,
            "RAII0007@9");

        [Fact]
        public Task DisposingThroughAMutableReferenceConsumesTheOwner() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    ref SD r = ref d;
                    r.Dispose();
                }
            }
            """);

        [Fact]
        public Task DisposingThroughAReadOnlyReferenceIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    ref readonly SD r = ref d;
                    r.Dispose();
                }
            }
            """,
            "RAII0008@9");

        [Fact]
        public Task ClosureCaptureIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;
            using System;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    Action capture = () => d.Use();
                    capture();
                    d.Dispose();
                }
            }
            """,
            "RAII0006@9");

        [Fact]
        public Task LocalsDeclaredInsideAClosureAreTracked() => Verify.DiagnosticsAsync(
            """
            using Helpers;
            using System;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    Action act = () =>
                    {
                        var d = new SD();
                        d.Use();
                    };
                    act();
                }
            }
            """,
            "RAII0003@10");

        // A parameter of a nested function belongs to that function, so disposing it is not a capture
        // of an owned value of the method around it.
        [Fact]
        public Task NestedFunctionParameterIsNotACapture() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(SD value)
                {
                    Consume(value);

                    void Consume(SD argument)
                    {
                        argument.Use();
                        argument.Dispose();
                    }
                }
            }
            """);
    }
}
