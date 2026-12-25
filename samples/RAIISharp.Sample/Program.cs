using System;

namespace RAIISharp.Sample
{
    /// <summary>
    /// A stack-bound value with the disposable pattern. Ref structs with a parameterless Dispose
    /// are the values the ownership model tracks.
    /// </summary>
    internal ref struct Frame
    {
        public int ver;
        private readonly int _id;

        public Frame(int id) => _id = id;

        public void Render() => Console.WriteLine($"frame {_id}");

        public void Dispose() => Console.WriteLine($"dispose {_id}");

        public void Update() => ver++;
    }

    /// <summary>
    /// After a value is acquired, every use has to sit inside the try whose finally releases it, so
    /// that an exception can never skip the release. A tracked ref struct also cannot store an
    /// ownership value in a field (RAII0014).
    /// </summary>
    internal ref struct Canvas
    {
        public Frame Current; // RAII0014

        // A constructor is analyzed like any other body: the by-value input, the member target, and
        // the copy are all rejected.
        public Canvas(Frame current) => Current = current; // RAII0001, RAII0007, RAII0016

        // Reading a tracked field is reported (RAII0011), and disposing one is not a valid
        // ownership target (RAII0007).
        public void Render() => Current.Render(); // RAII0011

        public void Consume() => Current.Dispose(); // RAII0007, RAII0011

        // A member cannot be the target of an ownership assignment.
        public void Reset() => Current = new Frame(0); // RAII0007

        // A member cannot be the target of a Dispose call, even from a readonly member.
        public readonly void Inspect() => Current.Dispose(); // RAII0007, RAII0011

        public void Dispose() => Current.Dispose(); // RAII0007, RAII0011
    }

    /// <summary>
    /// A reference is a borrow, not an owner: whole assignment and ref rebinding to a ref parameter
    /// are rejected.
    /// </summary>
    internal ref struct FrameHolder
    {
        public void Replace(ref Frame frame) => frame = new Frame(1); // RAII0007: ref parameters are not ownership targets

        public void Rebind(ref Frame target, ref Frame replacement) => target = ref replacement; // RAII0010
    }

