using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using RAIISharp.Diagnostics;
using RAIISharp.Localization;

namespace RAIISharp.Analysis
{
    /// <summary>
    /// Structural ownership and reference-level analysis for a single method body.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every method body is analyzed, wherever it is declared, and only symbols of ref structs that
    /// expose a parameterless <c>Dispose</c> method are tracked. Ownership values are expected to be
    /// non-ref locals, <c>out</c> parameters or return values, and an acquired local must be released
    /// by a single-entry <c>try</c>/<c>finally</c> that disposes the same symbol. Inputs are passed
    /// by reference and methods produce at most one ownership output.
    /// </para>
    /// <para>
    /// The analysis is region-based rather than a dataflow state machine. It walks the Roslyn
    /// <see cref="ControlFlowGraph"/> region tree, recognizes releasing <c>try</c> regions, and
    /// checks operations against their shape and their enclosing region. Conditions, loops and
    /// <c>using</c> lowering are already represented by block edges and regions. The walker does not
    /// join states, iterate loops to a fixpoint, or track ownership or borrow lifetimes across
    /// branches.
    /// </para>
    /// </remarks>
    internal sealed class OwnershipWalker
    {

        private readonly Action<Diagnostic> _report;
        private readonly ControlFlowGraph _graph;
        private readonly OwnershipModel _modelCache;
        private readonly MethodSymbolInfo _methodSymbolInfo;

        private static Location LocationOf(ISymbol? symbol) =>
            symbol is not null && symbol.Locations.Length > 0
                ? symbol.Locations[0]
                : Location.None;

        private static Location LocationOf(IOperation? operation) =>
            operation?.Syntax.GetLocation() ?? Location.None;

        private static IOperation Unwrap(IOperation operation)
        {
            while (true)
            {
                if (operation is IExpressionStatementOperation statement)
                {
                    operation = statement.Operation;
                    continue;
                }
                if (operation is IDeclarationExpressionOperation declaration)
                {
                    operation = declaration.Expression;
                    continue;
                }
                if (operation is IConversionOperation conversion)
                {
                    operation = conversion.Operand;
                    continue;
                }
                if (operation is IFlowCaptureOperation capture)
                {
                    operation = capture.Value;
                    continue;
                }
                return operation;
            }
        }

        private static bool IsDefaultValue(IOperation operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }
            return operation is IDefaultValueOperation;
        }

