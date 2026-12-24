using System;

namespace RAIISharp.Sample
{
    /// <summary>
    /// A stack-bound value with the disposable pattern. It is both the only kind of value the model
    /// tracks and the only kind of type whose members the analyzer inspects for ownership.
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
    /// that an exception can never skip the release. `using` is the shortest way to write that: the
    /// compiler lowers it to exactly such a try/finally.
    /// </summary>
    internal ref struct Canvas
    {
        public Frame Current;

        // Owner `this`: a constructor may take a whole tracked value into a member.
        public Canvas(Frame current) => Current = current;

        // Reference `this`: reading and disposing a member is allowed.
        public void Render() => Current.Render();

        public void Consume() => Current.Dispose();

        // Reference `this` cannot take a whole tracked value.
        public void Reset() => Current = new Frame(0); // RAII0012

        // Read-only `this` can do neither.
        public readonly void Inspect() => Current.Dispose(); // RAII0008

        public void Dispose() => Current.Dispose();
    }

    /// <summary>A reference is never assigned as a whole; it is only rebound with `ref`.</summary>
    internal ref struct FrameHolder
    {
        public void Replace(ref Frame frame) => frame = new Frame(1); // RAII0012

        public void Rebind(ref Frame target, ref Frame replacement) => target = ref replacement;
    }

    /// <summary>
    /// Read-only references: `in` and `ref readonly` parameters, `ref readonly` locals and returns,
    /// readonly members and readonly fields. A read-only reference may read and be read through, but
    /// it can never write, dispose, move or take a whole value.
    /// </summary>
    internal ref struct FrameInspector
    {
        // public Frame Current;
        public Frame Current{get;}
        public readonly Frame Pinned;

        Frame this[int i]
        {
            get
            {
                if(i == 0) return Current;
                return Pinned;
            }
        }


        // The constructor owns `this`, so it may store into a writable and a readonly field.
        public FrameInspector(Frame current, Frame pinned)
        {
            Current = current;
            Pinned = pinned;
        }

        public void Dispose() => Current.Dispose();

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

        // Rejected: a read-only reference does not own the value, so it cannot consume it.
        public static void ConsumeReadOnly(in Frame frame) => frame.Dispose(); // RAII0008

        // Rejected: moving it into a by-value parameter is a transfer as well.
        public static void MoveReadOnly(in Frame frame) => Consume(frame); // RAII0008

        private static void Consume(Frame frame) => frame.Dispose();

        // A read-only borrow still allows reading the owner, and it ends at the alias's last use.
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

        // Disposing is a write, so the owner cannot be disposed while a read-only borrow is live.
        // The parameter is a reference, so this body owes no try of its own.
        public static void DisposeWhileBorrowed(ref Frame frame)
        {
            ref readonly Frame view = ref frame;
            frame.Dispose(); // RAII0007
            view.Render();
        }

        // A readonly member sees `this` as a read-only reference and may still read.
        public readonly void ReadMember() => Current.Render();

        // A readonly field is a read-only reference: reading it is allowed ...
        public void ReadPinned() => Pinned.Render();

        // ... but no member can dispose it, so the only owner of a resource must not live there.
        public void ConsumePinned() => Pinned.Dispose(); // RAII0008
    }

    /// <summary>
    /// A readonly ref struct sees `this` as a read-only reference in every member, and all of its
    /// fields are readonly as well, so they stay read-only references even inside `Dispose`.
    /// </summary>
    internal readonly ref struct ReadOnlyFrame
    {
        public readonly Frame Value;

        public ReadOnlyFrame(Frame value) => Value = value;

        // Reading is allowed.
        public void Render() => Value.Render();

        // Rejected: releasing a readonly field would release a defensive copy.
        public void Dispose() => Value.Dispose(); // RAII0008
    }

    /// <summary>
    /// `Dispose` owns the instance it releases, so it may drop a whole member or the instance itself.
    /// Any other member only sees `this` as a reference.
    /// </summary>
    internal ref struct ResettableFrame
    {
        public Frame Current;

        public void Dispose()
        {
            Current = default;
            this = default;
        }

        // A whole tracked value still needs the owner level.
        public void Reset() => Current = new Frame(18); // RAII0012
    }

