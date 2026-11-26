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
    /// Rust-style ownership analysis of plain structs that implement <see cref="System.IDisposable"/>.
    /// </summary>
    /// <remarks>
    /// Every method body is inspected, wherever it lives, because a disposable struct can be created,
    /// borrowed, moved and consumed from any method. Only symbols of that value type are tracked,
    /// and the state is propagated along the control flow graph of the body.
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class DisposableOwnershipAnalyzer : DiagnosticAnalyzer
    {
        /// <inheritdoc />
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
            ImmutableArray.Create(
                OwnershipRules.UseAfterMove,
                OwnershipRules.PossibleUseAfterMove,
                OwnershipRules.ResourceLeak,
                OwnershipRules.PossibleResourceLeak,
                OwnershipRules.DoubleDispose,
                OwnershipRules.BorrowEscapes,
                OwnershipRules.BorrowConflict,
                OwnershipRules.BorrowedValueConsumed,
                OwnershipRules.OwnerOverwritten,
                OwnershipRules.MemberValueCopied,
                OwnershipRules.RefReturnSource,
                OwnershipRules.RefLevelUpgraded,
                OwnershipRules.WholeValueCopied);

        /// <inheritdoc />
        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeMethodBody, OperationKind.MethodBody);
        }

        // ── 步骤 0：过滤 + 建图（所有权分析的入口）。──────────────────────────────────
        // 原因：绝大多数方法体根本不碰可释放结构体，先用 MentionsOwnershipModel 挡掉，
        //       才不会为它们白白建图；建图本身则把 if/switch/?:/&&/??/using 全部降级成
        //       块与边，OwnershipWalker 只需描述"单个操作对一个状态做了什么"，
        //       分支与合流交给图结构处理。流程总览见 docs/ownership-analysis-workflow.md。
        // CFG 事实：Create 只接受"根操作"（方法体 / 构造体 / 块……）。lambda 与局部函数的体已经
        //       有父级，不能再用 Create 建图，必须走图自带的子图工厂（见 walker 步骤 6 / 文档 P12）。
        private static void AnalyzeMethodBody(OperationAnalysisContext context)
        {
            if (context.Operation is not IMethodBodyOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }

            // Building a graph for a body that cannot reach a tracked value is wasted work, and most
            // bodies never touch one.
            if (!MentionsOwnershipModel(method, body))
            {
                return;
            }

            var graph = ControlFlowGraph.Create(body, context.CancellationToken);
            
            if (graph is null)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic);
            walker.AnalyzeMethod(graph, body, method);
        }

        /// <summary>Whether a body can reach a value the ownership model tracks.</summary>
        /// <remarks>
        /// The signature decides for parameters, which own their value even when the body is empty, and
        /// every operation type decides for the rest: a reference, a field access or a conversion to a
        /// disposable struct carries that type.
        /// </remarks>
        private static bool MentionsOwnershipModel(IMethodSymbol method, IMethodBodyOperation body)
        {

            if(!method.IsStatic && OwnershipModel.IsOwnershipModelType(method.ContainingType))
            {
                return true;
            }

            foreach (var parameter in method.Parameters)
            {
                if (OwnershipModel.IsOwnershipModelType(parameter.Type))
                {
                    return true;
                }
            }

            var pending = new Stack<IOperation>();
            pending.Push(body);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (OwnershipModel.IsOwnershipModelType(current.Type))
                {
                    return true;
                }

                foreach (var child in current.ChildOperations)
                {
                    pending.Push(child);
                }
            }

            return false;
        }
    }
}
