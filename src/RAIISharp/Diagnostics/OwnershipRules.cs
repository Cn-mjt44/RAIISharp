using Microsoft.CodeAnalysis;
using RAIISharp.Localization;

namespace RAIISharp.Diagnostics
{
    /// <summary>Diagnostic identifiers reported by <see cref="DisposableOwnershipAnalyzer"/>.</summary>
    public static class OwnershipDiagnosticIds
    {
        /// <summary>An owned value is used after it was disposed or moved.</summary>
        public const string UseAfterMove = "RAII0001";

        /// <summary>An owned value may have been disposed or moved on some path.</summary>
        public const string PossibleUseAfterMove = "RAII0002";

        /// <summary>An owned value is not disposed or transferred on a path that leaves the scope.</summary>
        public const string ResourceLeak = "RAII0003";

        /// <summary>An owned value may not be disposed on every path.</summary>
        public const string PossibleResourceLeak = "RAII0004";

        /// <summary>An owned value is disposed more than once.</summary>
        public const string DoubleDispose = "RAII0005";

        /// <summary>A borrow escapes into a member, a closure or a ref return.</summary>
        public const string BorrowEscapes = "RAII0006";

        /// <summary>An owner is used, moved or disposed while a borrow is live.</summary>
        public const string BorrowConflict = "RAII0007";

        /// <summary>A borrowed value is consumed (disposed or transferred).</summary>
        public const string BorrowedValueConsumed = "RAII0008";

        /// <summary>An owned value is overwritten without being disposed.</summary>
        public const string OwnerOverwritten = "RAII0009";

        /// <summary>An owning value is copied out of a member instead of being moved in place.</summary>
        public const string MemberValueCopied = "RAII0010";

        /// <summary>A reference level would be upgraded (read-only to reference, reference to owner).</summary>
        public const string RefLevelUpgraded = "RAII0011";

        /// <summary>A whole disposable value is assigned to storage that is only a reference.</summary>
        public const string WholeValueCopied = "RAII0012";

        /// <summary>A ref field borrows a tracked value, so the member would outlive the owner.</summary>
        public const string BorrowedRefField = "RAII0013";

        /// <summary>An owned value is used outside a try block whose finally releases it.</summary>
        public const string OwnedValueOutsideTry = "RAII0014";
    }

    /// <summary>
    /// Descriptors of the analyzer, with every user-visible string taken from
    /// <see cref="DiagnosticStrings"/> so the text follows the detected language.
    /// </summary>
    internal static class OwnershipRules
    {
        private const string Category = "RAIISharp.Ownership";

        internal static readonly DiagnosticDescriptor UseAfterMove =
            Create(OwnershipDiagnosticIds.UseAfterMove, "UseAfterMove", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor PossibleUseAfterMove =
            Create(OwnershipDiagnosticIds.PossibleUseAfterMove, "PossibleUseAfterMove", DiagnosticSeverity.Info);

        internal static readonly DiagnosticDescriptor ResourceLeak =
            Create(OwnershipDiagnosticIds.ResourceLeak, "ResourceLeak", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor PossibleResourceLeak =
            Create(OwnershipDiagnosticIds.PossibleResourceLeak, "PossibleResourceLeak", DiagnosticSeverity.Info);

        internal static readonly DiagnosticDescriptor DoubleDispose =
            Create(OwnershipDiagnosticIds.DoubleDispose, "DoubleDispose", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor BorrowEscapes =
            Create(OwnershipDiagnosticIds.BorrowEscapes, "BorrowEscapes", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor BorrowConflict =
            Create(OwnershipDiagnosticIds.BorrowConflict, "BorrowConflict", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor BorrowedValueConsumed =
            Create(OwnershipDiagnosticIds.BorrowedValueConsumed, "BorrowedValueConsumed", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor OwnerOverwritten =
            Create(OwnershipDiagnosticIds.OwnerOverwritten, "OwnerOverwritten", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor MemberValueCopied =
            Create(OwnershipDiagnosticIds.MemberValueCopied, "MemberValueCopied", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor RefLevelUpgraded =
            Create(OwnershipDiagnosticIds.RefLevelUpgraded, "RefLevelUpgraded", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor WholeValueCopied =
            Create(OwnershipDiagnosticIds.WholeValueCopied, "WholeValueCopied", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor BorrowedRefField =
            Create(OwnershipDiagnosticIds.BorrowedRefField, "BorrowedRefField", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor OwnedValueOutsideTry =
            Create(OwnershipDiagnosticIds.OwnedValueOutsideTry, "OwnedValueOutsideTry", DiagnosticSeverity.Warning);

        private static DiagnosticDescriptor Create(string id, string key, DiagnosticSeverity severity) =>
            new DiagnosticDescriptor(
                id,
                Strings.Localize(key + ".Title"),
                Strings.Localize(key + ".Message"),
                Category,
                severity,
                isEnabledByDefault: true,
                description: Strings.Localize(key + ".Description"));
    }
}
