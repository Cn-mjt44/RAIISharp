using Xunit;

namespace RAIISharp.Tests
{
    public sealed class RuleTests
    {
        [Fact]
        public Task ReportsNoneRefInput() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(SD value) { }
            }
            """,
            "RAII0001@5");

        [Fact]
        public Task ReportsMultipleOwnershipOutputs() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(out SD first, out SD second) => throw new System.Exception();
            }
            """,
            "RAII0002@5");

        [Fact]
        public Task ReportsMultipleOutputsForOutAndByValueReturn() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M(out SD first, ref SD second) => throw new System.Exception();
            }
            """,
            "RAII0002@5");

        [Fact]
        public Task ReportsMixedOwnershipOutput() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                ref SD M(out SD first, ref SD second) => throw new System.Exception();
            }
            """,
            "RAII0003@5");

        [Fact]
        public Task ReportsInvalidOwnershipRegion() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try
                    {
                        try { d.Use(); } finally { d.Dispose(); }
                    }
                    finally { d.Dispose(); }
                }
            }
            """,
            "RAII0004@7");

        [Fact]
        public Task ReportsInvalidOwnershipOperation() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                }
            }
            """,
            "RAII0005@7");

        [Fact]
        public Task ReportsInvalidOutPositionForSecondOutput() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(out SD first, out SD second)
                {
                    first = new SD();
                    second = new SD();
                }
            }
            """,
            "RAII0002@5",
            "RAII0006@8");

        [Fact]
        public Task OutParameterAssignmentIsValid() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                static void Create(out SD frame) => frame = new SD();
            }
            """);

        [Fact]
        public Task OutVarDeclarationIsCapturedAsAssignment() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                static void Create(out SD frame) => frame = new SD();

                static void Caller()
                {
                    Create(out var frame);
                    try { frame.Use(); } finally { frame.Dispose(); }
                }
            }
            """);

        [Fact]
        public Task ReportsInvalidOwnershipTarget() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public SD Value; public void Dispose() { }
                void Use() => Value.Dispose();
            }
            """,
            "RAII0014@4",
            "RAII0007@5",
            "RAII0011@5");

        [Fact]
        public Task ReportsOwnershipResultMismatch() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            interface IFactory
            {
                ref SD Get(ref SD x);
            }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(IFactory f)
                {
                    var y = new SD();
                    try
                    {
                        var z = f.Get(ref y);
                        try { z.Use(); } finally { z.Dispose(); }
                    }
                    finally { y.Dispose(); }
                }
            }
            """,
            "RAII0008@15");

        [Fact]
        public Task ReportsReferenceLevelMismatchForByValueArgument() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            interface IFactory
            {
                ref readonly SD Get(ref SD x);
                void Consume(SD value);
            }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(IFactory f)
                {
                    var y = new SD();
                    try
                    {
                        f.Consume(f.Get(ref y));
                    }
                    finally { y.Dispose(); }
                }
            }
            """,
            "RAII0001@6",
            "RAII0008@16");

        [Fact]
        public Task ReportsReferenceLevelMismatchForInstance() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            interface IFactory
            {
                ref readonly SD Get(ref SD x);
            }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(IFactory f)
                {
                    var y = new SD();
                    try
                    {
                        f.Get(ref y).Use();
                    }
                    finally { y.Dispose(); }
                }
            }
            """,
            "RAII0008@15");

        [Fact]
        public Task RefReadOnlyResultPassedToInParameterIsAllowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            interface IFactory
            {
                ref readonly SD Get(ref SD x);
            }

            interface IConsumer
            {
                void Consume(in SD value);
            }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(IFactory f, IConsumer consumer)
                {
                    var y = new SD();
                    try
                    {
                        consumer.Consume(f.Get(ref y));
                    }
                    finally { y.Dispose(); }
                }
            }
            """);

        [Fact]
        public Task ReportsUnassignedOwnershipResult() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD Make() => new SD();

                void M()
                {
                    Make();
                }
            }
            """,
            "RAII0009@9");

        [Fact]
        public Task ReportsInvalidRefAssignmentTarget() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD first, ref SD second)
                {
                    first = ref second;
                }
            }
            """,
            "RAII0010@7");

        [Fact]
        public Task UseAfterDisposeInFinallyIsReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try { d.Use(); }
                    finally { d.Dispose(); d.Use(); }
                }
            }
            """,
            "RAII0011@9");

        [Fact]
        public Task ReportsInvalidRefSource() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try { d.Use(); } finally { d.Dispose(); }
                    d.Use();
                }
            }
            """,
            "RAII0011@9");

        [Fact]
        public Task ReportsMultipleTryEntryPaths() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(bool condition)
                {
                    SD d;
                    if (condition) d = new SD(); else d = new SD();
                    try { d.Use(); } finally { d.Dispose(); }
                }
            }
            """,
            "RAII0005@8",
            "RAII0012@8");

        [Fact]
        public Task ReportsInvalidDispose() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    var e = new SD();
                    try { d.Use(); } finally { d.Dispose(); }
                }
            }
            """,
            "RAII0005@7",
            "RAII0005@8",
            "RAII0011@9",
            "RAII0005@9",
            "RAII0011@9",
            "RAII0013@9");

        [Fact]
        public Task ReportsInvalidOwnershipField() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public SD Value; public void Dispose() { } }
            """,
            "RAII0014@4");

        [Fact]
        public Task ValidReleasingTryHasNoDiagnostics() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    try { d.Use(); } finally { d.Dispose(); }
                }
            }
            """);

        [Fact]
        public Task CodeWithoutTrackedValueHasNoDiagnostics() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M() { var x = 1; System.Console.WriteLine(x); }
            }
            """);

        [Fact]
        public Task UntrackedContainerFieldIsNotReported() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Untracked
            {
                public SD Value;
            }
            """);

        [Fact]
        public Task ReportsDefaultAssignmentToLocal() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var d = new SD();
                    d = default;
                }
            }
            """,
            "RAII0005@7",
            "RAII0005@8",
            "RAII0015@8");

        [Fact]
        public Task ReportsDefaultAssignmentToThis() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Holder : System.IDisposable
            { public SD Value;
                public void Dispose()
                {
                    this = default;
                }
            }
            """,
            "RAII0014@4",
            "RAII0007@7",
            "RAII0015@7");

        [Fact]
        public Task ReportsCopyOfOwnerInsideValidTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var a = new SD();
                    try
                    {
                        var b = a;
                        try { b.Use(); } finally { b.Dispose(); }
                    }
                    finally { a.Dispose(); }
                }
            }
            """,
            "RAII0016@10");

        [Fact]
        public Task ReportsCopyWhenReturningLocal() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            { public void Dispose() { }
                SD Create()
                {
                    var d = new SD();
                    return d;
                }
            }
            """,
            "RAII0005@7",
            "RAII0011@8",
            "RAII0016@8");

        [Fact]
        public Task ReportsCopyWhenReturningLocalFromValidTry() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            { public void Dispose() { }
                SD Create()
                {
                    var d = new SD();
                    try { return d; } finally { d.Dispose(); }
                }
            }
            """,
            "RAII0016@8");

        [Fact]
        public Task ReportsCopyFromRefParameter() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD x)
                {
                    var b = x;
                    try { b.Use(); } finally { b.Dispose(); }
                }
            }
            """,
            "RAII0016@7");

        [Fact]
        public Task RefReturnOfParameterIsNotReportedAsCopy() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            { public void Dispose() { }
                ref readonly SD Identity(in SD d) => ref d;
            }
            """);

        [Fact]
        public Task FreshCreationReturnIsNotReportedAsCopy() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            { public void Dispose() { }
                SD Create() => new SD();
            }
            """);
    }
}
