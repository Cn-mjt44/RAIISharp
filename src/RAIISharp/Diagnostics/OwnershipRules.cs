using Microsoft.CodeAnalysis;
using RAIISharp.Localization;

namespace RAIISharp.Diagnostics
{
    /// <summary>Diagnostic identifiers reported by <see cref="DisposableOwnershipAnalyzer"/>.</summary>
    public static class OwnershipDiagnosticIds
    {
        /// <summary>An ownership input parameter is not passed by reference.</summary>
        public const string NoneRefInput = "RAII0001";

        /// <summary>A method produces more than one ownership output.</summary>
        public const string MultipleOwnershipOutputs = "RAII0002";

        /// <summary>A method returns ownership by value and by reference at the same time.</summary>
        public const string MixedOwnershipOutput = "RAII0003";

        /// <summary>An ownership symbol is registered in an invalid region.</summary>
        public const string InvalidOwnershipRegion = "RAII0004";

        /// <summary>A block contains an ownership operation that the analysis does not recognise.</summary>
        public const string InvalidOwnershipOperation = "RAII0005";

        /// <summary>An out write is not in a valid ownership acquisition position.</summary>
        public const string InvalidOutPosition = "RAII0006";

        /// <summary>An ownership assignment or disposal target is not supported.</summary>
        public const string InvalidOwnershipTarget = "RAII0007";

        /// <summary>An ownership result is used at a reference level that is too weak for the required level.</summary>
        public const string OwnershipResultMismatch = "RAII0008";

        /// <summary>An ownership result is not assigned to a symbol.</summary>
        public const string UnassignedOwnershipResult = "RAII0009";

        /// <summary>A ref assignment target is not a tracked ref local.</summary>
        public const string InvalidRefAssignmentTarget = "RAII0010";

        /// <summary>A symbol is not a valid reference source.</summary>
        public const string InvalidRefSource = "RAII0011";

        /// <summary>A releasing try has more than one entry path.</summary>
        public const string MultipleTryEntryPaths = "RAII0012";

        /// <summary>A symbol is not disposed in a valid releasing finally.</summary>
        public const string InvalidDispose = "RAII0013";

        /// <summary>A field or property is not a valid ownership-storage form.</summary>
        public const string InvalidOwnershipField = "RAII0014";

        /// <summary>A default value is assigned to an ownership symbol.</summary>
        public const string OwnershipDefaultAssignment = "RAII0015";

        /// <summary>An existing ownership symbol is copied into an owner slot or returned by value.</summary>
        public const string OwnershipCopy = "RAII0016";
    }

    /// <summary>
    /// Descriptors of the analyzer, with every user-visible string taken from
    /// <see cref="DiagnosticStrings"/> so the text follows the detected language.
    /// </summary>
    internal static class OwnershipRules
    {
        private const string Category = "RAIISharp.Ownership";

        internal static readonly DiagnosticDescriptor NoneRefInput =
            Create(OwnershipDiagnosticIds.NoneRefInput, "NoneRefInput", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor MultipleOwnershipOutputs =
            Create(OwnershipDiagnosticIds.MultipleOwnershipOutputs, "MultipleOwnershipOutputs", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor MixedOwnershipOutput =
            Create(OwnershipDiagnosticIds.MixedOwnershipOutput, "MixedOwnershipOutput", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidOwnershipRegion =
            Create(OwnershipDiagnosticIds.InvalidOwnershipRegion, "InvalidOwnershipRegion", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidOwnershipOperation =
            Create(OwnershipDiagnosticIds.InvalidOwnershipOperation, "InvalidOwnershipOperation", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidOutPosition =
            Create(OwnershipDiagnosticIds.InvalidOutPosition, "InvalidOutPosition", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidOwnershipTarget =
            Create(OwnershipDiagnosticIds.InvalidOwnershipTarget, "InvalidOwnershipTarget", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor OwnershipResultMismatch =
            Create(OwnershipDiagnosticIds.OwnershipResultMismatch, "OwnershipResultMismatch", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor UnassignedOwnershipResult =
            Create(OwnershipDiagnosticIds.UnassignedOwnershipResult, "UnassignedOwnershipResult", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidRefAssignmentTarget =
            Create(OwnershipDiagnosticIds.InvalidRefAssignmentTarget, "InvalidRefAssignmentTarget", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidRefSource =
            Create(OwnershipDiagnosticIds.InvalidRefSource, "InvalidRefSource", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor MultipleTryEntryPaths =
            Create(OwnershipDiagnosticIds.MultipleTryEntryPaths, "MultipleTryEntryPaths", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidDispose =
            Create(OwnershipDiagnosticIds.InvalidDispose, "InvalidDispose", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor InvalidOwnershipField =
            Create(OwnershipDiagnosticIds.InvalidOwnershipField, "InvalidOwnershipField", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor OwnershipDefaultAssignment =
            Create(OwnershipDiagnosticIds.OwnershipDefaultAssignment, "OwnershipDefaultAssignment", DiagnosticSeverity.Warning);

        internal static readonly DiagnosticDescriptor OwnershipCopy =
            Create(OwnershipDiagnosticIds.OwnershipCopy, "OwnershipCopy", DiagnosticSeverity.Warning);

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
