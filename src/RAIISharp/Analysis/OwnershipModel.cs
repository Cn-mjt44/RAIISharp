using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace RAIISharp.Analysis
{
    internal class OwnershipModel
    {

        private readonly ConcurrentDictionary<ITypeSymbol, bool> cachedIsOwnershipModelType = new ConcurrentDictionary<ITypeSymbol, bool>(SymbolEqualityComparer.Default);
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
        public bool IsOwnershipModelType([NotNullWhen(true)]ITypeSymbol? type)
        {
            if(type == null)
            {
                return false;
            }

            if(cachedIsOwnershipModelType.TryGetValue(type, out bool result))
            {
                return result;
            }

            if(type.TypeKind != TypeKind.Struct || !type.IsRefLikeType)
            {
                result = false;
                goto ret;
            }

            if (type is not INamedTypeSymbol named)
            {
                result = false;
                goto ret;
            }

            foreach (var member in named.GetMembers("Dispose"))
            {
                if (member is IMethodSymbol method && IsDisposablePattern(method))
                {
                    result = true;
                    goto ret;
                }
            }

            // Since C# 13 a ref struct may implement IDisposable, including explicitly. Such a Dispose
            // is named "System.IDisposable.Dispose" and is therefore not found by name above.
            result = ImplementsDisposable(named);
            ret:;
            cachedIsOwnershipModelType[type] = result;
            return result;
        }

        private readonly ConcurrentDictionary<IMethodSymbol, bool> cachedIsDisposeMethod = new ConcurrentDictionary<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
        /// <summary>
        /// Whether the method is the no-argument <c>Dispose</c> of a tracked value. Explicit interface
        /// implementations are named <c>System.IDisposable.Dispose</c>, so only the simple name matters.
        /// </summary>
        
        public bool IsDisposeMethod([NotNullWhen(true)]IMethodSymbol? method)
        {
            if(method == null)
            {
                return false;
            }

            if(cachedIsDisposeMethod.TryGetValue(method, out bool result))
            {
                return result;
            }

            result = method.Parameters.Length == 0
            && !method.IsStatic
            && IsDisposeMethodName(method)
            && IsOwnershipModelType(method.ContainingType);
            cachedIsDisposeMethod[method] = result;
            return result;
            
        }


        private readonly ConcurrentDictionary<IMethodSymbol, bool> cachedIsDisposeMethodName = new ConcurrentDictionary<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
        /// <summary>Whether the method is named <c>Dispose</c>, ignoring an explicit interface prefix.</summary>
        public bool IsDisposeMethodName(IMethodSymbol method)
        {
            
            if(cachedIsDisposeMethodName.TryGetValue(method, out bool result))
            {
                return result;
            }
            var name = method.Name;
            var separator = name.LastIndexOf('.');
            if (separator >= 0)
            {
                name = name.Substring(separator + 1);
            }

            result = name == "Dispose";
            cachedIsDisposeMethodName[method] = result;
            return result;
        }

        private bool IsDisposablePattern(IMethodSymbol method) =>
            method.MethodKind == MethodKind.Ordinary
            && !method.IsStatic
            && !method.IsGenericMethod
            && method.Parameters.Length == 0
            && method.ReturnsVoid
            && method.DeclaredAccessibility != Accessibility.Private;

        private bool ImplementsDisposable(INamedTypeSymbol named)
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

        /// <summary>
        /// Whether the property is an auto-property. An auto-property is the only property with an
        /// implicitly declared backing field whose associated symbol is the property itself, so this
        /// is answerable from symbols alone.
        /// </summary>
        internal static bool IsAutoProperty(IPropertySymbol property)
        {
            foreach (var member in property.ContainingType.GetMembers())
            {
                if (member is IFieldSymbol field
                    && field.IsImplicitlyDeclared
                    && SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
