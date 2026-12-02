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
                void M(ref SD d)
                {
                    ref SD r = ref d;
                    d.Dispose();
                    r.Use();
                }
            }
            """,
            "RAII0007@8");

        [Fact]
        public Task ReadOnlyBorrowAllowsReadsAndEndsAtLastUse() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD d)
                {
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
                void M(ref SD d)
                {
                    ref SD first = ref d;
                    ref SD second = ref d;
                    first.Use();
                    second.Use();
                    d.Dispose();
                }
            }
            """,
            "RAII0007@8");

        [Fact]
        public Task DisposingThroughAMutableReferenceConsumesTheOwner() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD d)
                {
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
                void M(in SD d)
                {
                    ref readonly SD r = ref d;
                    r.Dispose();
                }
            }
            """,
            "RAII0008@8");

        // A reference stored into a member escapes: the member outlives the borrow.
        [Fact]
        public Task ReferenceStoredIntoAMemberEscapes() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box
            {
                public SD Value;
                public SD Other;

                public void Dispose()
                {
                    ref SD alias = ref Other;
                    Value = alias;
                    alias.Dispose();
                }
            }
            """,
            "RAII0006@11");

        // A ref field of a tracked value would be RAII0013, but C# already rejects that declaration
        // (CS9050), so only the allowed case can be compiled and asserted.
        [Fact]
        public Task RefFieldOfAnUntrackedValueIsAllowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Holder
            {
                private ref int _value;

                public Holder(ref int value) => _value = ref value;

                public int Read() => _value;
            }
            """);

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
            "RAII0014@11");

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
                        try
                        {
                            argument.Use();
                        }
                        finally
                        {
                            argument.Dispose();
                        }
                    }
                }
            }
            """);
    }
}
