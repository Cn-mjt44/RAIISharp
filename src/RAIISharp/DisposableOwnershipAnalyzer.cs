using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using RAIISharp.Analysis;
using RAIISharp.Diagnostics;

namespace RAIISharp
{
    /// <summary>
    /// Rust-style ownership analysis of <c>ref struct</c>s that expose a parameterless <c>Dispose</c> method.
    /// </summary>
    /// <remarks>
    /// Every method body is inspected, wherever it lives, because an owned ref struct can be created,
    /// borrowed, moved and consumed from any method. Only symbols of that value type are tracked,
    /// and the state is propagated along the control flow graph of the body.
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DisposableOwnershipAnalyzer : DiagnosticAnalyzer
    {
        private readonly OwnershipModel cache = new();
        /// <inheritdoc />
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            ImmutableArray.Create(
                OwnershipRules.NoneRefInput,
                OwnershipRules.MultipleOwnershipOutputs,
                OwnershipRules.MixedOwnershipOutput,
                OwnershipRules.InvalidOwnershipRegion,
                OwnershipRules.InvalidOwnershipOperation,
                OwnershipRules.InvalidOutPosition,
                OwnershipRules.InvalidOwnershipTarget,
                OwnershipRules.OwnershipResultMismatch,
                OwnershipRules.UnassignedOwnershipResult,
                OwnershipRules.InvalidRefAssignmentTarget,
                OwnershipRules.InvalidRefSource,
                OwnershipRules.MultipleTryEntryPaths,
                OwnershipRules.InvalidDispose,
                OwnershipRules.InvalidOwnershipField,
                OwnershipRules.OwnershipDefaultAssignment,
                OwnershipRules.OwnershipCopy);

        /// <inheritdoc />
        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzePropertyInitializer, OperationKind.PropertyInitializer);
            context.RegisterOperationAction(AnalyzeFieldInitializer, OperationKind.FieldInitializer);
            context.RegisterOperationAction(AnalyzeParameterInitializer, OperationKind.ParameterInitializer);
            context.RegisterOperationAction(AnalyzeAttribute, OperationKind.Attribute);
            context.RegisterOperationAction(AnalyzeConstructorBody, OperationKind.ConstructorBody);
            context.RegisterOperationAction(AnalyzeMethodBody, OperationKind.MethodBody);
            context.RegisterOperationAction(AnalyzePropertyExpressionBodyBlock, OperationKind.Block);
            context.RegisterSymbolAction(AnalyzeTypeFields, SymbolKind.NamedType);
        }

        // ── 入口：为每个方法体建控制流图。────────────────────────────────────────────
        // CFG 把 if/switch/?:/&&/??/using 降级成块与区域，OwnershipWalker 按区域树验证
        // 释放 try 的形状，并在块内对所有权操作和引用源做结构检查（不做状态传播）。
        // 流程见 docs/ownership-analysis-workflow.md。
        // Create 只接受"根操作"（方法体 / 构造体 / 块……）。lambda 与局部函数的体已经有父级，
        // 必须使用图自带的子图工厂（见 OwnershipWalker.AnalysisAnonymousFunctionOperation
        // 与 AnalyzeRegion 中的局部函数分支）。


        private void AnalyzePropertyExpressionBodyBlock(OperationAnalysisContext context)
        {
            // A property/indexer-level expression body (e.g. "int P => expr;") is not
            // wrapped in IMethodBodyOperation by Roslyn; it surfaces as a root IBlockOperation
            // whose parent is null. Block-bodied and accessor-level expression-bodied accessors
            // are still received through AnalyzeMethodBody.
            if (context.Operation is not IBlockOperation block
                || block.Parent != null
                || context.ContainingSymbol is not IMethodSymbol method
                || method.MethodKind != MethodKind.PropertyGet
                || method.AssociatedSymbol is not IPropertySymbol)
            {
                return;
            }

            if (OwnershipWalker.IsInUnsafeContext(block.Syntax))
            {
                return;
            }

            var graph = ControlFlowGraph.Create(block);
            if (graph is null)
            {
                return;
            }

            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }
        private void AnalyzePropertyInitializer(OperationAnalysisContext context)
        {
            if (context.Operation is not IPropertyInitializerOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(body.Syntax))
            {
                return;
            }
            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }
        private void AnalyzeFieldInitializer(OperationAnalysisContext context)
        {
            if (context.Operation is not IFieldInitializerOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(body.Syntax))
            {
                return;
            }
            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }
        private void AnalyzeParameterInitializer(OperationAnalysisContext context)
        {
            if (context.Operation is not IParameterInitializerOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(body.Syntax))
            {
                return;
            }
            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }
        private void AnalyzeAttribute(OperationAnalysisContext context)
        {
            if (context.Operation is not IAttributeOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(body.Syntax))
            {
                return;
            }
            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }

        private void AnalyzeConstructorBody(OperationAnalysisContext context)
        {
            if (context.Operation is not IConstructorBodyOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(body.Syntax))
            {
                return;
            }
            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }
        private void AnalyzeMethodBody(OperationAnalysisContext context)
        {
            if (context.Operation is not IMethodBodyOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(body.Syntax))
            {
                return;
            }
            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic, graph, cache, method);
            walker.AnalyzeRegion();
        }
        // ── 字段声明：ref / ref readonly 字段不能借用被跟踪的值。──────────────────────
        // 原因：ref 字段把借用永久存进成员，而成员的生命周期不受被借用所有者的约束；
        //       成员只能"拥有"它持有的值，借用必须留在参数或局部变量的作用域里。
        // 说明：ref 字段本来只允许出现在 ref struct 中，因此这里不需要再看容器类型。
        private void AnalyzeTypeFields(SymbolAnalysisContext context)
        {
            if (context.Symbol is not INamedTypeSymbol type || !cache.IsOwnershipModelType(type))
            {
                return;
            }
            if (OwnershipWalker.IsInUnsafeContext(type))
            {
                return;
            }

            foreach (var member in type.GetMembers())
            {
                if (member is not IFieldSymbol field || !cache.IsOwnershipModelType(field.Type))
                {
                    continue;
                }

                // The Field symbol action does not receive implicitly declared backing fields, so
                // they are discovered here from the containing type's members.
                ISymbol symbol = field;
                if (field.IsImplicitlyDeclared)
                {
                    if(field.AssociatedSymbol is not IPropertySymbol props)
                    {
                        continue;
                    }
                    symbol = props;
                }
                
                var location = symbol.Locations.Length > 0 ? symbol.Locations[0] : Location.None;
                context.ReportDiagnostic(Diagnostic.Create(OwnershipRules.InvalidOwnershipField, location, symbol.Name));
            }
        }



    }
}
