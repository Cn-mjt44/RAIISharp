using System;

namespace RAIISharp.Sample
{
    /// <summary>
    /// A disposable struct. It is both the only kind of value the model tracks and the only kind of
    /// type whose members the analyzer inspects.
    /// </summary>
    internal struct Frame : IDisposable
    {
        public int ver;
        private readonly int _id;

        public Frame(int id) => _id = id;

        public void Render() => Console.WriteLine($"frame {_id}");

        public void Dispose() => Console.WriteLine($"dispose {_id}");

        public void Update() => ver++;
    }

    /// <summary>
    /// `this` is an input parameter: a reference inside an ordinary member, a read-only reference
    /// inside a `readonly` member, and the owner inside a constructor.
    /// </summary>
    internal struct Canvas : IDisposable
    {
        public Frame Current;

        // Owner `this`: a constructor may take a whole disposable value into a member.
        public Canvas(Frame current) => Current = current;

        // Reference `this`: reading and disposing a member is allowed.
        public void Render() => Current.Render();

        public void Consume() => Current.Dispose();

        // Reference `this` cannot take a whole disposable value.
        public void Reset() => Current = new Frame(0); // RAII0013

        // Read-only `this` can do neither.
        public readonly void Inspect() => Current.Dispose(); // RAII0008

        public void Dispose() => Current.Dispose();
    }

    /// <summary>A reference is never assigned as a whole; it is only rebound with `ref`.</summary>
    internal struct FrameHolder : IDisposable
    {
        public void Dispose() { }

        public void Replace(ref Frame frame) => frame = new Frame(1); // RAII0013

        public void Rebind(ref Frame target, ref Frame replacement) => target = ref replacement;
    }

    /// <summary>A static field has no owner to borrow from, so returning a ref to it is rejected.</summary>
    internal struct SharedFrame : IDisposable
    {
        private static Frame s_value;

        public ref Frame Borrow() => ref s_value; // RAII0011

        public void Dispose() { }
    }

    /// <summary>
    /// Read-only references: `in` and `ref readonly` parameters, `ref readonly` locals and returns,
    /// readonly members and readonly fields. A read-only reference may read and be read through, but
    /// it can never write, dispose, move or take a whole value.
    /// </summary>
    internal struct FrameInspector : IDisposable
    {
        public Frame Current;
        public readonly Frame Pinned;

        // The constructor owns `this`, so it may store into a writable and a readonly field.
        public FrameInspector(Frame current, Frame pinned)
        {
            Current = current;
            Pinned = pinned;
        }

        public void Dispose() => Current.Dispose();

        // An `in` parameter is a read-only reference: it may be read and does not take ownership.
        public static void Read(in Frame frame) => frame.Render();

        // `ref readonly` is the same level as `in`.
        public static void ReadRefReadOnly(ref readonly Frame frame) => frame.Render();

        // An owner may be passed where a read-only reference is expected and keeps ownership.
        public static void ReadOwned()
        {
            var frame = new Frame(10);
            Read(in frame);
            frame.Dispose();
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
            ref readonly Frame view = ref frame;
            frame.Render();
            view.Render();
            frame.Dispose();
        }

        // A read-only reference is rebound with `ref`; no ownership changes hands.
        public void RebindReadOnly()
        {
            var first = new Frame(12);
            var second = new Frame(13);
            ref readonly Frame view = ref first;
            view.Render();
            view = ref second;
            view.Render();
            first.Dispose();
            second.Dispose();
        }