        internal static bool IsInUnsafeContext(SyntaxNode? syntax)
        {
            for (var node = syntax; node != null; node = node.Parent)
            {
                if (node is UnsafeStatementSyntax)
                {
                    return true;
                }
                if (node is MemberDeclarationSyntax member && member.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                {
                    return true;
                }
                if (node is BaseTypeDeclarationSyntax type && type.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                {
                    return true;
                }
                if (node is LocalFunctionStatementSyntax localFunction
                    && localFunction.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                {
                    return true;
                }
                if (node is AccessorDeclarationSyntax accessor
                    && accessor.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsInUnsafeContext(ISymbol symbol)
        {
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (IsInUnsafeContext(reference.GetSyntax()))
                {
                    return true;
                }
            }

            return false;
        }

        // Owner > Ref > ReadOnly. RefKind.None is the by-value (owner) level in return and
        // parameter positions; it is not an ordering by the numeric values of the enum.
        private static int LevelOf(RefKind kind) => kind switch
        {
            RefKind.Ref => 1,
            RefKind.In => 0,
            _ => 2,
        };

        private static bool RequiresStrongerLevel(RefKind actual, RefKind required) =>
            LevelOf(actual) < LevelOf(required);

        private static string DescribeLevel(RefKind kind) => kind switch
        {
            RefKind.Ref => Strings.Get(Strings.LevelRef),
            RefKind.In => Strings.Get(Strings.LevelReadOnlyRef),
            _ => Strings.Get(Strings.LevelOwner),
        };

        private void ReportResultLevelMismatch(IOperation expression, RefKind actual, RefKind required)
        {
            _report(Diagnostic.Create(
                OwnershipRules.OwnershipResultMismatch,
                LocationOf(expression),
                expression.Syntax.ToString(),
                DescribeLevel(actual),
                DescribeLevel(required)));
        }

        private void CheckArgumentLevel(IArgumentOperation argument, RefKind actual)
        {
            if (argument.Parameter is { } parameter
                && parameter.RefKind != RefKind.Out
                && RequiresStrongerLevel(actual, parameter.RefKind))
            {
                ReportResultLevelMismatch(argument.Value, actual, parameter.RefKind);
            }
        }

        
        public readonly struct MethodSymbolInfo
        {
            public readonly IMethodSymbol _method;
            public readonly RefKind _thisLevel;
            public readonly RefKind _outputOwnershipKind;
            public readonly ITypeSymbol? _outputOwnershipType;
            public readonly IParameterSymbol? _outputOwnershipParm;

            public MethodSymbolInfo()
            {
                throw new NotImplementedException();
            }

            public MethodSymbolInfo(Action<Diagnostic>? report, OwnershipModel model, IMethodSymbol method)
            {
                
                _method = method;
                if (method.IsStatic
                    || method.MethodKind == MethodKind.Constructor
                    || model.IsDisposeMethod(method)
                    || !model.IsOwnershipModelType(method.ContainingType)
                    )
                {
                    _thisLevel = RefKind.None;
                }
                else if (method.IsReadOnly || method.ContainingType.IsReadOnly)
                {
                    _thisLevel = RefKind.In;
                }
                else
                {
                    _thisLevel = RefKind.Ref;
                }

                foreach(var parm in method.Parameters)
                {
                    if(!model.IsOwnershipModelType(parm.Type))
                    {
                        continue;
                    }

                    if (parm.RefKind == RefKind.None)
                    {
                        report?.Invoke(Diagnostic.Create(
                            OwnershipRules.NoneRefInput,
                            OwnershipWalker.LocationOf(parm),
                            parm.Name));
                        continue;
                    }
                    
                    if (parm.RefKind != RefKind.Out)
                    {
                        continue;
                    }

                    if (_outputOwnershipType != null)
                    {
                        report?.Invoke(Diagnostic.Create(
                            OwnershipRules.MultipleOwnershipOutputs,
                            OwnershipWalker.LocationOf(method),
                            method.Name));
                        continue;
                    }

                    _outputOwnershipType = parm.Type;
                    _outputOwnershipParm = parm;
                    _outputOwnershipKind = RefKind.Out;
                }

                if (method.MethodKind == MethodKind.Constructor)
                {
                    if (!model.IsOwnershipModelType(method.ContainingType))
                    {
                        return;
                    }

                    if(_outputOwnershipType == null)
                    {
                        _outputOwnershipType = method.ContainingType;
                        _outputOwnershipKind = RefKind.None;
                        return;
                    }

                    report?.Invoke(Diagnostic.Create(
                        OwnershipRules.MultipleOwnershipOutputs,
                        OwnershipWalker.LocationOf(method),
                        method.Name));
                    return;
                }

                RefKind kind = method.ReturnsByRef ? RefKind.Ref : (method.ReturnsByRefReadonly ? RefKind.RefReadOnly : RefKind.None);
                if (!model.IsOwnershipModelType(method.ReturnType))
                {
                    return;
                }

                if(_outputOwnershipType == null)
                {
                    _outputOwnershipType = method.ReturnType;
                    _outputOwnershipKind = kind;
                    return;
                }

                if (kind == RefKind.None)
                {
                    report?.Invoke(Diagnostic.Create(
                        OwnershipRules.MultipleOwnershipOutputs,
                        OwnershipWalker.LocationOf(method),
                        method.Name));
                }
                else
                {
                    report?.Invoke(Diagnostic.Create(
                        OwnershipRules.MixedOwnershipOutput,
                        OwnershipWalker.LocationOf(method),
                        method.Name));
                }
            }
        }

        public OwnershipWalker(Action<Diagnostic> report, ControlFlowGraph graph, OwnershipModel model, IMethodSymbol method)
        {
            _modelCache = model;
            _report = report;
            _graph = graph;
            _methodSymbolInfo = new MethodSymbolInfo(report, model, method);
        }

        
        public void AnalyzeRegion(int currentRegionNestedLevel = 0, ControlFlowRegion? region = null, Dictionary<ISymbol, int>? nestedLevelOfLocals = null, Dictionary<ISymbol, (IOperation, IInvocationOperation, int)>? currentValidSymbolInfos = null)
        {
            region ??= _graph.Root;
            currentValidSymbolInfos ??= new (SymbolEqualityComparer.Default);
            nestedLevelOfLocals ??= new (SymbolEqualityComparer.Default);


            foreach(var local in region.Locals)
            {
                nestedLevelOfLocals[local] = currentRegionNestedLevel;
            }

            foreach(var func in region.LocalFunctions)
            {
                if (IsInUnsafeContext(func))
                {
                    continue;
                }

                ControlFlowGraph graph = _graph.GetLocalFunctionControlFlowGraph(func);
                OwnershipWalker walker = new OwnershipWalker(_report, graph, _modelCache, func);
                walker.AnalyzeRegion();
            }


            int childIndex = 0;
            for(int blockIndex = region.FirstBlockOrdinal; blockIndex <= region.LastBlockOrdinal; blockIndex++)
            {
                if (childIndex < region.NestedRegions.Length)
                {
                    var child = region.NestedRegions[childIndex];
                    if (child.FirstBlockOrdinal <= blockIndex && blockIndex <= child.LastBlockOrdinal)
                    {
                        var currentValid = OwnershipSymbolInfoOfRegion.TryGetValue(child, out var currentInfo);
                        if(currentValid)
                        {
                            if(currentValidSymbolInfos.ContainsKey(currentInfo.Item1))
                            {
                                currentValid = false;
                                _report(Diagnostic.Create(
                                    OwnershipRules.InvalidOwnershipRegion,
                                    LocationOf(currentInfo.Item2),
                                    currentInfo.Item1.Name));
                            }
                            else
                            {
                                currentValidSymbolInfos[currentInfo.Item1] = (currentInfo.Item2, currentInfo.Item3, currentRegionNestedLevel);
                            }
                        }
                        AnalyzeRegion(currentRegionNestedLevel + 1, child, nestedLevelOfLocals, currentValidSymbolInfos);
                        if(currentValid)
                        {
                            currentValidSymbolInfos.Remove(currentInfo.Item1);
                        }
                        blockIndex = child.LastBlockOrdinal;
                        childIndex ++;
                        continue;
                    }
                }
                var block = _graph.Blocks[blockIndex];
                AnalyzeBlock(block, nestedLevelOfLocals, currentValidSymbolInfos);
            }
            foreach(var local in region.Locals)
            {
                nestedLevelOfLocals.Remove(local);
            }
        }

        private void AnalysisAnonymousFunctionOperation(IOperation operation)
        {
            if (IsInUnsafeContext(operation.Syntax))
            {
                return;
            }

            if (operation is IFlowAnonymousFunctionOperation anonymous)
            {
                ControlFlowGraph graph = _graph.GetAnonymousFunctionControlFlowGraph(anonymous);
                OwnershipWalker walker = new OwnershipWalker(_report, graph, _modelCache, anonymous.Symbol);
                walker.AnalyzeRegion();
                return;
            }

            foreach (var child in operation.ChildOperations)
            {
                AnalysisAnonymousFunctionOperation(child);
            }
        }

        private void AnalyzeBlock(BasicBlock block, Dictionary<ISymbol, int> nestedLevelOfLocals, Dictionary<ISymbol, (IOperation, IInvocationOperation, int)> currentValidSymbolInfos)
        {
            foreach (IOperation operation in block.Operations)
            {
                AnalysisAnonymousFunctionOperation(operation);
            }
            if(block.BranchValue != null)
            {
                AnalysisAnonymousFunctionOperation(block.BranchValue);
            }

            var allOwnershipOperations = GetAllOwnershipSymbolAssignmentOrDisposeOperation(block);
            var invalidOwnershipOperations = new List<(ISymbol ownershipSymbol, IOperation? assignment, IInvocationOperation? dispose)>(allOwnershipOperations.Count);
            foreach(var assOrDis in allOwnershipOperations)
            {
                if (assOrDis.assignment != null
                    && assOrDis.ownershipSymbol is IParameterSymbol outputParameter
                    && SymbolEqualityComparer.Default.Equals(outputParameter, _methodSymbolInfo._outputOwnershipParm))
                {
                    continue;
                }

                bool invalid = true;
                foreach(var validOperation in OwnershipSymbolInfoOfRegion.Values)
                {
                    if(assOrDis.assignment == validOperation.Item2 || assOrDis.dispose == validOperation.Item3)
                    {
                        invalid = false;
                        break;
                    }
                }
                if(invalid)
                {
                    invalidOwnershipOperations.Add(assOrDis);
                }
            }
            for(int i = invalidOwnershipOperations.Count - 2; i >= 0; i--)
            {
                var option = invalidOwnershipOperations[i];
                _report(Diagnostic.Create(
                    OwnershipRules.InvalidOwnershipOperation,
                    LocationOf((IOperation?)option.assignment ?? option.dispose),
                    option.ownershipSymbol.Name));
            }
            if (invalidOwnershipOperations.Count > 0)
            {
                var symbol = invalidOwnershipOperations[invalidOwnershipOperations.Count - 1];
                if (symbol.assignment != null && symbol.ownershipSymbol is IParameterSymbol parameter)
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.InvalidOutPosition,
                        LocationOf(symbol.assignment),
                        parameter.Name));
                }
                else
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.InvalidOwnershipOperation,
                        LocationOf((IOperation?)symbol.assignment ?? symbol.dispose),
                        symbol.ownershipSymbol.Name));
                }
            }

