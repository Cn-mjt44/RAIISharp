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
                OwnershipRules.RefLevelUpgraded,
                OwnershipRules.WholeValueCopied,
                OwnershipRules.BorrowedRefField,
                OwnershipRules.OwnedValueOutsideTry);

        /// <inheritdoc />
        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterOperationAction(AnalyzeMethodBody, OperationKind.MethodBody);
            context.RegisterSymbolAction(AnalyzeField, SymbolKind.Field);
        }

        // ── 步骤 0：建图（所有权分析的入口）。────────────────────────────────────────
        // 原因：建图把 if/switch/?:/&&/??/using 全部降级成块与边，OwnershipWalker 只需描述
        //       "单个操作对一个状态做了什么"，分支与合流交给图结构处理。
        //       流程总览见 docs/ownership-analysis-workflow.md。
        // CFG 事实：Create 只接受"根操作"（方法体 / 构造体 / 块……）。lambda 与局部函数的体已经
        //       有父级，不能再用 Create 建图，必须走图自带的子图工厂（见 walker 步骤 6 / 文档 P12）。
        private static void AnalyzeMethodBody(OperationAnalysisContext context)
        {
            if (context.Operation is not IMethodBodyOperation body || context.ContainingSymbol is not IMethodSymbol method)
            {
                return;
            }
            var walker = new OwnershipWalker(context.ReportDiagnostic);
            walker.AnalyzeMethod(body, method);
        }

        // ── 字段声明：ref / ref readonly 字段不能借用被跟踪的值。──────────────────────
        // 原因：ref 字段把借用永久存进成员，而成员的生命周期不受被借用所有者的约束；
        //       成员只能"拥有"它持有的值，借用必须留在参数或局部变量的作用域里。
        // 说明：ref 字段本来只允许出现在 ref struct 中，因此这里不需要再看容器类型。
        private static void AnalyzeField(SymbolAnalysisContext context)
        {
            if (context.Symbol is not IFieldSymbol field
                || field.RefKind == RefKind.None
                || !OwnershipModel.IsOwnershipModelType(field.Type))
            {
                return;
            }

            var location = field.Locations.Length > 0 ? field.Locations[0] : Location.None;
            context.ReportDiagnostic(Diagnostic.Create(OwnershipRules.BorrowedRefField, location, field.Name));
        }
    }
}