    /// <summary>
    /// Read-only references: `in` and `ref readonly` parameters, `ref readonly` locals and returns,
    /// readonly members and readonly fields. Reading through them is allowed, but tracked fields
    /// remain invalid reference sources (RAII0011), and an auto-property getter can produce an
    /// ownership result that must be assigned (RAII0009).
    /// </summary>
    internal ref struct FrameInspector
    {
        // public Frame Current;
        public Frame Current{get;} // RAII0014 (auto-property)
        public readonly Frame Pinned; // RAII0014

        Frame this[int i]
        {
            get
            {
                if(i == 0) return Current; // RAII0011
                return Pinned; // RAII0011
            }
        }


        // A constructor is analyzed too: a by-value ownership input is rejected (RAII0001), copying
        // an owner into a member is rejected (RAII0016), and a member is not a valid assignment
        // target (RAII0007).
        public FrameInspector(Frame current, Frame pinned) // RAII0001
        {
            Current = current; // RAII0007, RAII0016
            Pinned = pinned; // RAII0007, RAII0016
        }

        public void Dispose() => Current.Dispose(); // RAII0007, RAII0011

        // An `in` parameter is a read-only reference: it may be read and does not take ownership, so
        // the callee owes no try. The caller keeps owning the value.
        public static void Read(in Frame frame) => frame.Render();

        // `ref readonly` is the same level as `in`.
        public static void ReadRefReadOnly(ref readonly Frame frame) => frame.Render();

        // The caller owns the value, so it is the caller that wraps the reads in the releasing try.
        public static void ReadOwned()
        {
            var frame = new Frame(10);
            try
            {
                Read(in frame);
            }
            finally
            {
                frame.Dispose();
            }
        }

        // Forwarding a read-only reference to another read-only parameter changes no ownership.
        public static void Forward(in Frame frame) => Read(in frame);

        // A read-only ref return may borrow an `in` / `ref readonly` parameter.
        public static ref readonly Frame Identity(in Frame frame) => ref frame;

        // Rejected: an `in` parameter is a reference, not an ownership slot, so disposing it is an
        // invalid ownership target.
        public static void ConsumeReadOnly(in Frame frame) => frame.Dispose(); // RAII0007

        // Rejected at the callee: `Consume` declares a by-value ownership input (RAII0001) and
        // disposes that parameter (RAII0007). The call itself is not separately reported.
        public static void MoveReadOnly(in Frame frame) => Consume(frame);

        private static void Consume(Frame frame) => frame.Dispose(); // RAII0001, RAII0007

        // A readonly alias inside the releasing try is allowed; the analyzer does not track borrow
        // lifetimes beyond the enclosing ownership region.
        public void ReadWhileBorrowed()
        {
            var frame = new Frame(11);
            try
            {
                ref readonly Frame view = ref frame;
                frame.Render();
                view.Render();
            }
            finally
            {
                frame.Dispose();
            }
        }

        // A read-only reference is rebound with `ref`; no ownership changes hands. The parameters are
        // references, not owners, so the method owes no try of its own.
        public static void RebindReadOnly(ref Frame first, ref Frame second)
        {
            ref readonly Frame view = ref first;
            view.Render();
            view = ref second;
            view.Render();
        }

        // Disposing through a ref parameter is rejected: only non-ref locals and out parameters are
        // ownership targets. The parameter is a reference, so this body owes no try of its own.
        public static void DisposeWhileBorrowed(ref Frame frame)
        {
            ref readonly Frame view = ref frame;
            frame.Dispose(); // RAII0007
            view.Render();
        }

        // The auto-property getter produces an unassigned ownership result, and the property read is
        // an invalid reference source.
        public readonly void ReadMember() => Current.Render(); // RAII0009, RAII0011

        // Reading a tracked field is reported as an invalid reference source.
        public void ReadPinned() => Pinned.Render(); // RAII0011

        // Disposing a field is not a valid ownership target.
        public void ConsumePinned() => Pinned.Dispose(); // RAII0007, RAII0011
    }

    /// <summary>
    /// A readonly ref struct whose field is readonly. The field is still an ownership member
    /// (RAII0014), and reading or disposing it does not create a valid owner slot.
    /// </summary>
    internal readonly ref struct ReadOnlyFrame
    {
        public readonly Frame Value; // RAII0014

        public ReadOnlyFrame(Frame value) => Value = value; // RAII0001, RAII0007, RAII0016

        // Reading the field is reported as an invalid reference source.
        public void Render() => Value.Render(); // RAII0011

        // Rejected: a field is not a valid ownership target.
        public void Dispose() => Value.Dispose(); // RAII0007, RAII0011
    }

    /// <summary>
    /// `Dispose` owns the instance it releases. Assigning `default` to a tracked member or to `this`
    /// is still rejected, and neither target is a valid ownership destination (RAII0015/RAII0007).
    /// </summary>
    internal ref struct ResettableFrame
    {
        public Frame Current; // RAII0014

        public void Dispose()
        {
            Current = default; // RAII0007, RAII0015
            this = default; // RAII0007, RAII0015
        }

        // A member is not a valid ownership assignment target.
        public void Reset() => Current = new Frame(18); // RAII0007
    }