    /// <summary>
    /// `out` produces a value instead of consuming one: the callee writes a fresh owner and the caller
    /// receives it, so the callee owes no dispose while the caller becomes the new owner.
    /// </summary>
    internal ref struct FrameFactory
    {
        public Frame Current;

        public void Dispose() => Current.Dispose();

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

        // Rejected: the value produced by `out` is read outside the try that releases it.
        public static void CreateAndMisuse()
        {
            Create(out var frame); // RAII0014: no try follows the acquisition
            frame.Render();
            frame.Dispose();
        }

        // Rejected: the callee drops the value the slot still held, without disposing it first.
        // The `out` write also lands inside the try that was meant to release it (RAII0014).
        public static void CreateOverExistingOwner()
        {
            var frame = new Frame(21);
            try
            {
                Create(out frame); // RAII0009, RAII0014
            }
            finally
            {
                frame.Dispose();
            }
        }

        // `out` needs an owner slot, so a member reached through `this` cannot receive it.
        public void CreateIntoMember() => Create(out Current); // RAII0008

        // A constructor owns the instance it builds, so the same write is allowed there.
        public FrameFactory(int id) : this() => Create(out Current);

        // The usual TryCreate shape: the callee produces, the caller decides what to do with it.
        public static bool TryCreate(int id, out Frame frame)
        {
            frame = new Frame(id);
            return true;
        }

        // Rejected: the `if` sits between the acquisition and the try, so an exception while the
        // condition is evaluated would skip the release. Declare the value first, then wrap it.
        public static void TryPattern()
        {
            if (TryCreate(22, out var frame)) // RAII0014
            {
                try
                {
                    frame.Render();
                }
                finally
                {
                    frame.Dispose();
                }
            }
        }
    }

    /// <summary>Every violation below lives in a method body, so every one is analyzed.</summary>
    internal ref struct Demos
    {
        public void DoubleDispose()
        {
            var frame = new Frame(1);
            frame.Dispose();
            frame.Dispose(); // RAII0005: disposed more than once
        }

        // The rule this repository adds: the try has to follow the acquisition directly.
        public void UseOutsideTry()
        {
            var frame = new Frame(2); // RAII0014: no try follows the acquisition
            frame.Render();
            frame.Dispose();
        }

        // The try may not be left with `goto`: the code after the label is no longer protected.
        public void GotoOutOfTheTry(bool condition)
        {
            var frame = new Frame(25);
            try
            {
                if (condition)
                {
                    goto done; // RAII0014: leaves the try that releases `frame`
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

        // A by-value argument is a copy: the callee owns the copy, the caller keeps its own value and
        // still releases it in its finally. Nothing is moved, so `Consume` below owes nothing extra.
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
                var second = first; // ownership moves to 'second'
                first.Render(); // RAII0001: already moved
                second.Dispose();
            }
            finally
            {
                first.Dispose();
            }
        }

        // A by-value argument is a copy, so nothing is moved; the caller still owes the release, which
        // means the read has to happen inside the try that releases it.
        public void PassByValue()
        {
            var frame = new Frame(4); // RAII0014: no try follows the acquisition
            Consume(frame);
            frame.Render();
        }

        private void Consume(Frame frame) => frame.Dispose();

        public void BorrowConflict(ref Frame frame)
        {
            ref var reference = ref frame;
            frame.Dispose(); // RAII0007: owned value is borrowed
            reference.Render();
        }

        public void CopyOutOfMember()
        {
            var canvas = new Canvas(new Frame(6));
            try
            {
                var copy = canvas.Current; // RAII0010: owning value copied out of a member
                copy.Dispose();
            }
            finally
            {
                canvas.Dispose();
            }
        }

        public void WholeAssignmentThroughAReference(ref Frame frame)
        {
            ref var reference = ref frame;
            reference = new Frame(8); // RAII0012: a whole value is a copy
        }
    }

    /// <summary>
    /// Every method body is analyzed, including this entry point. It only calls the compliant members,
    /// because the violating ones already report on their own.
    /// </summary>
    internal static class Program
    {
        private static void Main()
        {
            var canvas = new Canvas(new Frame(9));
            try
            {
                canvas.Render();
            }
            finally
            {
                canvas.Dispose();
            }

            var resetting = new ResettableFrame { Current = new Frame(19) };
            try
            {
                resetting.Reset();
            }
            finally
            {
                resetting.Dispose();
            }

            var inspector = new FrameInspector(new Frame(10), new Frame(11));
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
                FrameInspector.Identity(in inspected).Render();
            }
            finally
            {
                inspected.Dispose();
            }

            using(inspected = new Frame(12))
            {
                
            }

            FrameInspector.ReadOwned();

            using (var readOnly = new ReadOnlyFrame(new Frame(16)))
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