            foreach (IOperation operation in block.Operations)
            {
                CheckAllOwnershipSymbolReferenceOperation(operation, nestedLevelOfLocals, currentValidSymbolInfos);
            }
            if(block.BranchValue != null)
            {
                CheckAllOwnershipSymbolReferenceOperation(block.BranchValue, nestedLevelOfLocals, currentValidSymbolInfos);
            }
        }

        private ISymbol? GetAssignmentTargetOwnershipSymbol(IOperation? operation)
        {
            if (operation is null)
            {
                return null;
            }

            operation = Unwrap(operation);
            if(operation is IFlowCaptureReferenceOperation flowCapture
                && OwnershipSymbolOfCaptureId.TryGetValue(flowCapture.Id, out var captureSymbol))
            {
                return captureSymbol;
            }
            if(operation is ILocalReferenceOperation local && local.Local.RefKind == RefKind.None)
            {
                return local.Local;
            }
            if(operation is IParameterReferenceOperation parameter && parameter.Parameter.RefKind == RefKind.Out)
            {
                return parameter.Parameter;
            }
            _report(Diagnostic.Create(
                OwnershipRules.InvalidOwnershipTarget,
                LocationOf(operation),
                operation.Syntax.ToString()));
            return null;
        }

        private ISymbol? GetOutSymbolFromMethodCall(IEnumerable<IArgumentOperation> arguments, IMethodSymbol method, IOperation operation, bool isReturnAssigned, out MethodSymbolInfo info)
        {
            info = new MethodSymbolInfo(_report, _modelCache, method);
            if(info._outputOwnershipParm == null)
            {
                if (info._outputOwnershipType == null)
                {
                    return null;
                }
                if (info._outputOwnershipKind != RefKind.None && isReturnAssigned)
                {
                    ReportResultLevelMismatch(operation, info._outputOwnershipKind, RefKind.None);
                }
                if (info._outputOwnershipKind == RefKind.None && !isReturnAssigned)
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.UnassignedOwnershipResult,
                        LocationOf(operation),
                        operation.Syntax.ToString()));
                }
                return null;
            }
            MethodSymbolInfo cap = info;
            return GetAssignmentTargetOwnershipSymbol(arguments.FirstOrDefault(x => SymbolEqualityComparer.Default.Equals(x.Parameter, cap._outputOwnershipParm))?.Value);
        }


        private List<(ISymbol ownershipSymbol, IOperation? assignment, IInvocationOperation? dispose)> GetAllOwnershipSymbolAssignmentOrDisposeOperation(IOperation operation, out RefKind returnRef, bool isReturnOrAssigned = false)
        {
            returnRef = RefKind.None;
            List<(ISymbol, IOperation?, IInvocationOperation?)> result = new ();

            if(IsInUnsafeContext(operation.Syntax))
            {
                return result;
            }
            operation = Unwrap(operation);
            if (isReturnOrAssigned && (operation is ILocalReferenceOperation || operation is IParameterReferenceOperation || operation is IInstanceReferenceOperation))
            {
                _report(Diagnostic.Create(
                    OwnershipRules.OwnershipCopy,
                    LocationOf(operation),
                    operation.Syntax.ToString()));
                return result;
            }
            if(operation is IInstanceReferenceOperation)
            {
                returnRef = _methodSymbolInfo._thisLevel;
                return result;
            }
            if(operation is IAssignmentOperation currentAssignment && _modelCache.IsOwnershipModelType(currentAssignment.Type))
            {
                if(currentAssignment is ISimpleAssignmentOperation reference && reference.IsRef)
                {
                    result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(currentAssignment.Value, out _, false));
                    return result;
                }
                result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(currentAssignment.Value, out _, true));
                if(IsDefaultValue(currentAssignment.Value))
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.OwnershipDefaultAssignment,
                        LocationOf(currentAssignment.Target),
                        currentAssignment.Target.Syntax.ToString()));
                }
                ISymbol? symbol = GetAssignmentTargetOwnershipSymbol(currentAssignment.Target);
                if (symbol != null)
                {
                    result.Add((symbol, currentAssignment, null));
                }
                return result;
            }
            if(operation is IObjectCreationOperation creationOperation && creationOperation.Constructor != null)
            {
                foreach(var arg in creationOperation.Arguments)
                {
                    result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(arg.Value, out RefKind kind, false));
                    CheckArgumentLevel(arg, kind);
                }
                ISymbol? symbol = GetOutSymbolFromMethodCall(creationOperation.Arguments, creationOperation.Constructor, operation, isReturnOrAssigned, out MethodSymbolInfo info);
                if(symbol != null)
                {
                    result.Add((symbol, creationOperation, null));
                }
                else if(info._outputOwnershipParm == null)
                {
                    returnRef = info._outputOwnershipKind;
                }
                if (creationOperation.Initializer != null)
                {
                    result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(creationOperation.Initializer, out _, false));
                }
                return result;
            }
            if(operation is IPropertyReferenceOperation property && property.Property.GetMethod  != null)
            {
                ISymbol? symbol = GetOutSymbolFromMethodCall(property.Arguments, property.Property.GetMethod, operation, isReturnOrAssigned, out MethodSymbolInfo info);
                if (property.Instance != null)
                {
                    result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(property.Instance, out RefKind kind, false));
                    if(RequiresStrongerLevel(kind, info._thisLevel))
                    {
                        ReportResultLevelMismatch(property.Instance, kind, info._thisLevel);
                    }
                }
                foreach (var arg in property.Arguments)
                {
                    result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(arg.Value, out RefKind kind, false));
                    CheckArgumentLevel(arg, kind);
                }
                if (symbol != null)
                {
                    result.Add((symbol, property, null));
                }
                else if(info._outputOwnershipParm == null)
                {
                    returnRef = info._outputOwnershipKind;
                }
                return result;
            }
            if(operation is IInvocationOperation currentInvocation)
            {
                if(_modelCache.IsDisposeMethod(currentInvocation.TargetMethod))
                {
                    ISymbol? symbol = GetAssignmentTargetOwnershipSymbol(currentInvocation.Instance);
                    if(symbol != null)
                    {
                        result.Add((symbol, null, currentInvocation));
                    }
                }
                else
                {
                    ISymbol? symbol = GetOutSymbolFromMethodCall(currentInvocation.Arguments, currentInvocation.TargetMethod, operation, isReturnOrAssigned, out MethodSymbolInfo info);
                    if (currentInvocation.Instance != null)
                    {
                        result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(currentInvocation.Instance, out RefKind kind, false));
                        if(RequiresStrongerLevel(kind, info._thisLevel))
                        {
                            ReportResultLevelMismatch(currentInvocation.Instance, kind, info._thisLevel);
                        }
                    }
                    foreach(var arg in currentInvocation.Arguments)
                    {
                        result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(arg.Value, out RefKind kind, false));
                        CheckArgumentLevel(arg, kind);
                    }
                    if(symbol != null)
                    {
                        result.Add((symbol, currentInvocation, null));
                    }
                    else if(info._outputOwnershipParm == null)
                    {
                        returnRef = info._outputOwnershipKind;
                    }
                }
                return result;
            }
            foreach(var child in operation.ChildOperations)
            {
                // A field read passes its own copy check through RAII0011; propagating the
                // value position into the receiver would blame the receiver instead of the read.
                bool childIsReturnOrAssigned = isReturnOrAssigned && operation is not IFieldReferenceOperation;
                result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(child, out _, childIsReturnOrAssigned));
            }
            return result;
        }

        private readonly Dictionary<BasicBlock, List<(ISymbol, IOperation?, IInvocationOperation?)>> _ownershipSymbolOperationInfo = new ();
        private List<(ISymbol ownershipSymbol, IOperation? assignment, IInvocationOperation? dispose)> GetAllOwnershipSymbolAssignmentOrDisposeOperation(BasicBlock block)
        {
            if (_ownershipSymbolOperationInfo.TryGetValue(block, out var result))
            {
                return result;
            }

            result = new ();
            foreach(var operation in block.Operations)
            {
                result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(operation, out _));
            }
            if (block.BranchValue != null)
            {
                // A ref return hands over a borrow, not a copy of the value, so only a
                // by-value return puts its expression in an owner slot.
                bool isReturn = !_methodSymbolInfo._method.ReturnsByRef
                    && !_methodSymbolInfo._method.ReturnsByRefReadonly
                    && _methodSymbolInfo._outputOwnershipType != null
                    && block.ConditionKind == ControlFlowConditionKind.None
                    && (block.FallThroughSuccessor?.Semantics ?? default) == ControlFlowBranchSemantics.Return;
                result.AddRange(GetAllOwnershipSymbolAssignmentOrDisposeOperation(block.BranchValue, out _, isReturn));
            }
            _ownershipSymbolOperationInfo[block] = result;
            return result;
        }




        private void CheckAllOwnershipSymbolReferenceOperation(IOperation operation, Dictionary<ISymbol, int> nestedLevelOfLocals, Dictionary<ISymbol, (IOperation, IInvocationOperation, int)> currentValidSymbolInfos)
        {
            if(IsInUnsafeContext(operation.Syntax))
            {
                return;
            }
            operation = Unwrap(operation);
            // The releasing dispose in a finally runs after the protected try region, so its
            // symbol is no longer registered there. The dispose itself is still the operation
            // that releases the symbol and is validated by the ownership-operation classifier.
            if (operation is IInvocationOperation disposeInvocation
                && OwnershipSymbolInfoOfRegion.Values.Any(valid => ReferenceEquals(valid.Item3, disposeInvocation)))
            {
                return;
            }
            // invoke method
            if (operation is IArgumentOperation argument)
            {
                if (argument.Parameter != null && argument.Parameter.RefKind == RefKind.Out)
                {
                    return;
                }
                if (argument.Parameter != null
                    && argument.Parameter.RefKind != RefKind.None
                    && argument.Parameter.RefKind != RefKind.Out
                    && _modelCache.IsOwnershipModelType(argument.Value.Type)
                    )
                {
                    CheckAllOwnershipSymbolReferenceOperation(argument.Value, nestedLevelOfLocals, currentValidSymbolInfos);
                    return;
                }
            }
            // ref rebind
            if (operation is ISimpleAssignmentOperation reference
                && reference.IsRef
                && _modelCache.IsOwnershipModelType(reference.Type)
            )
            {
                if (reference.Target is not ILocalReferenceOperation localTarget
                    || localTarget.Local.RefKind == RefKind.None
                    || !nestedLevelOfLocals.TryGetValue(localTarget.Local, out int level))
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.InvalidRefAssignmentTarget,
                        LocationOf(reference.Target),
                        reference.Target.Syntax.ToString()));
                    return;
                }
                var nested = new Dictionary<ISymbol, (IOperation, IInvocationOperation, int)>(currentValidSymbolInfos, SymbolEqualityComparer.Default);
                foreach(var kvp in currentValidSymbolInfos)
                {
                    if(kvp.Value.Item3 > level)
                    {
                        nested.Remove(kvp.Key);
                    }
                }
                currentValidSymbolInfos = nested;

                CheckAllOwnershipSymbolReferenceOperation(reference.Value, nestedLevelOfLocals, currentValidSymbolInfos);
                return;
            }
            if (operation is IAssignmentOperation assignment)
            {
                // The target is a write, not a reference source: its validity is checked by
                // GetAssignmentTargetOwnershipSymbol. Only the value is read here.
                CheckAllOwnershipSymbolReferenceOperation(assignment.Value, nestedLevelOfLocals, currentValidSymbolInfos);
                return;
            }
            // leaf node
            if (operation is ILocalReferenceOperation local
                && local.Local.RefKind == RefKind.None
                && _modelCache.IsOwnershipModelType(local.Type)
            )
            {
                if(!currentValidSymbolInfos.ContainsKey(local.Local))
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.InvalidRefSource,
                        LocationOf(local),
                        local.Local.Name));
                }
                return;
            }
            if(operation is IParameterReferenceOperation parameter
                && parameter.Parameter.RefKind == RefKind.Out
                && _modelCache.IsOwnershipModelType(parameter.Type)
            )
            {
                if(!currentValidSymbolInfos.ContainsKey(parameter.Parameter))
                {
                    _report(Diagnostic.Create(
                        OwnershipRules.InvalidRefSource,
                        LocationOf(parameter),
                        parameter.Parameter.Name));
                }
                return;
            }
            if (operation is IFieldReferenceOperation fieldReference
                && _modelCache.IsOwnershipModelType(fieldReference.Type))
            {
                _report(Diagnostic.Create(
                    OwnershipRules.InvalidRefSource,
                    LocationOf(fieldReference),
                    fieldReference.Field.Name));
            }
            if (operation is IPropertyReferenceOperation propertyReference
                && _modelCache.IsOwnershipModelType(propertyReference.Type)
                && OwnershipModel.IsAutoProperty(propertyReference.Property))
            {
                _report(Diagnostic.Create(
                    OwnershipRules.InvalidRefSource,
                    LocationOf(propertyReference),
                    propertyReference.Property.Name));
            }
            foreach (var child in operation.ChildOperations)
            {
                CheckAllOwnershipSymbolReferenceOperation(child, nestedLevelOfLocals, currentValidSymbolInfos);
            }
        }

        private (ISymbol, IOperation, IInvocationOperation)? GetOwnershipSymbolInfoOf(ControlFlowRegion region)
        {
            if(region.Kind != ControlFlowRegionKind.Try)
            {
                return null;
            }

            ControlFlowRegion tryRegion = region;
            if(region.EnclosingRegion?.Kind != ControlFlowRegionKind.TryAndFinally)
            {
                return null;
            }

            region = region.EnclosingRegion;
            ControlFlowRegion finallyRegion = region.NestedRegions.First(x => x.Kind == ControlFlowRegionKind.Finally);

            int finallyEntryBlockIndex = finallyRegion.FirstBlockOrdinal;
            if(finallyEntryBlockIndex < 0 || finallyEntryBlockIndex >= _graph.Blocks.Length)
            {
                return null;
            }

            BasicBlock finallyEntryBlock = _graph.Blocks[finallyEntryBlockIndex];
            var disposes = GetAllOwnershipSymbolAssignmentOrDisposeOperation(finallyEntryBlock);
            if(disposes.Count <= 0)
            {
                return null;
            }
            var firstOne = disposes[0];
            var operation = finallyEntryBlock.Operations.Length > 0 ? finallyEntryBlock.Operations[0] : finallyEntryBlock.BranchValue ?? throw new NullReferenceException(nameof(finallyEntryBlock.BranchValue));
            operation = Unwrap(operation);
            
            if (firstOne.dispose == null || firstOne.dispose != operation)
            {
                return null;
            }

            IOperation? assignment = null;
            for (int i = tryRegion.FirstBlockOrdinal; i <= tryRegion.LastBlockOrdinal; i++)
            {
                foreach (var block in _graph.Blocks[i].Predecessors.Where(x => x.EnteringRegions.Contains(region)).Select(x => x.Source))
                {
                    if (assignment != null || block.ConditionKind != ControlFlowConditionKind.None)
                    {
                        _report(Diagnostic.Create(
                            OwnershipRules.MultipleTryEntryPaths,
                            LocationOf(block.Operations.Length > 0 ? block.Operations[0] : block.BranchValue),
                            firstOne.ownershipSymbol.Name));
                        continue;
                    }

                    var assignments = GetAllOwnershipSymbolAssignmentOrDisposeOperation(block);
                    if (assignments.Count <= 0)
                    {
                        _report(Diagnostic.Create(
                            OwnershipRules.MultipleTryEntryPaths,
                            LocationOf(block.Operations.Length > 0 ? block.Operations[0] : block.BranchValue),
                            firstOne.ownershipSymbol.Name));
                        continue;
                    }
                    
                    var lastOne = assignments[assignments.Count - 1];
                    IOperation? lastOperation = block.Operations.Length > 0
                        ? Unwrap(block.Operations[block.Operations.Length - 1])
                        : block.BranchValue != null ? Unwrap(block.BranchValue) : null;
                    if (lastOne.assignment != lastOperation)
                    {
                        _report(Diagnostic.Create(
                            OwnershipRules.MultipleTryEntryPaths,
                            LocationOf(block.Operations.Length > 0 ? block.Operations[0] : block.BranchValue),
                            firstOne.ownershipSymbol.Name));
                        continue;
                    }

                    if (SymbolEqualityComparer.Default.Equals(lastOne.ownershipSymbol, firstOne.ownershipSymbol))
                    {
                        assignment = lastOne.assignment;
                        continue;
                    }
                }
            }

            if(assignment != null)
            {
                return (firstOne.ownershipSymbol, assignment, firstOne.dispose);
            }

            _report(Diagnostic.Create(
                OwnershipRules.InvalidDispose,
                LocationOf((IOperation?)firstOne.dispose),
                firstOne.ownershipSymbol.Name));
            return null;
        }
        private ReadOnlyDictionary<ControlFlowRegion, (ISymbol, IOperation, IInvocationOperation)>? _ownershipSymbolInfoOfRegion = null;

        private ReadOnlyDictionary<ControlFlowRegion, (ISymbol, IOperation, IInvocationOperation)> OwnershipSymbolInfoOfRegion
        {
            get
            {
                if(_ownershipSymbolInfoOfRegion != null)
                {
                    return _ownershipSymbolInfoOfRegion;
                }
                Dictionary<ControlFlowRegion, (ISymbol, IOperation, IInvocationOperation)> ownershipSymbolInfoOfRegion = new ();
                void Scan(ControlFlowRegion region)
                {
                    var info = GetOwnershipSymbolInfoOf(region);
                    if(info != null)
                    {
                        ownershipSymbolInfoOfRegion[region] = info.Value;
                    }
                    foreach(var child in region.NestedRegions)
                    {
                        Scan(child);
                    }
                }
                Scan(_graph.Root);
                return _ownershipSymbolInfoOfRegion = new (ownershipSymbolInfoOfRegion);
            }
        }

        private ReadOnlyDictionary<CaptureId, ISymbol>? _ownershipSymbolOfCaptureId = null;

        private ReadOnlyDictionary<CaptureId, ISymbol> OwnershipSymbolOfCaptureId
        {
            get
            {
                if(_ownershipSymbolOfCaptureId != null)
                {
                    return _ownershipSymbolOfCaptureId;
                }
                Dictionary<CaptureId, ISymbol> ownershipSymbolOfCaptureId = new Dictionary<CaptureId, ISymbol>();
                void scan(IOperation operation, CaptureId? id = null)
                {
                    // The first symbol found under a capture wins: an assignment yields its target
                    // before its value, so an argument local inside the value must not replace it.
                    if (id != null && ownershipSymbolOfCaptureId.ContainsKey(id.Value))
                    {
                        return;
                    }

                    CaptureId? current = id;
                    if(operation is IFlowCaptureOperation flowCapture)
                    {
                        current = flowCapture.Id;
                    }
                    foreach(var child in operation.ChildOperations)
                    {
                        scan(child, current);
                    }
                    if(id == null)
                    {
                        return;
                    }
                    if(operation is ILocalReferenceOperation local && local.Local.RefKind == RefKind.None)
                    {
                        ownershipSymbolOfCaptureId[id.Value] = local.Local;
                        return;
                    }
                    if(operation is IParameterReferenceOperation parameter && parameter.Parameter.RefKind == RefKind.Out)
                    {
                        ownershipSymbolOfCaptureId[id.Value] = parameter.Parameter;
                        return;
                    }
                }
                foreach(var block in _graph.Blocks)
                {
                    foreach(var operation in block.Operations)
                    {
                        scan(operation);
                    }
                    if(block.BranchValue != null)
                    {
                        scan(block.BranchValue);
                    }
                }
                return _ownershipSymbolOfCaptureId = new ReadOnlyDictionary<CaptureId, ISymbol>(ownershipSymbolOfCaptureId);
            }
        }

    }
}