    /// <summary>
    /// `out` produces a value instead of consuming one: the callee writes a fresh owner and the caller
    /// receives it, so the callee owes no dispose while the caller becomes the new owner.
    /// </summary>
    internal ref struct FrameFactory
    {
        public Frame Current; // RAII0014

        public void Dispose() => Current.Dispose(); // RAII0007, RAII0011

        // Inside the callee the parameter is an owner slot; the value it writes belongs to the caller.
        public static void Create(out Frame frame) => frame = new Frame(20);

        // `out var` declares a fresh owner at the call site, which then owes the releasing try.
        public static void CreateAndConsume()
        {
            Create(out var frame);
            try
            {
                frame.Render();
            }
            finally
            {
                frame.Dispose();
            }
        }

        public int TestNoneOwnership()
        {
            int x = 1;
            return x;
        }

        // Rejected: no releasing try follows the out acquisition, so the acquisition, read, and
        // dispose are invalid.
        public static void CreateAndMisuse()
        {
            Create(out var frame); // RAII0005
            frame.Render(); // RAII0011
            frame.Dispose(); // RAII0005, RAII0011
        }

        // Rejected: writing an out argument into an existing owner inside its releasing try is an
        // invalid ownership operation.
        public static void CreateOverExistingOwner()
        {
            var frame = new Frame(21);
            try
            {
                Create(out frame); // RAII0005
            }
            finally
            {
                frame.Dispose();
            }
        }

        // A member is not a valid ownership slot, so it cannot receive an out argument.
        public void CreateIntoMember() => Create(out Current); // RAII0007

        // Even in a constructor, the `: this()` ownership result is not assigned to a symbol, and
        // a member is not a valid out target.
        public FrameFactory(int id) : this() => Create(out Current); // RAII0007, RAII0009

        // The usual TryCreate shape: the callee produces, the caller decides what to do with it.
        public static bool TryCreate(int id, out Frame frame)
        {
            frame = new Frame(id);
            return true;
        }

        // Rejected: the `if` sits between the acquisition and the try, so the releasing try is not
        // recognized (RAII0012/RAII0013), and the acquisition/read/dispose are invalid operations
        // (RAII0005/RAII0011).
        public static void TryPattern()
        {
            if (TryCreate(22, out var frame)) // RAII0005, RAII0012
            {
                try
                {
                    frame.Render(); // RAII0011
                }
                finally
                {
                    frame.Dispose(); // RAII0005, RAII0011, RAII0013
                }
            }
        }
    }

    /// <summary>Every violation below lives in a method body, so every one is analyzed.</summary>
    internal ref struct Demos
    {
        public void DoubleDispose()
        {
            var frame = new Frame(1); // RAII0005: no releasing try follows
            frame.Dispose(); // RAII0005, RAII0011
            frame.Dispose(); // RAII0005, RAII0011
        }

        // Without a releasing try that follows the acquisition, the acquisition, read, and dispose
        // are all invalid.
        public void UseOutsideTry()
        {
            var frame = new Frame(2); // RAII0005
            frame.Render(); // RAII0011
            frame.Dispose(); // RAII0005, RAII0011
        }

        // Not reported: the releasing try is still recognized structurally even though the goto
        // leaves it; the analyzer does not track control-flow paths.
        public void GotoOutOfTheTry(bool condition)
        {
            var frame = new Frame(25);
            try
            {
                if (condition)
                {
                    goto done; // no diagnostic: the try/finally shape is still valid
                }

                frame.Render();
            }
            finally
            {
                frame.Dispose();
            }

        done:
            Console.WriteLine();
        }

        // The callee declares a by-value ownership input, which is rejected there (RAII0001). The
        // caller still releases its own value in finally; this call is not separately reported.
        public void CopyToAnotherMethod()
        {
            var frame = new Frame(26);
            try
            {
                Consume(frame);
            }
            finally
            {
                frame.Dispose();
            }
        }

        public void UseAfterMove()
        {
            var first = new Frame(3);
            try
            {
                var second = first; // RAII0005, RAII0016: owners cannot be copied into a new slot
                first.Render(); // no diagnostic: the analyzer does not track the copy as a move
                second.Dispose(); // RAII0005, RAII0011: `second` is not a recognized acquisition
            }
            finally
            {
                first.Dispose();
            }
        }

        // The callee's by-value input is rejected at its declaration (RAII0001). Here the acquisition
        // and the reads are outside a releasing try (RAII0005/RAII0011).
        public void PassByValue()
        {
            var frame = new Frame(4); // RAII0005
            Consume(frame); // RAII0011
            frame.Render(); // RAII0011
        }

        private void Consume(Frame frame) => frame.Dispose(); // RAII0001, RAII0007

        public void BorrowConflict(ref Frame frame)
        {
            ref var reference = ref frame;
            frame.Dispose(); // RAII0007: a ref parameter is not an ownership slot
            reference.Render();
        }

        public void CopyOutOfMember()
        {
            var canvas = new Canvas(new Frame(6)); // RAII0009: ownership result is not assigned
            try
            {
                var copy = canvas.Current; // RAII0005, RAII0011: not a recognized acquisition
                copy.Dispose(); // RAII0005, RAII0011
            }
            finally
            {
                canvas.Dispose();
            }
        }

        public void WholeAssignmentThroughAReference(ref Frame frame)
        {
            ref var reference = ref frame;
            reference = new Frame(8); // RAII0007: ref locals are not ownership targets
        }

        // Unsafe methods are skipped, so the invalid ownership shape below is not reported.
        public unsafe void UnsafeMethodIsSkipped()
        {
            var frame = new Frame(30);
            frame.Render();
            frame.Dispose();
            int* buffer = stackalloc int[1];
            *buffer = 0;
        }

        // Unsafe blocks are skipped, while the surrounding safe code is still analyzed.
        public void UnsafeBlockIsSkipped()
        {
            var frame = new Frame(31);
            try
            {
                frame.Render();
                unsafe
                {
                    var inner = new Frame(32);
                    inner.Render();
                    inner.Dispose();
                    int* buffer = stackalloc int[1];
                    *buffer = 0;
                }
            }
            finally
            {
                frame.Dispose();
            }
        }

        // Unsafe local functions are skipped as well.
        public void UnsafeLocalFunctionIsSkipped()
        {
            unsafe void Inner()
            {
                var frame = new Frame(33);
                frame.Render();
                frame.Dispose();
                int* buffer = stackalloc int[1];
                *buffer = 0;
            }

            Inner();
        }
    }

