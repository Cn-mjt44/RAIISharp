using Microsoft.CodeAnalysis;

namespace RAIISharp.Analysis
{
    internal static class OwnershipModel
    {
        /// <summary>
        /// Whether a value of the type takes part in the ownership model: a <c>ref struct</c> that
        /// implements the disposable pattern, that is, exposes a parameterless <c>Dispose</c> method.
        /// </summary>
        /// <remarks>
        /// A <c>ref struct</c> is stack-bound, so it can be neither boxed nor captured by a closure, and
        /// one owner per value is both meaningful and enforceable. Classes are garbage-collected
        /// references, plain structs are freely copyable values, and async-only disposal is out of scope.
        /// The <c>Dispose</c> method is the contract, not <see cref="System.IDisposable"/>: a ref struct
        /// could not implement an interface before C# 13, and the pattern is still what <c>using</c>
        /// binds to. Every method body is analyzed; this decides which symbols are tracked inside it.
        /// </remarks>
        public static bool IsOwnershipModelType(ITypeSymbol? type)
        {
            if (type is not INamedTypeSymbol named || named.TypeKind != TypeKind.Struct || !named.IsRefLikeType)
            {
                return false;
            }

            foreach (var member in named.GetMembers("Dispose"))
            {
                if (member is IMethodSymbol method && IsDisposablePattern(method))
                {
                    return true;
                }
            }

            // Since C# 13 a ref struct may implement IDisposable, including explicitly. Such a Dispose
            // is named "System.IDisposable.Dispose" and is therefore not found by name above.
            return ImplementsDisposable(named);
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

        private static bool IsDisposablePattern(IMethodSymbol method) =>
            method.MethodKind == MethodKind.Ordinary
            && !method.IsStatic
            && !method.IsGenericMethod
            && method.Parameters.Length == 0
            && method.ReturnsVoid
            && method.DeclaredAccessibility != Accessibility.Private;

        private static bool ImplementsDisposable(INamedTypeSymbol named)
        {
            foreach (var contract in named.AllInterfaces)
            {
                if (contract.Name == "IDisposable"
                    && contract.ContainingNamespace?.ToDisplayString() == "System")
                {
                    return true;
                }
            }

            return false;
        }
    }
}
