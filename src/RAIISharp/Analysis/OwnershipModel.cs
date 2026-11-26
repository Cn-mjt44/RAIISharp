using Microsoft.CodeAnalysis;

namespace RAIISharp.Analysis
{
    internal static class OwnershipModel
    {
        /// <summary>
        /// Whether a value of the type takes part in the ownership model: a plain struct that
        /// implements <see cref="System.IDisposable"/>. Classes are garbage-collected references, ref
        /// structs are bound by their own escape rules, and async-only disposal is out of scope. Every
        /// method body is analyzed; this decides which symbols are tracked inside it.
        /// </summary>
        public static bool IsOwnershipModelType(ITypeSymbol? type)
        {
            if (type is not INamedTypeSymbol named || named.TypeKind != TypeKind.Struct || named.IsRefLikeType)
            {
                return false;
            }

            if (ImplementsDisposable(named))
            {
                return true;
            }

            foreach (var contract in named.AllInterfaces)
            {
                if (ImplementsDisposable(contract))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Whether the method is the no-argument <c>Dispose</c> of a tracked value. Explicit interface
        /// implementations are named <c>System.IDisposable.Dispose</c>, so only the simple name matters.
        /// </summary>
        public static bool IsDisposeMethod(IMethodSymbol? method) =>
            method is not null
            && method.Parameters.Length == 0
            && !method.IsStatic
            && IsDisposeMethodName(method)
            && IsOwnershipModelType(method.ContainingType);

        /// <summary>Whether the method is named <c>Dispose</c>, ignoring an explicit interface prefix.</summary>
        public static bool IsDisposeMethodName(IMethodSymbol method)
        {
            var name = method.Name;
            var separator = name.LastIndexOf('.');
            if (separator >= 0)
            {
                name = name.Substring(separator + 1);
            }

            return name == "Dispose";
        }

        private static bool ImplementsDisposable(ITypeSymbol type) =>
            type.Name == "IDisposable"
            && type.ContainingNamespace?.ToDisplayString() == "System";
    }
}