    /// <summary>
    /// An unsafe type is skipped entirely: its members are not analyzed, including fields that
    /// would otherwise be reported as RAII0014.
    /// </summary>
    internal unsafe ref struct UnsafeFrame
    {
        public Frame Current;

        public void Dispose() => Current.Dispose();

        public void Reset() => Current = new Frame(34);
    }

    /// <summary>
    /// Every method body is analyzed, including this entry point. The calls and constructions below
    /// also produce diagnostics where their ownership shape is invalid.
    /// </summary>
    internal static class Program
    {
        private static void Main()
        {
            var canvas = new Canvas(new Frame(9)); // RAII0009
            try
            {
                canvas.Render();
            }
            finally
            {
                canvas.Dispose();
            }

            var resetting = new ResettableFrame { Current = new Frame(19) }; // RAII0007, RAII0009
            try
            {
                resetting.Reset();
            }
            finally
            {
                resetting.Dispose();
            }

            var inspector = new FrameInspector(new Frame(10), new Frame(11)); // RAII0009
            try
            {
                inspector.ReadWhileBorrowed();
                inspector.ReadMember();
                inspector.ReadPinned();
            }
            finally
            {
                inspector.Dispose();
            }

            var left = new Frame(23);
            try
            {
                var right = new Frame(24);
                try
                {
                    FrameInspector.RebindReadOnly(ref left, ref right);
                }
                finally
                {
                    right.Dispose();
                }
            }
            finally
            {
                left.Dispose();
            }

            var inspected = new Frame(12);
            try
            {
                FrameInspector.Read(in inspected);
                FrameInspector.ReadRefReadOnly(in inspected);
                FrameInspector.Forward(in inspected);
                FrameInspector.Identity(in inspected).Render(); // RAII0008
            }
            finally
            {
                inspected.Dispose();
                inspected.Render(); // RAII0011
            }

            FrameInspector.ReadOwned();

            using (var readOnly = new ReadOnlyFrame(new Frame(16))) // RAII0009
            {
                readOnly.Render();
            }

            FrameFactory.CreateAndConsume();
            FrameFactory.TryPattern();

            var factory = new FrameFactory(17);
            try
            {
                factory.CreateIntoMember();
            }
            finally
            {
                factory.Dispose();
            }

            Console.WriteLine("done");
        }
    }
}
