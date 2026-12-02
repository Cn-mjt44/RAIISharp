using Xunit;

namespace RAIISharp.Tests
{
    /// <summary>One test per design principle of the ownership model.</summary>
    public sealed class DesignPrincipleTests
    {
        // Principle 1: three levels, owner > reference > read-only reference.
        [Fact]
        public Task Principle1_LevelsDowngradeFromOwnerToReferenceToReadOnly() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var value = new SD();
                    try
                    {
                        ref SD reference = ref value;
                        ref readonly SD readOnly = ref reference;
                        readOnly.Use();
                    }
                    finally
                    {
                        value.Dispose();
                    }
                }
            }
            """);

        // Principle 2: an owner may be used at any lower level.
        [Fact]
        public Task Principle2_OwnerIsAcceptedWhereAReferenceIsExpected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void Mut(ref SD value) => value.Dispose();

                void Read(in SD value) => value.Use();

                void M()
                {
                    var value = new SD();
                    try
                    {
                        Mut(ref value);
                        Read(in value);
                    }
                    finally
                    {
                        value.Dispose();
                    }
                }
            }
            """);

        // Principle 3: a ref return must borrow a reference input, and its scope must outlive the call.
        [Fact]
        public Task Principle3_RefReturnFromAReferenceParameterIsAllowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                ref SD Identity(ref SD value) => ref value;
            }
            """);

        [Fact]
        public Task Principle3_ReadOnlyRefReturnFromAReadOnlyParameterIsAllowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                ref readonly SD Identity(in SD value) => ref value;
            }
            """);

        [Fact]
        public Task Principle3_RefReturnFromAReferenceParameterMemberIsAllowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box
            { public SD Value; }

            struct C : System.IDisposable
            { public void Dispose() { }
                ref SD Borrow(ref Box box) => ref box.Value;
            }
            """);

        // Principle 4: an owner must be used inside the try whose finally releases it, unless it is moved.
        [Fact]
        public Task Principle4_OwnerUsedWithoutAReleasingTryIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var value = new SD();
                    value.Use();
                }
            }
            """,
            "RAII0014@8");

        [Fact]
        public Task Principle4_MovedOwnerDoesNotNeedADispose() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                SD M()
                {
                    var value = new SD();
                    return value;
                }
            }
            """);

        // Principle 5: a reference cannot be assigned as a whole, only rebound with ref.
        [Fact]
        public Task Principle5_WholeAssignmentThroughAReferenceIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD value)
                {
                    value = new SD();
                }
            }
            """,
            "RAII0012@7");

        [Fact]
        public Task Principle5_WholeAssignmentThroughAReferenceLocalIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD value)
                {
                    ref SD alias = ref value;
                    alias = new SD();
                }
            }
            """,
            "RAII0012@8");

        [Fact]
        public Task Principle5_WholeAssignmentToThisIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    this = default;
                }
            }
            """,
            "RAII0012@7");

        [Fact]
        public Task Principle5_RefRebindingIsAllowed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var first = new SD();
                    var second = new SD();
                    try
                    {
                        ref SD current = ref first;
                        current = ref second;
                        current.Use();
                    }
                    finally
                    {
                        first.Dispose();
                        second.Dispose();
                    }
                }
            }
            """);

        [Fact]
        public Task Principle5_DisposableMemberOfAReferenceIsRejected() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box
            { public SD Value; }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(Box box)
                {
                    ref Box alias = ref box;
                    alias.Value = new SD();
                }
            }
            """,
            "RAII0012@11");

        [Fact]
        public Task Principle5_OwnershipFreeMemberOfAReferenceIsAllowed() => Verify.DiagnosticsAsync(
            """
            struct Plain
            { public int Count; }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(Plain plain)
                {
                    ref Plain alias = ref plain;
                    alias.Count = 1;
                }
            }
            """);

        // Principle 6: assigning a whole value is a copy, so only unsafe code may do it through a reference.
        [Fact]
        public Task Principle5_ObjectInitializerWritesIntoTheFreshOwner() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public void Dispose() { }
                public SD Value;
            }

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var box = new Box { Value = new SD() };
                    box.Dispose();
                }
            }
            """);

        [Fact]
        public Task Principle6_WholeAssignmentIsAllowedInUnsafeCode() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M(ref SD value)
                {
                    unsafe
                    {
                        value = new SD();
                    }
                }
            }
            """);

        [Fact]
        public Task Principle6_UnsafeMethodIsExempt() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                unsafe void M()
                {
                    var value = new SD();
                    value.Use();
                }
            }
            """);

        [Fact]
        public Task Principle6_UnsafeBlockIsExempt() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    unsafe
                    {
                        var value = new SD();
                        value.Use();
                    }
                }
            }
            """);

        [Fact]
        public Task Principle6_SafeCodeAroundUnsafeBlockIsStillChecked() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void M()
                {
                    var value = new SD();
                    unsafe
                    {
                        value.Use();
                    }
                }
            }
            """,
            "RAII0003@7");

        // Principle 7: this is an input parameter seen as a reference, or a read-only reference when readonly.
        [Fact]
        public Task Principle7_ThisIsAReferenceByDefault() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public void Dispose() { }
                public SD Value;

                public void Consume() => Value.Dispose();
            }
            """);

        [Fact]
        public Task Principle7_ReadOnlyMemberSeesAReadOnlyReference() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public void Dispose() { }
                public SD Value;

                public readonly void Consume() => Value.Dispose();
            }
            """,
            "RAII0008@7");

        [Fact]
        public Task Principle7_DisposeOwnsThis() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Buffer : System.IDisposable
            {
                private SD _value;

                // Dispose owns the instance it releases: it may drop the whole member and itself.
                public void Dispose()
                {
                    _value = default;
                    this = default;
                }

                // Any other member only sees a reference.
                public void Reset() => _value = new SD();
            }
            """,
            "RAII0012@15");

        [Fact]
        public Task Principle7_ReadOnlyDisposeStillReleasesAMutableMember() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Buffer : System.IDisposable
            {
                private SD _value;

                public readonly void Dispose() => _value.Dispose();

                public readonly void Consume() => _value.Dispose();
            }
            """,
            "RAII0008@9");

        [Fact]
        public Task Principle7_AReadOnlyFieldStaysReadOnlyEvenInDispose() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            readonly ref struct Buffer : System.IDisposable
            {
                public readonly SD Value;

                public Buffer(SD value) => Value = value;

                // A readonly field is a read-only reference, so releasing it would release a copy.
                public void Dispose() => Value.Dispose();
            }
            """,
            "RAII0008@10");

        [Fact]
        public Task Principle7_ConstructorOwnsTheInstance() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public void Dispose() { }
                public SD Value;

                public Box(SD value)
                {
                    Value = value;
                }
            }
            """);

        [Fact]
        public Task Principle7_SetterCannotTakeOwnershipOfADisposableMember() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public void Dispose() { }
                private SD _value;

                public SD Value
                {
                    set => _value = value;
                }
            }
            """,
            "RAII0012@9");

        // Principle 8: a member is reachable only at or below the level of the symbol naming it.
        [Fact]
        public Task Principle8_ReadOnlyMemberIsClampedToAReadOnlyReference() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Box : System.IDisposable
            { public void Dispose() { }
                public readonly SD ReadOnlyValue;

                public void Consume() => ReadOnlyValue.Dispose();
            }
            """,
            "RAII0008@7");

        // Principle 9: every method body is analyzed, wherever it is declared.
        [Fact]
        public Task Principle9_EveryMethodBodyIsAnalyzed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            class Consumer
            {
                public void Leak()
                {
                    var value = new SD();
                    value.Use();
                }
            }

            struct PlainStruct
            {
                public static void Leak()
                {
                    var value = new SD();
                    value.Use();
                }
            }
            """,
            "RAII0014@8",
            "RAII0014@17");

        [Fact]
        public Task Principle9_InterfaceStaticMemberIsAnalyzed() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            interface IFlow
            {
                static void M()
                {
                    var value = new SD();
                    value.Use();
                }
            }
            """,
            "RAII0014@8");

        [Fact]
        public Task Principle9_BorrowsAreCheckedInAClassMethod() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            class Consumer
            {
                public void Conflict(ref SD value)
                {
                    ref SD alias = ref value;
                    value.Dispose();
                    alias.Use();
                }
            }
            """,
            "RAII0007@8");

        [Fact]
        public Task Principle9_ARefStructCannotCopyAMemberOut() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Canvas
            {
                private SD _value;

                public Canvas(SD value) => _value = value;

                public void Consume() => _value.Dispose();

                public SD Steal() => _value;
            }
            """,
            "RAII0010@11");

        [Fact]
        public Task Principle9_ARefStructThisIsAReference() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            ref struct Plain
            {
                public SD Value;

                public void Replace() => Value = new SD();
            }
            """,
            "RAII0012@7");

        // Principle 9: only ref structs that expose Dispose take part.
        [Fact]
        public Task Principle9_OnlyDisposableRefStructsAreTracked() => Verify.DiagnosticsAsync(
            """
            using Helpers;

            struct C : System.IDisposable
            { public void Dispose() { }
                void ClassesAreIgnored()
                {
                    var created = new D();
                    created.Use();
                }

                void PlainStructsAreIgnored()
                {
                    var created = new PlainDisposable();
                    created.Use();
                }

                void RefStructsWithoutDisposeAreIgnored()
                {
                    var created = new Untracked();
                    created.Use();
                }

                void AsyncOnlyRefStructsAreIgnored()
                {
                    var created = new AD();
                    created.Use();
                }

                void RefStructsWithDisposeAreTracked()
                {
                    var created = new SD();
                    created.Use();
                }
            }
            """,
            "RAII0014@32");

        // The pattern is the contract; a ref struct may implement IDisposable explicitly since C# 13.
        [Fact]
        public Task Principle9_ExplicitInterfaceDisposeIsTracked() => Verify.DiagnosticsAsync(
            """
            ref struct Frame : System.IDisposable
            {
                void System.IDisposable.Dispose() { }

                public void Use() { }
            }

            struct C
            {
                void M()
                {
                    var frame = new Frame();
                    frame.Use();
                }
            }
            """,
            "RAII0014@13");

        // The classic dispose pattern takes a bool, so it is not the parameterless method `using` binds to.
        [Fact]
        public Task Principle9_DisposeWithParametersIsNotTheDisposablePattern() => Verify.DiagnosticsAsync(
            """
            ref struct Pattern
            {
                public void Dispose(bool disposing) { }

                public void Use() { }
            }

            struct C
            {
                void M()
                {
                    var value = new Pattern();
                    value.Use();
                }
            }
            """);
    }
}
