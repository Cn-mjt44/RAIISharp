using Xunit;

namespace RAIISharp.Tests
{
    public sealed class TransferTests
    {
        [Fact]
        public Task ByValueParameterTakesOwnershipAndMustBeConsumed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Take(SD value)
                {
                }
            }
            """,
            "RAII0003@5");

        [Fact]
        public Task PassingToAByValueParameterMovesTheArgument() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Take(SD value)
                {
                    value.Dispose();
                }

                void Call()
                {
                    var d = new SD();
                    Take(d);
                    d.Use();
                }
            }
            """,
            "RAII0001@14");

        [Fact]
        public Task RefParameterMayWriteAndDisposeButNotTransfer() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Reset(ref SD value)
                {
                    value = default;
                    value.Dispose();
                }

                SD Steal(ref SD value)
                {
                    return value;
                }
            }
            """,
            "RAII0012@7",
            "RAII0008@13");

        [Fact]
        public Task RefReadOnlyParameterIsAReadOnlyReference() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Inspect(ref readonly SD value)
                {
                    value.Use();
                    value.Dispose();
                }
            }
            """,
            "RAII0008@8");

        [Fact]
        public Task InParameterIsAReadOnlyReference() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Inspect(in SD value)
                {
                    value.Use();
                }
            }
            """);

        [Fact]
        public Task RefReadOnlyArgumentKeepsOwnershipAtTheCallSite() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Inspect(ref readonly SD value) => value.Use();

                void Call()
                {
                    var value = new SD();
                    try
                    {
                        Inspect(in value);
                        Inspect(ref value);
                    }
                    finally
                    {
                        value.Dispose();
                    }
                }
            }
            """);

        [Fact]
        public Task OutArgumentOverwritesThePreviousOwner() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Create(out SD value)
                {
                    value = new SD();
                }

                void Call()
                {
                    var d = new SD();
                    Create(out d);
                    d.Dispose();
                }
            }
            """,
            "RAII0009@13");

        [Fact]
        public Task OutVariableBecomesTheNewOwner() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Create(out SD value)
                {
                    value = new SD();
                }

                void Call()
                {
                    Create(out var d);
                    d.Dispose();
                }
            }
            """);

        [Fact]
        public Task OutVariableThatIsNotDisposedLeaks() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Create(out SD value)
                {
                    value = new SD();
                }

                void Call()
                {
                    Create(out var d);
                }
            }
            """,
            "RAII0003@12");

        [Fact]
        public Task ReturningAnOwnedParameterTransfersIt() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD Move(SD value)
                {
                    return value;
                }
            }
            """);
    }
}
