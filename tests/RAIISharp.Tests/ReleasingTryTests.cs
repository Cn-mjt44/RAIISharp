using Xunit;

namespace RAIISharp.Tests
{
    /// <summary>An owner may only be used inside a try whose finally releases it.</summary>
    public sealed class ReleasingTryTests
    {
        [Fact]
        public Task UseInsideAReleasingTryIsAllowed() => Verify.DiagnosticsAsync(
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
        public Task UsingDeclarationIsAllowed() => Verify.DiagnosticsAsync(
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
        public Task UsingStatementIsAllowed() => Verify.DiagnosticsAsync(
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
                }
            }
            """);

        // Disposing without ever using the value cannot skip anything, so it needs no try.
        [Fact]
        public Task DisposingWithoutUsingNeedsNoTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(SD value) => value.Dispose();
            }
            """);

        // A parameter is an owner too: once it is used, the try requirement applies.
        [Fact]
        public Task UsedParameterNeedsAReleasingTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(SD value)
                {
                    value.Use();
                    value.Dispose();
                }
            }
            """,
            "RAII0014@7");

        // Returning the value hands it to the caller, so the method owes no release.
        [Fact]
        public Task ReturnedValueNeedsNoTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M()
                {
                    var value = new SD();
                    value.Use();
                    return value;
                }
            }
            """);

        // Passing the value by value moves it to the callee, which then owes the release.
        [Fact]
        public Task ValuePassedByValueNeedsNoTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var value = new SD();
                    value.Use();
                    Consume(value);
                }

                void Consume(SD argument) => argument.Dispose();
            }
            """);

        // An out parameter exists to hand the value to the caller.
        [Fact]
        public Task OutParameterNeedsNoTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                static void Create(out SD value)
                {
                    value = new SD();
                    value.Use();
                }
            }
            """);

        // A catch does not run on the success path, so it cannot stand in for a finally.
        [Fact]
        public Task CatchIsNotARelease() => Verify.DiagnosticsAsync(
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
                    }

                    d.Dispose();
                }
            }
            """,
            "RAII0014@11");

        // `try/catch/finally` nests the catch inside the protected region; the finally still counts.
        [Fact]
        public Task TryCatchFinallyIsARelease() => Verify.DiagnosticsAsync(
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
                    }
                    finally
                    {
                        d.Dispose();
                    }
                }
            }
            """);

        // A conditional dispose leaves a path that skips the release.
        [Fact]
        public Task ConditionalDisposeInFinallyIsRejected() => Verify.DiagnosticsAsync(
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
                        if (condition)
                        {
                            d.Dispose();
                        }
                    }
                }
            }
            """,
            "RAII0014@10");
    }
}
