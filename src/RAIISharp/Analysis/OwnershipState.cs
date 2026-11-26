using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace RAIISharp.Analysis
{
    /// <summary>
    /// Move state of an ownership slot. The three values form a lattice whose join keeps the
    /// "moved on every path" and "moved on some path" facts separately.
    /// </summary>
    internal enum MoveStatus
    {
        /// <summary>The slot still owns its value on every path.</summary>
        Owned = 0,

        /// <summary>The slot was moved on at least one path, but not on every path.</summary>
        MaybeMoved = 1,

        /// <summary>The slot was moved on every path.</summary>
        Moved = 2,
    }

    internal static class MoveStatusExtensions
    {
        public static MoveStatus Join(this MoveStatus left, MoveStatus right)
        {
            var movedOnAll = left == MoveStatus.Moved && right == MoveStatus.Moved;
            if (movedOnAll)
            {
                return MoveStatus.Moved;
            }

            var movedOnAny = left != MoveStatus.Owned || right != MoveStatus.Owned;
            return movedOnAny ? MoveStatus.MaybeMoved : MoveStatus.Owned;
        }
    }

    /// <summary>Ownership state of a single tracked slot.</summary>
    internal sealed class SlotStatus
    {
        public SlotStatus(MoveStatus moved = MoveStatus.Owned, MoveStatus disposed = MoveStatus.Owned)
        {
            Moved = moved;
            Disposed = disposed;
        }

        /// <summary>Whether ownership left the slot, either by disposal or by transfer.</summary>
        public MoveStatus Moved { get; set; }

        /// <summary>Whether the slot was disposed specifically.</summary>
        public MoveStatus Disposed { get; set; }

        public SlotStatus Clone() => new SlotStatus(Moved, Disposed);
    }

    /// <summary>A reference (<c>ref</c>/<c>ref readonly</c>) taken to an owned slot.</summary>
    internal sealed class Borrow
    {
        public Borrow(ISymbol owner, ISymbol borrower, bool isMutable)
        {
            Owner = owner;
            Borrower = borrower;
            IsMutable = isMutable;
        }

        public ISymbol Owner { get; }

        public ISymbol Borrower { get; }

        /// <summary>Whether the borrow is <c>ref</c> (exclusive) rather than <c>ref readonly</c>.</summary>
        public bool IsMutable { get; }
    }

    /// <summary>Abstract ownership state of one program point.</summary>
    internal sealed class OwnershipState
    {
        public Dictionary<ISymbol, SlotStatus> Slots { get; } = new Dictionary<ISymbol, SlotStatus>(SymbolEqualityComparer.Default);

        public List<Borrow> Borrows { get; } = new List<Borrow>();

        public OwnershipState Clone()
        {
            var clone = new OwnershipState();
            foreach (var pair in Slots)
            {
                clone.Slots.Add(pair.Key, pair.Value.Clone());
            }

            clone.Borrows.AddRange(Borrows);
            return clone;
        }

        /// <summary>Whether two states describe the same ownership facts.</summary>
        /// <remarks>
        /// The fixpoint of a control flow graph stops iterating a block once the state it receives no
        /// longer changes, so equality has to compare the facts rather than the instances.
        /// </remarks>
        public bool EquivalentTo(OwnershipState other)
        {
            if (Slots.Count != other.Slots.Count || Borrows.Count != other.Borrows.Count)
            {
                return false;
            }

            foreach (var pair in Slots)
            {
                if (!other.Slots.TryGetValue(pair.Key, out var status)
                    || status.Moved != pair.Value.Moved
                    || status.Disposed != pair.Value.Disposed)
                {
                    return false;
                }
            }

            foreach (var borrow in Borrows)
            {
                if (!other.HasBorrow(borrow))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Whether the same reference is already live.</summary>
        public bool HasBorrow(Borrow candidate)
        {
            foreach (var borrow in Borrows)
            {
                if (borrow.IsMutable == candidate.IsMutable
                    && SymbolEqualityComparer.Default.Equals(borrow.Owner, candidate.Owner)
                    && SymbolEqualityComparer.Default.Equals(borrow.Borrower, candidate.Borrower))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Merges the states two control flow paths hand to the same program point.</summary>
        /// <remarks>
        /// A slot survives only when both paths know it, because a path that never declared the
        /// variable says nothing about its ownership, and statuses join so that a value moved on one
        /// path becomes "maybe moved". A borrow survives when either path took it, because the
        /// owner is not writable on both.
        /// </remarks>
        public static OwnershipState Join(OwnershipState left, OwnershipState right)
        {
            var result = new OwnershipState();

            foreach (var pair in left.Slots)
            {
                if (right.Slots.TryGetValue(pair.Key, out var other))
                {
                    result.Slots.Add(
                        pair.Key,
                        new SlotStatus(
                            pair.Value.Moved.Join(other.Moved),
                            pair.Value.Disposed.Join(other.Disposed)));
                }
            }

            result.Borrows.AddRange(left.Borrows);
            foreach (var borrow in right.Borrows)
            {
                if (!result.HasBorrow(borrow))
                {
                    result.Borrows.Add(borrow);
                }
            }

            return result;
        }
    }
}