        // Disposing is a write, so the owner cannot be disposed while a read-only borrow is live.
        public void DisposeWhileBorrowed()
        {
            var frame = new Frame(14);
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
    /// A readonly struct sees `this` as a read-only reference in every member, and all of its fields
    /// are readonly as well, so they stay read-only references even inside `Dispose`.
    /// </summary>
    internal readonly struct ReadOnlyFrame : IDisposable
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
    internal struct ResettableFrame : IDisposable
    {
        public Frame Current;

        public void Dispose()
        {
            Current = default;
            this = default;
        }

        // A whole disposable value still needs the owner level.
        public void Reset() => Current = new Frame(18); // RAII0013
    }

    /// <summary>
    /// `out` produces a value instead of consuming one: the callee writes a fresh owner and the caller
    /// receives it, so the callee owes no dispose while the caller becomes the new owner.
    /// </summary>
    internal struct FrameFactory : IDisposable
    {
        public Frame Current;

        public void Dispose() => Current.Dispose();

        // Inside the callee the parameter is an owner slot; the value it writes belongs to the caller.
        public static void Create(out Frame frame) => frame = new Frame(20);

        // `out var` declares a fresh owner at the call site, which then owes a dispose.
        public static void CreateAndConsume()
        {
            Create(out var frame);
            frame.Render();
            frame.Dispose();
        }

        // Rejected: a value produced by `out` leaks like any other owner when it is never disposed.
        public static void CreateAndLeak()
        {
            Create(out var frame);
            frame.Render(); // RAII0003
        }

        // Rejected: the callee drops the value the slot still held, without disposing it first.
        public static void CreateOverExistingOwner()
        {
            var frame = new Frame(21);
            Create(out frame); // RAII0009
            frame.Dispose();
        }

        // `out` needs an owner slot, so a member reached through `this` cannot receive it.
        public void CreateIntoMember() => Create(out Current); // RAII0008

        // Static storage owns its value, so it can receive one.
        private static Frame s_shared;
        public static void CreateIntoStatic() => Create(out s_shared);

        // A constructor owns the instance it builds, so the same write is allowed there.
        public FrameFactory(int id) : this() => Create(out Current);

        // The usual TryCreate shape: the callee produces, the caller decides what to do with it.
        public static bool TryCreate(int id, out Frame frame)
        {
            frame = new Frame(id);
            return true;
        }

        public static void TryPattern()
        {
            if (TryCreate(22, out var frame))
            {
                frame.Render();
                frame.Dispose();
            }
        }
    }

    /// <summary>Every violation below lives in a disposable struct, so every one is analyzed.</summary>
    internal struct Demos : IDisposable
    {
        public void Dispose() { }

        public void DoubleDispose()
        {
            var frame = new Frame(1);
            frame.Dispose();
            frame.Dispose(); // RAII0005: disposed more than once
        }

        public void Leak()
        {
            var frame = new Frame(2);
            frame.Render(); // RAII0003: never disposed
        }

        public void UseAfterMove()
        {
            var first = new Frame(3);
            var second = first; // ownership moves to 'second'
            first.Render(); // RAII0001: already moved
            second.Dispose();
        }

        public void PassByValue()
        {
            var frame = new Frame(4);
            Consume(frame); // a by-value parameter takes ownership
            frame.Render(); // RAII0001: already moved
        }

        private void Consume(Frame frame) => frame.Dispose();

        public void BorrowConflict()
        {
            var frame = new Frame(5);
            ref var reference = ref frame;
            frame.Dispose(); // RAII0007: owned value is borrowed
            reference.Render();
        }

        public void CopyOutOfMember()
        {
            var canvas = new Canvas { Current = new Frame(6) };
            var copy = canvas.Current; // RAII0010: owning value copied out of a member
            copy.Render();
            canvas.Dispose();
        }

        public void WholeAssignmentThroughAReference()
        {
            var frame = new Frame(7);
            ref var reference = ref frame;
            reference = new Frame(8); // RAII0013: a whole value is a copy
            reference.Render();
            frame.Dispose();
        }
    }

    /// <summary>
    /// Every method body is analyzed, including this entry point: the disposable struct it creates is
    /// an owner and has to be disposed, while the values it only passes around stay untracked.
    /// </summary>
    internal static class Program
    {
        private static void Main()
        {
            var demos = new Demos();
            demos.DoubleDispose();
            demos.Leak();
            demos.UseAfterMove();
            demos.PassByValue();
            demos.BorrowConflict();
            demos.CopyOutOfMember();
            demos.WholeAssignmentThroughAReference();
            demos.Dispose();

            var canvas = new Canvas(new Frame(9));
            canvas.Render();
            canvas.Dispose();

            var resetting = new ResettableFrame { Current = new Frame(19) };
            resetting.Reset();
            resetting.Dispose();

            var inspector = new FrameInspector(new Frame(10), new Frame(11));
            inspector.ReadWhileBorrowed();
            inspector.RebindReadOnly();
            inspector.DisposeWhileBorrowed();
            inspector.ReadMember();
            inspector.ReadPinned();
            inspector.ConsumePinned();
            inspector.Dispose();

            var inspected = new Frame(12);
            FrameInspector.Read(in inspected);
            FrameInspector.ReadRefReadOnly(in inspected);
            FrameInspector.Forward(in inspected);
            FrameInspector.Identity(in inspected).Render();
            FrameInspector.ReadOwned();
            inspected.Dispose();

            FrameInspector.ConsumeReadOnly(new Frame(14));
            FrameInspector.MoveReadOnly(new Frame(15));

            var readOnly = new ReadOnlyFrame(new Frame(16));
            readOnly.Render();
            readOnly.Dispose();

            FrameFactory.CreateAndConsume();
            FrameFactory.CreateAndLeak();
            FrameFactory.CreateOverExistingOwner();
            FrameFactory.CreateIntoStatic();
            FrameFactory.TryPattern();

            var factory = new FrameFactory(17);
            factory.CreateIntoMember();
            factory.Dispose();


            Console.WriteLine("done");
        }
    }
}
