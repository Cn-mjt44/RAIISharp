using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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
    /// Flow-sensitive ownership and borrow analysis for a single method body.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every method body is analyzed, wherever it is declared, and only symbols of ref structs that
    /// expose a parameterless <c>Dispose</c> method are tracked. Every such value has exactly one
    /// owner; assignments transfer ownership, members may only hold owners, and references form a
    /// strict level hierarchy. Unsafe code is exempt.
    /// </para>
    /// <para>
    /// The analysis runs over the Roslyn <see cref="ControlFlowGraph"/> of the body. A control flow
    /// graph is a set of basic blocks with explicit successor edges, which is what the ownership
    /// model needs: a merge point is a block with several predecessors, so the state of a program
    /// point is the join of the states its predecessors hand over, and a loop is a cycle that is
    /// iterated until its states stop changing. Branching constructs (<c>if</c>, <c>switch</c>,
    /// <c>?:</c>, <c>&amp;&amp;</c>, <c>??</c>, <c>using</c>) are already lowered into blocks, so the
    /// walker only has to describe what a single operation does to one state.
    /// </para>
    /// <para>
    /// The graph does not connect a <c>finally</c> region to anything: an edge that leaves the
    /// protected region instead lists the finally regions it has to run first. Replaying those
    /// regions on every edge is what makes a <c>using</c> disposal, a <c>try/finally</c> cleanup and
    /// a <c>lock</c> release happen exactly on the paths that leave the region, including
    /// <c>return</c> and <c>throw</c>. A <c>catch</c> and a <c>filter</c> have no predecessors at all,
    /// because exceptions are not edges; they start from the state the <c>try</c> region was entered
    /// with, because the exception may have interrupted the body at any point.
    /// </para>
    /// <para>
    /// Two passes run over a graph. The first one is silent and iterates to a fixpoint so that every
    /// block sees the states of all its predecessors. The second one walks the converged graph in
    /// block order and reports, because a diagnostic has to describe the final state of a program
    /// point and not one of the intermediate states of the iteration.
    /// </para>
    /// </remarks>
    internal sealed class OwnershipWalker
    {
        // ── 分析流程总览（详细说明见 docs/ownership-analysis-workflow.md）──────────────
        //   步骤 0  分析器入口               建控制流图
        //   步骤 1  AnalyzeMethod            方法级上下文 + 参数槽位 + 入口状态
        //   步骤 2  CollectLastUses          语法层预处理：最后用途
        //   步骤 3  AnalyzeGraph             单张图的运行环境：handler、capture、两遍调度
        //   步骤 4  RunFixpoint              静默迭代，直到每个块的入状态不再变化
        //   步骤 5  ReportGraph              在收敛状态上走第二遍并报告诊断
        //   步骤 6  AnalyzeNestedFunctions   递归分析 lambda 与局部函数的 CFG
        //   步骤 7  ReportLeaks              汇总泄漏，每个槽位只发一条诊断
        // 每一步的动机见对应方法上方的「步骤 N」注释；两遍分离是刻意的：
        // 诊断必须描述收敛后的最终状态，而不是不动点迭代中的中间状态。

        private readonly Action<Diagnostic> _report;
        private readonly Dictionary<ISymbol, SlotInfo> _slots = new Dictionary<ISymbol, SlotInfo>(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, int> _lastUse = new Dictionary<ISymbol, int>(SymbolEqualityComparer.Default);
        private readonly Dictionary<ISymbol, bool> _leaks = new Dictionary<ISymbol, bool>(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _escaped = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        private readonly HashSet<ISymbol> _usedSlots = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        private readonly Dictionary<ControlFlowRegion, HashSet<ISymbol>> _finallyReleases =
            new Dictionary<ControlFlowRegion, HashSet<ISymbol>>();
        private readonly Dictionary<SyntaxTree, List<TextSpan>> _unsafeSpans = new Dictionary<SyntaxTree, List<TextSpan>>();
        private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);

        private Dictionary<CaptureId, List<IOperation>> _captures = new Dictionary<CaptureId, List<IOperation>>();
        private Dictionary<ControlFlowRegion, List<OwnershipState>> _regionExits = new Dictionary<ControlFlowRegion, List<OwnershipState>>();
        private Dictionary<ControlFlowRegion, int> _lastExecutableBlocks = new Dictionary<ControlFlowRegion, int>();
        private ImmutableArray<HandlerEntry> _handlerEntries = ImmutableArray<HandlerEntry>.Empty;
        private ControlFlowGraph _graph = null!;

        private RefLevel _returnsLevel = RefLevel.Owner;
        private RefLevel _thisLevel = RefLevel.Ref;
        private INamedTypeSymbol? _containingType;

        private bool _silent;
        private bool _branchValueHandled;
        private BasicBlock? _currentBlock;
        private int _transferDepth;

        public OwnershipWalker(Action<Diagnostic> report)
        {
            _report = report;
        }

        // ── 步骤 1：建立方法级上下文，生成图的入口状态。──────────────────────────────
        // 原因：返回级别（ref / ref readonly）与 this 级别决定后续所有读写、返回、成员写入
        //       的判定；除 out 外的 owner 参数进入方法时确实持有资源，所以先放进入口状态，
        //       这样"从头到尾没被消费的 owner"才能在方法出口被判定为泄漏。
        // CFG 事实：graph 由调用方用 ControlFlowGraph.Create(body) 建好传进来；body 仍要保留，
        //       因为"最后用途"的源码位置与嵌套函数体只能从操作树取——CFG 已经把它们降级掉了。
        /// <summary>Analyzes one method body.</summary>
        /// <remarks>
        /// Establishes the per-method context first: the level of the return value, the level of <c>this</c>
        /// and the containing type used to recognise own-instance fields. Every parameter becomes a slot,
        /// and the ones that already own a value on entry (everything except <c>out</c>) start out
        /// holding it, so an owner that is never consumed is reported as a leak.
        /// </remarks>
        public void AnalyzeMethod(IMethodBodyOperation body, IMethodSymbol method)
        {
            

            var graph = ControlFlowGraph.Create(body);
            
            if (graph is null)
            {
                return;
            }
            // ReturnsByRef and ReturnsByRefReadonly are mutually exclusive, so test them in turn:
            // `ref` only sets the former, and `ref readonly` only sets the latter.
            _returnsLevel = method.ReturnsByRef
                ? RefLevel.Ref
                : method.ReturnsByRefReadonly ? RefLevel.ReadOnlyRef : RefLevel.Owner;
            _containingType = method.ContainingType;
            _thisLevel = DetermineThisLevel(method);
            
            var entry = new OwnershipState();
            foreach (var parameter in method.Parameters)
            {
                var parameterInfo = Register(parameter);
                if (parameterInfo is not null
                    && parameterInfo.IsOwnershipModelType
                    && parameterInfo.Level == RefLevel.Owner
                    && parameter.RefKind != RefKind.Out)
                {
                    entry.Slots[parameter] = new SlotStatus();
                }
            }

            var bodyOperation = body.BlockBody ?? body.ExpressionBody;
            if (bodyOperation is not null)
            {
                CollectLastUses(bodyOperation);
                CollectEscapes(bodyOperation);
            }

            AnalyzeGraph(graph, entry);
            ReportLeaks();
        }

        // ── 步骤 2b：记录"会离开方法"的值。────────────────────────────────────────────
        // 原因：被移交出去的值由调用方负责释放，因此不再要求它出现在 try/finally 里。
        //       移交有三种形态：按值返回、把值按值传给别的方法（所有权随之转移）、写入 out 参数
        //       由调用方接收（后者按参数声明判断，不必在此收集）。
        /// <summary>Records the values the method hands to its caller or another method.</summary>
        /// <remarks>
        /// A nested function is analyzed as a body of its own, so its own returns and arguments are
        /// not collected here: the values of this body are what the try rule can see.
        /// </remarks>
        private void CollectEscapes(IOperation operation)
        {
            if (operation is IAnonymousFunctionOperation || operation is ILocalFunctionOperation)
            {
                return;
            }

            if (_returnsLevel == RefLevel.Owner && operation is IReturnOperation { ReturnedValue: { } returned })
            {
                Remember(returned);
            }
            else if (operation is IArgumentOperation argument
                && (argument.Parameter?.RefKind ?? RefKind.None) == RefKind.None)
            {
                Remember(argument.Value);
            }

            foreach (var child in operation.ChildOperations)
            {
                CollectEscapes(child);
            }

            void Remember(IOperation value)
            {
                var slot = GetSlotRoot(value);
                if (slot is not null)
                {
                    _escaped.Add(slot);
                }
            }
        }

        // `this` is an input parameter like any other: in a struct it is a reference by default and a
        // read-only reference in a readonly member or readonly struct. A constructor owns the instance
        // it initializes, `Dispose` owns what it releases, and a class instance is a heap object that
        // owns its fields, so all of them stay owners.
        private static RefLevel DetermineThisLevel(IMethodSymbol method)
        {
            if (method.MethodKind == MethodKind.Constructor
                || method.MethodKind == MethodKind.StaticConstructor
                || method.ContainingType is not { TypeKind: TypeKind.Struct }
                || OwnershipModel.IsDisposeMethod(method)
            )
            {
                return RefLevel.Owner;
            }

            if (method.IsReadOnly || method.ContainingType.IsReadOnly)
            {
                return RefLevel.ReadOnlyRef;
            }

            return RefLevel.Ref;
        }

        // ── 步骤 2a：记录每个变量的最后一次语法使用。──────────────────────────────────
        // 原因：借用的活跃度按"借用者最后一次使用"近似——借用一结束 owner 立刻恢复可写，
        //       而不是拖到作用域末尾；在操作树（而非 CFG）上收集，才能覆盖 CFG 降级掉的
        //       语法结构并拿到每个构造的原始源码位置。
        /// <summary>Records the last syntactic use of every variable.</summary>
        /// <remarks>
        /// Borrow liveness is approximated this way: a borrow ends at its borrower's last use, so the
        /// owner becomes writable again right after that point instead of at the end of the scope. The
        /// walk runs over the operation tree, so positions are known for every construct, including the
        /// ones the control flow graph lowers away.
        /// </remarks>
        private void CollectLastUses(IOperation operation)
        {
            if (operation is ILocalReferenceOperation local)
            {
                Record(local.Local);
            }
            else if (operation is IParameterReferenceOperation parameter)
            {
                Record(parameter.Parameter);
            }

            foreach (var child in operation.ChildOperations)
            {
                CollectLastUses(child);
            }

            void Record(ISymbol symbol)
            {
                var position = operation.Syntax.SpanStart;
                if (!_lastUse.TryGetValue(symbol, out var existing) || existing < position)
                {
                    _lastUse[symbol] = position;
                }
            }
        }

        // ── 步骤 3：单张控制流图的分析容器。────────────────────────────────────────────
        // 原因：保存/恢复上下文是因为 lambda、局部函数各有自己的 CFG 与上下文，嵌套调用
        //       必须能还原外层状态；先收集 handler 入口与 flow capture，再以 _silent=true
        //       跑不动点、_silent=false 跑报告遍，保证"迭代期不报、收敛后才报"这条铁律。
        /// <summary>Runs the silent fixpoint and the reporting pass over one control flow graph.</summary>
        /// <remarks>
        /// A lambda and a local function become hidden members with a graph of their own, so the graph
        /// being analyzed is part of the context that has to be saved across the nested call.
        /// </remarks>
        private void AnalyzeGraph(ControlFlowGraph graph, OwnershipState entry)
        {
            var previousGraph = _graph;
            var previousCaptures = _captures;
            var previousRegionExits = _regionExits;
            var previousLastExecutable = _lastExecutableBlocks;
            var previousHandlers = _handlerEntries;
            var previousSilent = _silent;

            _graph = graph;
            _captures = new Dictionary<CaptureId, List<IOperation>>();
            _regionExits = new Dictionary<ControlFlowRegion, List<OwnershipState>>();
            _lastExecutableBlocks = new Dictionary<ControlFlowRegion, int>();
            _handlerEntries = CollectHandlerEntries(graph);

            CollectCaptures(graph);

            _silent = true;
            var states = RunFixpoint(graph, entry);
            _silent = false;

            ReportGraph(graph, states);

            _graph = previousGraph;
            _captures = previousCaptures;
            _regionExits = previousRegionExits;
            _lastExecutableBlocks = previousLastExecutable;
            _handlerEntries = previousHandlers;
            _silent = previousSilent;

            AnalyzeNestedFunctions(graph);
        }

        // ── 步骤 6：递归分析本方法体内声明的 lambda 与局部函数。────────────────────────
        // 原因：它们不在外层图里（图只保留 lambda 符号、按区域列出局部函数），必须从
        //       持有它们的图取各自的子图，用继承来的上下文独立分析；闭包捕获的逃逸
        //       已在步骤 2c 报告，这里只关心闭包体自身的正确性。
        // CFG 事实：嵌套函数体已经有父级，ControlFlowGraph.Create(block) 会抛
        //       ArgumentException；只能从"持有它的图"取子图（文档 P12）。
        /// <summary>Analyzes every lambda and local function declared in a body.</summary>
        /// <remarks>
        /// Neither is part of the graph of the enclosing body: the graph only keeps the symbol of a
        /// lambda and lists local functions per region. Both are handed back by the graph that owns
        /// them, which is also the graph whose context they inherit.
        /// </remarks>
        private void AnalyzeNestedFunctions(ControlFlowGraph graph)
        {
            foreach (var region in EnumerateRegions(graph.Root))
            {
                foreach (var localFunction in region.LocalFunctions)
                {
                    AnalyzeClosure(graph.GetLocalFunctionControlFlowGraph(localFunction));
                }
            }

            foreach (var anonymousFunction in CollectAnonymousFunctions(graph))
            {
                AnalyzeClosure(graph.GetAnonymousFunctionControlFlowGraph(anonymousFunction));
            }
        }

        private static IEnumerable<ControlFlowRegion> EnumerateRegions(ControlFlowRegion region)
        {
            yield return region;

            foreach (var nested in region.NestedRegions)
            {
                foreach (var descendant in EnumerateRegions(nested))
                {
                    yield return descendant;
                }
            }
        }

        private static List<IFlowAnonymousFunctionOperation> CollectAnonymousFunctions(ControlFlowGraph graph)
        {
            var functions = new List<IFlowAnonymousFunctionOperation>();
            foreach (var block in graph.Blocks)
            {
                foreach (var operation in block.Operations)
                {
                    Scan(operation);
                }

                if (block.BranchValue is not null)
                {
                    Scan(block.BranchValue);
                }
            }

            return functions;

            void Scan(IOperation operation)
            {
                var pending = new Stack<IOperation>();
                pending.Push(operation);

                while (pending.Count > 0)
                {
                    var current = pending.Pop();
                    if (current is IFlowAnonymousFunctionOperation anonymous)
                    {
                        functions.Add(anonymous);
                    }

                    foreach (var child in current.ChildOperations)
                    {
                        pending.Push(child);
                    }
                }
            }
        }

        // ── 步骤 4：静默不动点迭代（第一遍，不产生任何诊断）。─────────────────────────
        // 原因：一个块必须看到所有前驱交出的状态，所以反复重放直到状态不再变化；
        //       状态格有限，普通方法体远早收敛，预算 8×块数+16 只是病态代码的兜底。
        //       try 首块把「进入 try 时的状态」交给 handler——异常可能在块内任意点发生。
        /// <summary>Repeats the transfer function until the state of every block is stable.</summary>
        /// <remarks>
        /// A block is reprocessed whenever a predecessor hands it a state it has not seen yet. The
        /// budget bounds the work on pathological bodies; the state lattice is finite, so an ordinary
        /// body converges long before it is exhausted.
        /// </remarks>
        private OwnershipState?[] RunFixpoint(ControlFlowGraph graph, OwnershipState entry)
        {
            var blocks = graph.Blocks;
            var states = new OwnershipState?[blocks.Length];
            // CFG 事实：入口块的 Kind 是 Entry。这里按 Kind 查找而不是假设"下标 0 是入口"，
            // 块序只是实现细节（文档 5.3）。
            var entryBlock = FindEntryBlock(graph);
            if (entryBlock is null)
            {
                return states;
            }

            states[entryBlock.Ordinal] = entry;

            // 用 worklist 而不是反复扫描 Predecessors：finally / catch / filter 块本来就没有前驱，
            // 靠前驱驱动永远走不到它们（文档 P1 / P4）。
            var pending = new Queue<int>();
            pending.Enqueue(entryBlock.Ordinal);
            var budget = 8 * blocks.Length + 16;

            while (pending.Count > 0 && budget-- > 0)
            {
                var ordinal = pending.Dequeue();
                if (states[ordinal] is not { } incoming)
                {
                    continue;
                }

                var entryState = incoming.Clone();
                var state = incoming.Clone();
                WalkBlock(blocks[ordinal], ref state);

                Transfer(state, blocks[ordinal].FallThroughSuccessor);
                Transfer(state, blocks[ordinal].ConditionalSuccessor);

                foreach (var handler in _handlerEntries)
                {
                    if (handler.TryOrdinal == ordinal)
                    {
                        Join(states, handler.HandlerOrdinal, entryState.Clone(), pending);
                    }
                }
            }

            return states;

            void Transfer(OwnershipState current, ControlFlowBranch? edge)
            {
                if (edge?.Destination is not { } destination)
                {
                    return;
                }

                Join(states, destination.Ordinal, ApplyEdge(edge, current), pending);
            }
        }

        private static void Join(OwnershipState?[] states, int ordinal, OwnershipState incoming, Queue<int> pending)
        {
            if (states[ordinal] is not { } existing)
            {
                states[ordinal] = incoming;
                pending.Enqueue(ordinal);
                return;
            }

            var joined = OwnershipState.Join(existing, incoming);
            if (joined.EquivalentTo(existing))
            {
                return;
            }

            states[ordinal] = joined;
            pending.Enqueue(ordinal);
        }

        // ── 步骤 5：在收敛状态上按块序走第二遍并报告（_silent=false）。─────────────────
        // 原因：诊断必须描述程序点的最终状态而非迭代中间态。泄漏在三类程序点采集：
        //       突然退出的边（该路径确实丢弃 → 确定泄漏）、变量生命周期结束（join 各条
        //       离开路径 → 只在部分路径释放则为可能泄漏）、方法出口（兜底）。
        /// <summary>Walks the converged graph once and reports what the states say.</summary>
        /// <remarks>
        /// Leaks are collected from three kinds of program point: a path that abandons the method
        /// abruptly, the end of a variable's lifetime, and the exit itself. The first is definite
        /// because that path really does drop the value, while the second joins every path that leaves
        /// the scope, so a value that is disposed on only some of them is reported as a possible leak.
        /// </remarks>
        private void ReportGraph(ControlFlowGraph graph, OwnershipState?[] states)
        {
            // CFG 事实：finally 块没有入边，states 里没有它们的状态；它们已经在 ApplyEdge 重放时
            // 执行过，这里必须跳过，否则会拿一个空状态再走一遍 finally（文档 P1）。
            foreach (var block in graph.Blocks)
            {
                if (states[block.Ordinal] is not { } incoming || !ExecutesInRegion(block, null))
                {
                    continue;
                }

                var state = incoming.Clone();
                WalkBlock(block, ref state);

                var fallThrough = block.FallThroughSuccessor;
                if (fallThrough is not null)
                {
                    CompleteEdge(block, fallThrough, state);
                }

                var conditional = block.ConditionalSuccessor;
                if (conditional is not null)
                {
                    CompleteEdge(block, conditional, state);
                }
            }

            foreach (var pair in _regionExits)
            {
                var joined = JoinAll(pair.Value);
                if (joined is not null)
                {
                    CheckLeaks(joined, pair.Key.Locals);
                }
            }

            var exit = FindExitBlock(graph);
            if (exit is not null && states[exit.Ordinal] is { } exitState)
            {
                CheckLeaks(exitState, locals: null);
            }
        }

        private OwnershipState CompleteEdge(BasicBlock block, ControlFlowBranch edge, OwnershipState state)
        {
            var result = ApplyEdge(edge, state);
            if (!_silent)
            {
                NoteEdge(block, edge, result);
            }

            return result;
        }

        // CFG 事实：一条边带三个区域列表——FinallyRegions（到达目标前必须执行）、LeavingRegions
        // （本条边离开的区域，由内向外）、EnteringRegions（进入的区域）。本分析只用前两个：
        // finally 决定清理，LeavingRegions 决定哪些局部变量的生命周期在此结束。
        /// <summary>Records the leak and lifetime facts one edge carries.</summary>
        private void NoteEdge(BasicBlock block, ControlFlowBranch edge, OwnershipState result)
        {
            if (IsAbruptExit(block, edge))
            {
                CheckLeaks(result, locals: null);
            }

            foreach (var region in edge.LeavingRegions)
            {
                if (region.Kind != ControlFlowRegionKind.LocalLifetime)
                {
                    continue;
                }

                if (!_regionExits.TryGetValue(region, out var exits))
                {
                    exits = new List<OwnershipState>();
                    _regionExits.Add(region, exits);
                }

                exits.Add(result);
            }
        }

        /// <summary>Applies the cleanups an edge owes before control reaches its destination.</summary>
        /// <remarks>
        /// A finally region is run in order of nesting, and a <c>throw</c> has no destination at all, so
        /// the finallys it unwinds are collected from the regions enclosing the block instead of from
        /// the edge.
        /// </remarks>
        private OwnershipState ApplyEdge(ControlFlowBranch edge, OwnershipState state)
        {
            var result = state.Clone();

            // FinallyRegions 已按执行顺序给出（内层在前，实测 [Finally@5, Finally@6]），照序重放即可。
            foreach (var region in edge.FinallyRegions)
            {
                result = RunRegion(region, result);
            }

            // CFG 事实：throw 边的 Destination 为 null，而且 Roslyn 不会为它预填 FinallyRegions，
            // 所以异常路径上的 finally 只能沿外层区域链自己找（文档 P3）。
            if (edge.Destination is null && edge.Semantics == ControlFlowBranchSemantics.Throw)
            {
                result = RunEnclosingFinallys(edge.Source, result);
            }

            return result;
        }

        // 沿 EnclosingRegion 链向上：Try 的父区域 TryAndFinally 里才有同级的 Finally 兄弟。
        // 由内向外重放，保证 b.Dispose() 先于 a.Dispose()（文档 P3）。
        /// <summary>Runs the finally regions a throw from this block unwinds.</summary>
        private OwnershipState RunEnclosingFinallys(BasicBlock block, OwnershipState state)
        {
            var result = state;
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind != ControlFlowRegionKind.Try)
                {
                    continue;
                }

                var enclosing = region.EnclosingRegion;
                if (enclosing is null || enclosing.Kind != ControlFlowRegionKind.TryAndFinally)
                {
                    continue;
                }

                var finallyRegion = FindNestedRegion(enclosing, ControlFlowRegionKind.Finally);
                if (finallyRegion is not null)
                {
                    result = RunRegion(finallyRegion, result);
                }
            }

            return result;
        }

        /// <summary>Executes a detached region, such as a finally, as a subroutine.</summary>
        /// <remarks>
        /// The region is a small graph of its own: it is entered at its first block and whatever leaves
        /// it becomes its result. A nested finally region is not walked here, because the edges that
        /// leave it list it like any other finally.
        /// </remarks>
        private OwnershipState RunRegion(ControlFlowRegion region, OwnershipState input)
        {
            // CFG 事实：finally 区在图中是"孤岛"——没有任何边指向它，只在离开保护区的边的
            // FinallyRegions 里被列出。所以这里把它当子程序执行：从 FirstBlockOrdinal 进入，
            // 任何离开该区的状态就是它的结果（文档 P1）。
            var blocks = _graph.Blocks;
            var local = new Dictionary<int, OwnershipState>();
            var pending = new Queue<int>();
            var exits = new List<OwnershipState>();

            local[region.FirstBlockOrdinal] = input.Clone();
            pending.Enqueue(region.FirstBlockOrdinal);

            var budget = 8 * (region.LastBlockOrdinal - region.FirstBlockOrdinal + 1) + 8;
            while (pending.Count > 0 && budget-- > 0)
            {
                var ordinal = pending.Dequeue();
                if (!local.TryGetValue(ordinal, out var incoming))
                {
                    continue;
                }

                var block = blocks[ordinal];
                if (!ExecutesInRegion(block, region))
                {
                    continue;
                }

                var state = incoming.Clone();
                WalkBlock(block, ref state);

                Transfer(block.FallThroughSuccessor);
                Transfer(block.ConditionalSuccessor);

                void Transfer(ControlFlowBranch? edge)
                {
                    if (edge is null)
                    {
                        return;
                    }

                    var result = CompleteEdge(block, edge, state);
                    if (edge.Destination is not { } destination || !ExecutesInRegion(destination, region))
                    {
                        exits.Add(result);
                        return;
                    }

                    if (local.TryGetValue(destination.Ordinal, out var existing))
                    {
                        var joined = OwnershipState.Join(existing, result);
                        if (joined.EquivalentTo(existing))
                        {
                            return;
                        }

                        local[destination.Ordinal] = joined;
                    }
                    else
                    {
                        local[destination.Ordinal] = result;
                    }

                    pending.Enqueue(destination.Ordinal);
                }
            }

            return JoinAll(exits) ?? input;
        }

        private static OwnershipState? JoinAll(List<OwnershipState> states)
        {
            OwnershipState? result = null;
            foreach (var state in states)
            {
                result = result is null ? state : OwnershipState.Join(result, state);
            }

            return result;
        }

        /// <summary>Visits one operation and updates the ownership state in place.</summary>
        /// <remarks>
        /// <para>
        /// Only the operations that carry ownership semantics appear here. Everything that decides
        /// which code runs next is expressed as blocks and edges by the control flow graph, so this
        /// method never forks a state; the merge points do that.
        /// </para>
        /// <para>
        /// The cases are grouped by their effect: ownership transfer, read checks, exits, nested
        /// functions, and operations that cannot reach an owner at all.
        /// </para>
        /// </remarks>
        private void Analyze(IOperation operation, ref OwnershipState state)
        {
            switch (operation)
            {
                // Sequencing: these nodes only run their children in order and never change a slot
                // themselves.
                case IExpressionStatementOperation statement:
                    Analyze(statement.Operation, ref state);
                    return;

                // Ownership transfer: writing a slot moves the source into it, and passing a value
                // without a ref modifier moves it to the callee.
                case ISimpleAssignmentOperation assignment:
                    AnalyzeAssignment(assignment, ref state);
                    return;

                case IInvocationOperation invocation:
                    AnalyzeInvocation(invocation, ref state);
                    return;

                case IObjectCreationOperation creation:
                    foreach (var argument in creation.Arguments)
                    {
                        AnalyzeArgument(argument, ref state);
                    }

                    if (creation.Initializer is not null)
                    {
                        Analyze(creation.Initializer, ref state);
                    }

                    return;

                // Read checks: these only report "already moved" or "borrowed"; they never mutate
                // the state, because reading an owner does not consume it.
                case ILocalReferenceOperation localReference:
                    CheckRead(localReference.Local, localReference.Syntax.GetLocation(), ref state);
                    return;

                case IParameterReferenceOperation parameterReference:
                    CheckRead(parameterReference.Parameter, parameterReference.Syntax.GetLocation(), ref state);
                    return;

                case IFieldReferenceOperation fieldReference:
                    AnalyzeFieldRead(fieldReference, ref state);
                    return;

                // A flow capture stores the value in the temporary a lowered conditional, coalesce,
                // initializer or `using` reads it back from. Capturing is a move into that temporary, not
                // a use, so it is analysed as a transfer source; the read-back is where a use shows up.

                // CFG 事实：`using (d)` 把 d 捕获进临时变量，再由 finally 里的 Dispose 读回，
                // 捕获本身不是"使用"，否则 using 会被误报（文档 P5）。
                case IFlowCaptureOperation capture:
                    AnalyzeTransferSource(capture.Value, ref state);
                    return;

                // A flow capture is the temporary a lowered conditional, coalesce or initializer reads
                // its value back from, so a capture reference is a read of the slot it captured. The
                // captured expression itself is analyzed where it is captured.
                case IFlowCaptureReferenceOperation captureReference:
                    var capturedSlot = GetCaptureRoot(captureReference, depth: 0);
                    if (capturedSlot is not null)
                    {
                        CheckRead(capturedSlot, captureReference.Syntax.GetLocation(), ref state);
                    }

                    return;

                // The graph keeps a yield return as an operation and lifts its value into the branch,
                // so the move happens here and the branch value is skipped.
                case IReturnOperation returnOperation when returnOperation.Kind == OperationKind.YieldReturn:
                    if (returnOperation.ReturnedValue is not null)
                    {
                        AnalyzeTransferSource(returnOperation.ReturnedValue, ref state);
                        MoveValue(returnOperation.ReturnedValue, returnOperation.ReturnedValue.Syntax.GetLocation(), ref state);
                    }

                    _branchValueHandled = true;
                    return;

                case IReturnOperation _:
                    _branchValueHandled = true;
                    return;

                // A nested function is a graph of its own and is analyzed once, from its own body.
                case IAnonymousFunctionOperation _:
                case ILocalFunctionOperation _:
                    return;

                // Cannot reach an owned value, so there is nothing to check. `_ = value` is a move and
                // is handled by the assignment case above; the discard it targets is inert.
                case INameOfOperation:
                case ITypeOfOperation:
                case ISizeOfOperation:
                case IDefaultValueOperation:
                case IDiscardOperation:
                case ILiteralOperation:
                case IEmptyOperation:
                case IEndOperation:
                    return;

                // Anything not listed above is treated as transparent: visit the children in source
                // order and let the cases that do know the semantics decide what to do.
                default:
                    foreach (var child in operation.ChildOperations)
                    {
                        Analyze(child, ref state);
                    }

                    return;
            }
        }

        /// <summary>Introduces one declared variable.</summary>
        /// <remarks>
        /// A <c>ref</c> declarator only aliases an existing slot, so it binds a borrow instead of taking
        /// ownership. Any other declarator consumes its initializer, but it only becomes an owner when the
        /// initializer actually carries a value; a reference or an opaque member read leaves it unowned.
        /// The graph lowers a declaration into an implicit assignment whose syntax is the declarator
        /// itself, which is how a declaration is told apart from a later write.
        /// </remarks>
        private void AnalyzeDeclarator(ISimpleAssignmentOperation assignment, ILocalSymbol local, ref OwnershipState state)
        {
            var info = Register(local);
            if (info is null)
            {
                return;
            }

            var value = assignment.Value;

            if (local.IsRef)
            {
                var target = local.RefKind == RefKind.Ref ? RefLevel.Ref : RefLevel.ReadOnlyRef;
                BindRef(local, value, target, assignment.Syntax.GetLocation(), ref state);
                return;
            }

            AnalyzeTransferSource(value, ref state);
            MoveValue(value, value.Syntax.GetLocation(), ref state);

            if (!info.IsOwnershipModelType || !TakesOwnership(value, state))
            {
                // A borrowed or opaque value never becomes an owner; the slot stays empty.
                return;
            }

            state.Slots[local] = new SlotStatus();
            info.LeakChecked = true;
        }

        // CFG 事实：声明被降级成隐式赋值，Syntax.Kind() 分别是 VariableDeclarator、
        // SingleVariableDesignation（解构）、CatchDeclaration（catch 变量）（文档 P7）。
        private static bool IsDeclarator(ISimpleAssignmentOperation assignment)
        {
            switch (assignment.Syntax.Kind())
            {
                case SyntaxKind.VariableDeclarator:
                case SyntaxKind.CatchDeclaration:
                case SyntaxKind.SingleVariableDesignation:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Binds a reference to the slot it points at.</summary>
        /// <remarks>
        /// Two rules are enforced here: a reference may only be bound at its own level or lower (owner >
        /// reference > read-only reference), and a reference needs the owner to be free of other borrows.
        /// The alias records its root so later operations keep working on the owned slot.
        /// </remarks>
        private void BindRef(ISymbol borrower, IOperation referent, RefLevel target, Location location, ref OwnershipState state)
        {
            var slot = GetSlotRoot(referent);
            if (slot is null)
            {
                return;
            }

            var root = ResolveRoot(slot);
            if (!_slots.TryGetValue(root, out var info) || !info.IsOwnershipModelType)
            {
                // Aliases of untracked values are simply not followed.
                _slots[borrower].Root = root;
                return;
            }

            var sourceLevel = LevelOf(slot) ?? target;
            if (sourceLevel < target)
            {
                // An upgrade is impossible, so the alias is dropped instead of cascading.
                Report(OwnershipRules.RefLevelUpgraded, location, info.Name, Describe(sourceLevel), Describe(target));
                _slots.Remove(borrower);
                return;
            }

            var conflicts = HasLiveBorrow(root, referent.Syntax.Span.End, state, mutableOnly: target == RefLevel.ReadOnlyRef, except: borrower);
            if (conflicts)
            {
                // The tree is already broken; stop tracking this owner to avoid cascading reports.
                Report(OwnershipRules.BorrowConflict, location, info.Name);
                if (!info.IsField)
                {
                    state.Slots.Remove(root);
                }

                _slots[borrower].Root = root;
                return;
            }

            Analyze(referent, ref state);
            state.Borrows.Add(new Borrow(root, borrower, target == RefLevel.Ref));
            _slots[borrower].Root = root;
        }

        /// <summary>Routes an assignment by what it writes to.</summary>
        /// <remarks>
        /// Anything that is not a plain local or parameter receives a moved value: member and element
        /// writes hand ownership over to the container. A whole disposable value may only land in an
        /// owner slot, so a reference target is rejected before any transfer happens.
        /// </remarks>
        private void AnalyzeAssignment(ISimpleAssignmentOperation assignment, ref OwnershipState state)
        {
            if (assignment.Target is ILocalReferenceOperation declared && IsDeclarator(assignment))
            {
                AnalyzeDeclarator(assignment, declared.Local, ref state);
                return;
            }

            // `r = ref other` only rebinds an alias. Rebinding a reference parameter is a no-op for the
            // model, because the parameter already stands for the slot it was passed.
            if (assignment.IsRef)
            {
                if (assignment.Target is ILocalReferenceOperation refLocal && refLocal.Local.IsRef)
                {
                    ReleaseBorrow(refLocal.Local, ref state);
                    var target = refLocal.Local.RefKind == RefKind.Ref ? RefLevel.Ref : RefLevel.ReadOnlyRef;
                    BindRef(refLocal.Local, assignment.Value, target, assignment.Syntax.GetLocation(), ref state);
                }

                return;
            }

            AnalyzeTransferSource(assignment.Value, ref state);

            if (RejectsWholeValueCopied(assignment, ref state))
            {
                return;
            }

            switch (assignment.Target)
            {
                case IFieldReferenceOperation fieldReference:
                    AnalyzeFieldTarget(fieldReference, ref state);
                    if (IsBorrowSource(assignment.Value, state))
                    {
                        Report(OwnershipRules.BorrowEscapes, assignment.Value.Syntax.GetLocation(), DescribeSource(assignment.Value, state));
                    }

                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    SetFieldOwned(fieldReference, ref state);
                    return;

                case IPropertyReferenceOperation property:
                    Analyze(property, ref state);
                    if (IsBorrowSource(assignment.Value, state))
                    {
                        Report(OwnershipRules.BorrowEscapes, assignment.Value.Syntax.GetLocation(), DescribeSource(assignment.Value, state));
                    }

                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    return;

                case IArrayElementReferenceOperation element:
                    Analyze(element, ref state);
                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    return;

                case IDiscardOperation:
                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    return;

                case ILocalReferenceOperation targetLocal when targetLocal.Local.IsRef:
                    // A whole write through a `ref` local is the copy reported above; a non-disposable
                    // value carries no ownership and needs no further tracking.
                    return;

                case ILocalReferenceOperation targetLocal:
                    Overwrite(targetLocal.Local, assignment.Target.Syntax.GetLocation(), ref state);
                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    SetOwned(targetLocal.Local, assignment.Value, ref state);
                    return;

                case IParameterReferenceOperation targetParameter:
                    Overwrite(targetParameter.Parameter, assignment.Target.Syntax.GetLocation(), ref state);
                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    if (targetParameter.Parameter.RefKind == RefKind.None
                        || targetParameter.Parameter.RefKind == RefKind.Out)
                    {
                        SetOwned(targetParameter.Parameter, assignment.Value, ref state);
                    }

                    return;

                default:
                    Analyze(assignment.Target, ref state);
                    MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
                    return;
            }
        }

        /// <summary>Rejects giving a whole disposable value to storage that is only a reference.</summary>
        /// <remarks>
        /// Assigning a whole disposable struct is a copy, so the destination must be an owner slot. A
        /// reference may be rebound with <c>ref</c> and may write members that carry no ownership, but it
        /// can never take a whole value; unsafe code remains the documented escape hatch.
        /// </remarks>
        private bool RejectsWholeValueCopied(ISimpleAssignmentOperation assignment, ref OwnershipState state)
        {
            if (!OwnershipModel.IsOwnershipModelType(assignment.Value.Type))
            {
                return false;
            }

            var level = GetAssignmentTargetLevel(assignment.Target);
            if (level is not RefLevel targetLevel || targetLevel == RefLevel.Owner)
            {
                return false;
            }

            if (targetLevel < RefLevel.Ref)
            {
                // A read-only destination is reported as a level upgrade by the target handler instead.
                return false;
            }

            Report(OwnershipRules.WholeValueCopied, assignment.Target.Syntax.GetLocation(), DescribeTarget(assignment.Target), Describe(targetLevel));
            MoveValue(assignment.Value, assignment.Value.Syntax.GetLocation(), ref state);
            return true;
        }

        /// <summary>Access level of the storage an assignment writes to.</summary>
        /// <remarks>
        /// Only an owner slot may take a whole value: locals and by-value/out parameters own what they
        /// hold, while <c>ref</c> variables, <c>this</c> and members reached through them are references.
        /// Static storage owns its value.
        /// </remarks>
        private RefLevel? GetAssignmentTargetLevel(IOperation target)
        {
            switch (target)
            {
                case ILocalReferenceOperation local when local.Local.IsRef:
                    return local.Local.RefKind == RefKind.Ref ? RefLevel.Ref : RefLevel.ReadOnlyRef;

                case ILocalReferenceOperation _:
                    return RefLevel.Owner;

                case IParameterReferenceOperation parameter:
                    return ParameterLevel(parameter.Parameter);

                case IInstanceReferenceOperation _:
                    return _thisLevel;

                case IFieldReferenceOperation field:
                    if (field.Field.IsStatic)
                    {
                        return RefLevel.Owner;
                    }

                    if (IsOwnInstanceField(field))
                    {
                        return field.Field.IsReadOnly ? RefLevel.ReadOnlyRef : _thisLevel;
                    }

                    return GetReceiverLevel(field.Instance);

                case IPropertyReferenceOperation property:
                    if (property.Property.IsStatic)
                    {
                        return RefLevel.Owner;
                    }

                    if (property.Instance is null || property.Instance.Kind == OperationKind.InstanceReference)
                    {
                        return _thisLevel;
                    }

                    return GetReceiverLevel(property.Instance);

                case IArrayElementReferenceOperation element:
                    return GetReceiverLevel(element.ArrayReference);

                default:
                    return null;
            }
        }

        /// <summary>Level of the symbol a member access goes through, or <c>null</c> when untracked.</summary>
        /// <remarks>
        /// A member is never reachable above the level of the symbol it belongs to, so the chain is walked
        /// down to the local, parameter or <c>this</c> that actually names the storage.
        /// </remarks>
        private RefLevel? GetReceiverLevel(IOperation? receiver)
        {
            var current = receiver;
            while (current is not null)
            {
                switch (current)
                {
                    case IConversionOperation conversion:
                        current = conversion.Operand;
                        continue;
                    case IParenthesizedOperation parenthesized:
                        current = parenthesized.Operand;
                        continue;
                    case IInstanceReferenceOperation _:
                        return _thisLevel;
                    case IFieldReferenceOperation field when field.Instance is not null:
                        if (field.Field.IsReadOnly)
                        {
                            return RefLevel.ReadOnlyRef;
                        }

                        current = field.Instance;
                        continue;
                    case IPropertyReferenceOperation property when property.Instance is not null:
                        current = property.Instance;
                        continue;
                    case IArrayElementReferenceOperation element:
                        current = element.ArrayReference;
                        continue;
                    default:
                        var slot = GetSlotRoot(current);
                        return slot is not null && _slots.TryGetValue(slot, out var info) ? info.Level : (RefLevel?)null;
                }
            }

            return null;
        }

        private string DescribeTarget(IOperation target)
        {
            switch (target)
            {
                case IInstanceReferenceOperation _:
                    return "this";
                case IFieldReferenceOperation field:
                    return field.Field.Name;
                case IPropertyReferenceOperation property:
                    return property.Property.Name;
            }

            var slot = GetSlotRoot(target);
            if (slot is not null && _slots.TryGetValue(slot, out var info))
            {
                return info.Name;
            }

            return target.Syntax.ToString();
        }

        /// <summary>Checks the value that an assignment is about to discard.</summary>
        /// <remarks>
        /// Dropping an owner without disposing it is a leak, so it is reported at the write.
        /// </remarks>
        private void Overwrite(ISymbol slot, Location location, ref OwnershipState state)
        {
            if (!state.Slots.TryGetValue(slot, out var status))
            {
                return;
            }

            if (status.Moved == MoveStatus.Owned && status.Disposed == MoveStatus.Owned
                && _slots.TryGetValue(slot, out var info))
            {
                Report(OwnershipRules.OwnerOverwritten, location, info.Name);
            }
        }

        /// <summary>Analyzes a call.</summary>
        /// <remarks>
        /// <c>Dispose</c> is special-cased as consumption of its receiver. Everything else visits the
        /// receiver and then the arguments, which is the order in which their side effects happen.
        /// </remarks>
        private void AnalyzeInvocation(IInvocationOperation invocation, ref OwnershipState state)
        {
            if (IsDisposeCall(invocation))
            {
                var receiver = invocation.Instance;
                if (receiver is null)
                {
                    return;
                }

                var slot = GetSlotRoot(receiver);
                if (slot is null)
                {
                    Analyze(receiver, ref state);
                    return;
                }

                Consume(slot, invocation.Syntax.GetLocation(), ref state);
                return;
            }

            if (invocation.Instance is not null)
            {
                Analyze(invocation.Instance, ref state);
            }

            foreach (var argument in invocation.Arguments)
            {
                AnalyzeArgument(argument, ref state);
            }
        }

        /// <summary>Applies the parameter's declared level to the argument.</summary>
        /// <remarks>
        /// The signature is the whole contract: <c>out</c> produces a new owner, <c>ref</c> is a
        /// reference, <c>in</c> / <c>ref readonly</c> is a read-only reference, and no modifier moves the
        /// value to the callee.
        /// </remarks>
        private void AnalyzeArgument(IArgumentOperation argument, ref OwnershipState state)
        {
            var parameter = argument.Parameter;
            var refKind = parameter?.RefKind ?? RefKind.None;

            switch (refKind)
            {
                case RefKind.Out:
                    AnalyzeTransferSource(argument.Value, ref state);
                    HandleOutArgument(argument, ref state);
                    return;

                case RefKind.Ref:
                    Analyze(argument.Value, ref state);
                    EnforceArgumentLevel(argument, RefLevel.Ref, ref state);
                    return;

                case RefKind.In:
                case RefKind.RefReadOnlyParameter:
                    Analyze(argument.Value, ref state);
                    EnforceArgumentLevel(argument, RefLevel.ReadOnlyRef, ref state);
                    return;

                default:
                    // No modifier means the callee takes ownership of the argument.
                    AnalyzeTransferSource(argument.Value, ref state);
                    MoveValue(argument.Value, argument.Value.Syntax.GetLocation(), ref state);
                    return;
            }
        }

        /// <summary>Rejects passing a weaker reference where a stronger one is expected.</summary>
        /// <remarks>
        /// Passing an owner as <c>ref</c> or <c>in</c> is a valid downgrade; passing a read-only view as
        /// <c>ref</c> is not.
        /// </remarks>
        private void EnforceArgumentLevel(IArgumentOperation argument, RefLevel required, ref OwnershipState state)
        {
            var slot = GetSlotRoot(argument.Value);
            if (slot is null)
            {
                return;
            }

            var root = ResolveRoot(slot);
            if (!_slots.TryGetValue(root, out var info) || !info.IsOwnershipModelType)
            {
                return;
            }

            var actual = LevelOf(slot) ?? required;
            if (actual < required)
            {
                Report(OwnershipRules.RefLevelUpgraded, argument.Value.Syntax.GetLocation(), info.Name, Describe(actual), Describe(required));
            }
        }

        /// <summary>Handles the destination of an <c>out</c> argument.</summary>
        /// <remarks>
        /// <c>out var</c> declares a brand new owner, while passing an existing slot drops the value it
        /// held and makes it own the produced one.
        /// </remarks>
        private void HandleOutArgument(IArgumentOperation argument, ref OwnershipState state)
        {
            var declared = GetDeclaredLocal(argument.Value);
            if (declared is not null)
            {
                var declaredInfo = Register(declared);
                if (declaredInfo is not null && declaredInfo.IsOwnershipModelType)
                {
                    state.Slots[declared] = new SlotStatus();
                    declaredInfo.LeakChecked = true;
                }

                return;
            }

            var slot = GetSlotRoot(argument.Value);
            if (slot is null)
            {
                return;
            }

            var root = ResolveRoot(slot);
            if (!_slots.TryGetValue(root, out var info) || !info.IsOwnershipModelType)
            {
                return;
            }

            if (LevelOf(slot) != RefLevel.Owner)
            {
                Report(OwnershipRules.BorrowedValueConsumed, argument.Value.Syntax.GetLocation(), info.Name);
                return;
            }

            Overwrite(root, argument.Value.Syntax.GetLocation(), ref state);
            state.Slots[root] = new SlotStatus();
        }

        /// <summary>Handles the value of a <c>return</c>.</summary>
        /// <remarks>
        /// The graph lifts the returned value into the branch that leaves the block, so it arrives here
        /// instead of as an operation. A by-value return moves the value to the caller, while a <c>ref</c>
        /// return only lends it and consumes nothing.
        /// </remarks>
        private void AnalyzeReturnValue(IOperation value, ref OwnershipState state)
        {
            AnalyzeTransferSource(value, ref state);

            if (_returnsLevel == RefLevel.Owner)
            {
                MoveValue(value, value.Syntax.GetLocation(), ref state);
            }
        }

        /// <summary>Analyzes the body of a lambda or local function.</summary>
        /// <remarks>
        /// A closure becomes a hidden member, so it is walked as a graph of its own with a fresh
        /// context: no enclosing state, no parameters, and a read-only <c>this</c> for a struct member.
        /// A tracked ref struct cannot be captured, so nothing of the surrounding method leaks in.
        /// </remarks>
        private void AnalyzeClosure(ControlFlowGraph nested)
        {
            if (_silent || nested is null)
            {
                return;
            }

            var savedThisLevel = _thisLevel;
            var savedReturnsLevel = _returnsLevel;

            // A struct member cannot capture `this`, so falling back to a read-only view is safe there.
            // A class lambda keeps the instance it captures, which owns its fields.
            if (_containingType is { TypeKind: TypeKind.Struct })
            {
                _thisLevel = RefLevel.ReadOnlyRef;
            }

            _returnsLevel = RefLevel.Owner;

            try
            {
                AnalyzeGraph(nested, new OwnershipState());
            }
            finally
            {
                _thisLevel = savedThisLevel;
                _returnsLevel = savedReturnsLevel;
            }
        }

        /// <summary>Consumes the source of a transfer and marks it moved.</summary>
        /// <remarks>
        /// The guards run in a fixed order so that one mistake yields one diagnostic: member copies are
        /// rejected outright, references cannot transfer what they do not own, a live borrow blocks the
        /// transfer, and only then is the slot marked moved.
        /// </remarks>
        private void MoveValue(IOperation value, Location location, ref OwnershipState state)
        {
            // Members own their resource, so copying a disposable struct instance out of any
            // member duplicates ownership, whichever object the member belongs to.
            if (TryGetMemberCopySource(value, out var memberName))
            {
                Report(OwnershipRules.MemberValueCopied, location, memberName);
                return;
            }

            var slot = GetSlotRoot(value);
            if (slot is null)
            {
                return;
            }

            Register(slot);
            var root = ResolveRoot(slot);
            if (!_slots.TryGetValue(root, out var info) || !info.IsOwnershipModelType)
            {
                return;
            }

            if (info.IsField)
            {
                Report(OwnershipRules.MemberValueCopied, location, info.Name);
                return;
            }

            if (LevelOf(slot) != RefLevel.Owner)
            {
                Report(OwnershipRules.BorrowedValueConsumed, location, info.Name);
                if (!info.IsField)
                {
                    state.Slots.Remove(root);
                }

                return;
            }

            var conflicts = HasLiveBorrow(root, location.SourceSpan.Start, state, mutableOnly: false, except: null);
            if (conflicts)
            {
                Report(OwnershipRules.BorrowConflict, location, info.Name);
                state.Slots.Remove(root);
                return;
            }

            if (!state.Slots.TryGetValue(root, out var status))
            {
                return;
            }

            if (status.Disposed == MoveStatus.Moved || status.Moved == MoveStatus.Moved)
            {
                Report(OwnershipRules.UseAfterMove, location, info.Name);
            }
            else if (status.Moved == MoveStatus.MaybeMoved)
            {
                Report(OwnershipRules.PossibleUseAfterMove, location, info.Name);
            }

            status.Moved = MoveStatus.Moved;
        }

        /// <summary>Disposes a value.</summary>
        /// <remarks>
        /// Disposal is a write, so reference level or higher is enough, while transferring ownership stays
        /// owner-only. It records the disposal separately from a transfer so a second dispose is
        /// reported as a double free rather than as a use after move.
        /// </remarks>
        private void Consume(ISymbol slot, Location location, ref OwnershipState state)
        {
            Register(slot);
            var root = ResolveRoot(slot);
            if (!_slots.TryGetValue(root, out var info) || !info.IsOwnershipModelType)
            {
                return;
            }

            // Disposing is a write, so a mutable reference may consume; only a read-only view may not.
            if (LevelOf(slot) < RefLevel.Ref)
            {
                Report(OwnershipRules.BorrowedValueConsumed, location, info.Name);
                if (!info.IsField)
                {
                    state.Slots.Remove(root);
                }

                return;
            }

            var conflicts = HasLiveBorrow(root, location.SourceSpan.Start, state, mutableOnly: false, except: null);
            if (conflicts)
            {
                Report(OwnershipRules.BorrowConflict, location, info.Name);
                if (!info.IsField)
                {
                    state.Slots.Remove(root);
                }

                return;
            }

            if (!state.Slots.TryGetValue(root, out var status))
            {
                status = new SlotStatus();
                state.Slots[root] = status;
            }

            if (status.Disposed == MoveStatus.Moved)
            {
                Report(OwnershipRules.DoubleDispose, location, info.Name);
            }
            else if (status.Moved == MoveStatus.Moved)
            {
                Report(OwnershipRules.UseAfterMove, location, info.Name);
            }
            else if (status.Moved == MoveStatus.MaybeMoved || status.Disposed == MoveStatus.MaybeMoved)
            {
                Report(OwnershipRules.PossibleUseAfterMove, location, info.Name);
            }

            status.Moved = MoveStatus.Moved;
            status.Disposed = MoveStatus.Moved;
        }

        /// <summary>Validates reading a slot.</summary>
        /// <remarks>
        /// A read is only rejected when the value was already moved, or when an exclusive mutable reference
        /// is still live. Reading through a read-only reference never conflicts.
        /// </remarks>
        private void CheckRead(ISymbol symbol, Location location, ref OwnershipState state)
        {
            var info = Register(symbol);
            if (info is null)
            {
                return;
            }

            var root = ResolveRoot(symbol);
            if (!_slots.TryGetValue(root, out var rootInfo) || !rootInfo.IsOwnershipModelType)
            {
                return;
            }

            if (HasLiveBorrow(root, location.SourceSpan.Start, state, mutableOnly: true, except: symbol))
            {
                Report(OwnershipRules.BorrowConflict, location, rootInfo.Name);
                return;
            }

            if (!state.Slots.TryGetValue(root, out var status))
            {
                RequireReleasingTry(symbol, location);
                return;
            }

            if (status.Moved == MoveStatus.Moved)
            {
                Report(OwnershipRules.UseAfterMove, location, info.Name);
                return;
            }

            if (status.Moved == MoveStatus.MaybeMoved)
            {
                Report(OwnershipRules.PossibleUseAfterMove, location, info.Name);
            }

            RequireReleasingTry(symbol, location);
        }

        // ── try/finally 约束：持有值的每一次使用都必须在"会释放它的 try"内。──────────────
        // 原因：释放写在 try 之后的普通语句里时，任何异常都会跳过释放，资源就漏了。把使用
        //       放进 try、把释放放进配对的 finally，才在每条异常路径上都成立。
        // 豁免：值被移交出方法（返回、按值传参、写入 out 参数）时由调用方负责，不再要求 try；
        //       只做 Dispose 而从不读取的值也不需要 try（不存在"被跳过的使用"）。
        /// <summary>Requires a read of an owned value to sit inside a try that releases it.</summary>
        /// <remarks>
        /// Only owner-level locals and parameters are constrained: a field is owned by the instance,
        /// which outlives the method, and a reference never owns what it points at. The set of values
        /// with at least one read is remembered so the leak rule stays silent for them and reports at
        /// the use site instead.
        /// </remarks>
        private void RequireReleasingTry(ISymbol symbol, Location location)
        {
            var root = ResolveRoot(symbol);
            if (!_slots.TryGetValue(root, out var info) || !info.IsOwnershipModelType || info.IsField)
            {
                return;
            }

            if (info.Level != RefLevel.Owner)
            {
                return;
            }

            // Unsafe code is exempt everywhere, so a use inside it neither reports nor suppresses the
            // leak rule: the value is still unowned as far as the safe code around it is concerned.
            if (_transferDepth > 0 || IsMovedOut(root) || IsInUnsafeContext(location))
            {
                return;
            }

            _usedSlots.Add(root);
            if (IsInsideReleasingTry(root))
            {
                return;
            }

            Report(OwnershipRules.OwnedValueOutsideTry, location, info.Name);
        }

        /// <summary>Analyzes the source of a transfer, which hands the obligation to the destination.</summary>
        /// <remarks>
        /// A move is not a use: the destination takes over the obligation to release the value, and the
        /// source can no longer be disposed, so requiring a releasing try around the move itself would be
        /// unsatisfiable. Reads nested in the moved expression are covered by the same reasoning.
        /// </remarks>
        private void AnalyzeTransferSource(IOperation value, ref OwnershipState state)
        {
            _transferDepth++;
            try
            {
                Analyze(value, ref state);
            }
            finally
            {
                _transferDepth--;
            }
        }

        /// <summary>Whether the value leaves the method instead of being released here.</summary>
        private bool IsMovedOut(ISymbol root)
        {
            if (_escaped.Contains(root))
            {
                return true;
            }

            // An `out` parameter exists to hand a value to the caller, so whatever it holds is theirs.
            return root is IParameterSymbol parameter && parameter.RefKind == RefKind.Out;
        }

        /// <summary>Whether the current block sits inside a try whose finally releases the value.</summary>
        private bool IsInsideReleasingTry(ISymbol root)
        {
            if (_currentBlock is null)
            {
                return false;
            }

            // CFG 事实：try 体所在的块，其 EnclosingRegion 链上是 Try → TryAndFinally；配对的
            // Finally 是 TryAndFinally 的兄弟区域，不会出现在这条链上，所以从 Try 反过来找。
            for (var region = _currentBlock.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind != ControlFlowRegionKind.Try)
                {
                    continue;
                }

                var enclosing = region.EnclosingRegion;
                if (enclosing is null || enclosing.Kind != ControlFlowRegionKind.TryAndFinally)
                {
                    continue;
                }

                var finallyRegion = FindNestedRegion(enclosing, ControlFlowRegionKind.Finally);
                if (finallyRegion is not null && FinallyReleases(finallyRegion, root))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether a finally region releases the value on every path through it.</summary>
        /// <remarks>
        /// The region is a detached subgraph, so it is inspected statically: walk it from its first
        /// block, stop at every block that disposes the value, and check that no path reaches an exit
        /// without passing one. A conditional dispose therefore does not count as a release.
        /// </remarks>
        private bool FinallyReleases(ControlFlowRegion finallyRegion, ISymbol root)
        {
            if (!_finallyReleases.TryGetValue(finallyRegion, out var released))
            {
                released = CollectFinallyReleases(finallyRegion);
                _finallyReleases.Add(finallyRegion, released);
            }

            return released.Contains(root);
        }

        private HashSet<ISymbol> CollectFinallyReleases(ControlFlowRegion finallyRegion)
        {
            var disposers = new Dictionary<int, HashSet<ISymbol>>();
            var candidates = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

            foreach (var block in _graph.Blocks)
            {
                if (!IsInRegion(block, finallyRegion))
                {
                    continue;
                }

                foreach (var operation in block.Operations)
                {
                    // CFG 事实：块里的语句包成 ExpressionStatement，Dispose 调用是它内部的那个操作。
                    var invocation = operation is IExpressionStatementOperation statement
                        ? statement.Operation as IInvocationOperation
                        : operation as IInvocationOperation;

                    if (invocation is null || !IsDisposeCall(invocation))
                    {
                        continue;
                    }

                    var slot = GetSlotRoot(invocation.Instance);
                    if (slot is null)
                    {
                        continue;
                    }

                    var disposed = ResolveRoot(slot);
                    candidates.Add(disposed);

                    if (!disposers.TryGetValue(block.Ordinal, out var set))
                    {
                        set = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                        disposers.Add(block.Ordinal, set);
                    }

                    set.Add(disposed);
                }
            }

            var released = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var candidate in candidates)
            {
                if (AllPathsDispose(finallyRegion, disposers, candidate))
                {
                    released.Add(candidate);
                }
            }

            return released;
        }

        private bool AllPathsDispose(ControlFlowRegion finallyRegion, Dictionary<int, HashSet<ISymbol>> disposers, ISymbol slot)
        {
            var visited = new HashSet<int>();
            var pending = new Stack<int>();
            pending.Push(finallyRegion.FirstBlockOrdinal);

            while (pending.Count > 0)
            {
                var ordinal = pending.Pop();
                if (!visited.Add(ordinal))
                {
                    continue;
                }

                if (disposers.TryGetValue(ordinal, out var set) && set.Contains(slot))
                {
                    continue;
                }

                foreach (var branch in Branches(_graph.Blocks[ordinal]))
                {
                    if (branch.Destination is null || !IsInRegion(branch.Destination, finallyRegion))
                    {
                        return false;
                    }

                    pending.Push(branch.Destination.Ordinal);
                }
            }

            return true;
        }

        private static IEnumerable<ControlFlowBranch> Branches(BasicBlock block)
        {
            if (block.FallThroughSuccessor is { } fallThrough)
            {
                yield return fallThrough;
            }

            if (block.ConditionalSuccessor is { } conditional)
            {
                yield return conditional;
            }
        }

        private static bool IsInRegion(BasicBlock block, ControlFlowRegion region)
        {
            for (var current = block.EnclosingRegion; current is not null; current = current.EnclosingRegion)
            {
                if (ReferenceEquals(current, region))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Analyzes reading a field.</summary>
        /// <remarks>
        /// Only fields of the analyzed instance are tracked; a field reached through another object is
        /// opaque, because that object owns it.
        /// </remarks>
        private void AnalyzeFieldRead(IFieldReferenceOperation fieldReference, ref OwnershipState state)
        {
            if (fieldReference.Instance is not null)
            {
                Analyze(fieldReference.Instance, ref state);
            }

            if (!IsOwnInstanceField(fieldReference))
            {
                return;
            }

            var info = Register(fieldReference.Field);
            if (info is null || !info.IsOwnershipModelType)
            {
                return;
            }

            CheckRead(fieldReference.Field, fieldReference.Syntax.GetLocation(), ref state);
        }

        // Assignment targets are not reads, so only the receiver expression is analysed.
        /// <summary>Analyzes a field used as an assignment target.</summary>
        /// <remarks>
        /// Writing a member is a write, so it needs reference level. A member reached through a fresh
        /// instance, such as the one an object initializer writes into, is not a slot of this instance
        /// and is left alone.
        /// </remarks>
        private void AnalyzeFieldTarget(IFieldReferenceOperation fieldReference, ref OwnershipState state)
        {
            if (fieldReference.Instance is not null)
            {
                Analyze(fieldReference.Instance, ref state);
            }

            if (!IsOwnInstanceField(fieldReference))
            {
                return;
            }

            var info = Register(fieldReference.Field);
            if (info is null || !info.IsOwnershipModelType)
            {
                return;
            }

            // The write is allowed only at the level of `this` at this point in the body.
            var level = GetAssignmentTargetLevel(fieldReference) ?? info.Level;
            if (level < RefLevel.Ref)
            {
                Report(
                    OwnershipRules.RefLevelUpgraded,
                    fieldReference.Syntax.GetLocation(),
                    info.Name,
                    Describe(level),
                    Describe(RefLevel.Ref));
            }
        }

        /// <summary>Marks a field as owning the value just written into it.</summary>
        private void SetFieldOwned(IFieldReferenceOperation fieldReference, ref OwnershipState state)
        {
            if (!IsOwnInstanceField(fieldReference))
            {
                return;
            }

            var info = Register(fieldReference.Field);
            if (info is null || !info.IsOwnershipModelType)
            {
                return;
            }

            var level = GetAssignmentTargetLevel(fieldReference) ?? info.Level;
            if (level < RefLevel.Ref)
            {
                return;
            }

            state.Slots[fieldReference.Field] = new SlotStatus();
        }

        private static bool IsOwnInstanceField(IFieldReferenceOperation fieldReference) =>
            fieldReference.Instance is null || fieldReference.Instance.Kind == OperationKind.InstanceReference;

        /// <summary>Marks a slot as owning the value just written into it.</summary>
        /// <remarks>
        /// Only a value that actually carries ownership makes the slot an owner. The iteration variable
        /// of a <c>foreach</c> and an assignment that produces nothing ownable are written the same way a
        /// new resource is, but they leave the slot as it was.
        /// </remarks>
        private void SetOwned(ISymbol slot, IOperation value, ref OwnershipState state)
        {
            if (!_slots.TryGetValue(slot, out var info) || !info.IsOwnershipModelType || info.Level != RefLevel.Owner)
            {
                return;
            }

            // CFG 事实：foreach 的元素赋值是 x = (SD)current，值是一次 Conversion；不能因为"写入的
            // 类型可释放"就建立 owner，必须看值本身是否真的携带所有权（文档 P9）。
            if (!TakesOwnership(value, state))
            {
                return;
            }

            state.Slots[slot] = new SlotStatus();
        }

        /// <summary>Drops the borrow held by a reference local before it is rebound.</summary>
        private void ReleaseBorrow(ISymbol borrower, ref OwnershipState state)
        {
            state.Borrows.RemoveAll(borrow => SymbolEqualityComparer.Default.Equals(borrow.Borrower, borrower));
        }

        /// <summary>Follows reference aliases to the slot that actually owns the value.</summary>
        /// <remarks>
        /// The guard also stops a rebound alias cycle from looping forever.
        /// </remarks>
        private ISymbol ResolveRoot(ISymbol symbol)
        {
            var current = symbol;
            for (var guard = 0; guard < 32; guard++)
            {
                if (!_slots.TryGetValue(current, out var info) || info.Root is null)
                {
                    return current;
                }

                current = info.Root;
            }

            return current;
        }

        /// <summary>Whether a borrow of the owner is still live at the given position.</summary>
        /// <remarks>
        /// A borrow is live until its last use, so a position past that use no longer conflicts. A mutable
        /// reference conflicts with everything, a read-only one only with writes.
        /// </remarks>
        private bool HasLiveBorrow(ISymbol owner, int position, OwnershipState state, bool mutableOnly, ISymbol? except)
        {
            foreach (var borrow in state.Borrows)
            {
                if (!SymbolEqualityComparer.Default.Equals(borrow.Owner, owner))
                {
                    continue;
                }

                if (except is not null && SymbolEqualityComparer.Default.Equals(borrow.Borrower, except))
                {
                    continue;
                }

                if (mutableOnly && !borrow.IsMutable)
                {
                    continue;
                }

                if (!_lastUse.TryGetValue(borrow.Borrower, out var lastUse) || lastUse > position)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether the value is reached through a reference rather than owning anything itself.</summary>
        private bool IsBorrowSource(IOperation value, OwnershipState state)
        {
            var slot = GetSlotRoot(value);
            return slot is not null && _slots.TryGetValue(slot, out var info) && info.Root is not null;
        }

        // A slot owns its initializer when the initializer creates a resource or takes one over
        // from another owner. Values read from members or from borrowed parameters stay borrowed.
        /// <summary>Whether an initializer hands ownership to the declared variable.</summary>
        /// <remarks>
        /// A fresh object or a value read from another owner does; a member read or a reference does not,
        /// so the variable stays unowned and is not leak-checked. A lowered conditional hands over
        /// whatever the branch it took captured, which is an owner when any branch is.
        /// </remarks>
        private bool TakesOwnership(IOperation value, OwnershipState state)
        {
            var current = value;
            while (true)
            {
                switch (current)
                {
                    case IConversionOperation conversion:
                        current = conversion.Operand;
                        continue;
                    case IParenthesizedOperation parenthesized:
                        current = parenthesized.Operand;
                        continue;
                    case IObjectCreationOperation:
                    case IInvocationOperation:
                    case IArrayCreationOperation:
                    case IWithOperation:
                    case IInstanceReferenceOperation:
                        return true;
                    case IFlowCaptureReferenceOperation captureReference:
                        foreach (var captured in ResolveCaptures(captureReference))
                        {
                            if (TakesOwnership(captured, state))
                            {
                                return true;
                            }
                        }

                        return false;
                    case IFieldReferenceOperation:
                    case IPropertyReferenceOperation:
                    case IDefaultValueOperation:
                        return false;
                }

                var slot = GetSlotRoot(current);
                if (slot is null)
                {
                    return false;
                }

                var root = ResolveRoot(slot);
                return LevelOf(slot) == RefLevel.Owner && state.Slots.ContainsKey(root);
            }
        }

        /// <summary>Detects copying an owning struct out of a member.</summary>
        /// <remarks>
        /// Members own their value, so producing a second owning variable from one would duplicate
        /// ownership; the value has to be moved in place or disposed there.
        /// </remarks>
        private static bool TryGetMemberCopySource(IOperation value, out string memberName)
        {
            var current = value;
            while (true)
            {
                switch (current)
                {
                    case IConversionOperation conversion:
                        current = conversion.Operand;
                        continue;
                    case IParenthesizedOperation parenthesized:
                        current = parenthesized.Operand;
                        continue;
                    case IFieldReferenceOperation fieldReference when OwnershipModel.IsOwnershipModelType(fieldReference.Field.Type):
                        memberName = fieldReference.Field.Name;
                        return true;
                    default:
                        memberName = string.Empty;
                        return false;
                }
            }
        }

        /// <summary>Maps an expression to the variable it is read from, if any.</summary>
        /// <remarks>
        /// Only locals, parameters and this-instance fields are slots; anything else is not tracked. A
        /// lowered conditional reads its value back from a flow capture, which is followed when every
        /// path captured the same slot.
        /// </remarks>
        private ISymbol? GetSlotRoot(IOperation? value) => GetSlotRoot(value, depth: 0);

        private ISymbol? GetSlotRoot(IOperation? value, int depth)
        {
            if (depth > 32)
            {
                return null;
            }

            var current = value;
            for (var guard = 0; current is not null && guard < 32; guard++)
            {
                switch (current)
                {
                    case IConversionOperation conversion:
                        current = conversion.Operand;
                        continue;
                    case IParenthesizedOperation parenthesized:
                        current = parenthesized.Operand;
                        continue;
                    case ILocalReferenceOperation localReference:
                        return localReference.Local;
                    case IParameterReferenceOperation parameterReference:
                        return parameterReference.Parameter;
                    case IFieldReferenceOperation fieldReference when IsOwnInstanceField(fieldReference):
                        return fieldReference.Field;
                    case IInvocationOperation implicitInvocation when implicitInvocation.IsImplicit && implicitInvocation.Instance is not null:
                        // CFG 事实：x?.M() 降级为"测 null + 隐式调用"，接收者以隐式调用（Instance 是
                        // FlowCaptureReference）的形式到达，这里再向内走一层（文档 P6）。
                        current = implicitInvocation.Instance;
                        continue;
                    case IFlowCaptureReferenceOperation captureReference:
                        return GetCaptureRoot(captureReference, depth + 1);
                    default:
                        return null;
                }
            }

            return null;
        }

        private ISymbol? GetCaptureRoot(IFlowCaptureReferenceOperation reference, int depth)
        {
            ISymbol? candidate = null;
            var found = false;
            foreach (var captured in ResolveCaptures(reference))
            {
                found = true;
                var root = GetSlotRoot(captured, depth);
                if (root is null)
                {
                    return null;
                }

                if (candidate is not null && !SymbolEqualityComparer.Default.Equals(candidate, root))
                {
                    // CFG 事实：同一个 CaptureId 在不同块可能捕获不同表达式（三元 / ?? / 对象初始化器），
                    // 只有全部解析到同一槽位时才认为有唯一根（文档 P10）。
                    return null;
                }

                candidate = root;
            }

            return found ? candidate : null;
        }

        private IEnumerable<IOperation> ResolveCaptures(IFlowCaptureReferenceOperation reference) =>
            _captures.TryGetValue(reference.Id, out var values) ? values : (IEnumerable<IOperation>)Array.Empty<IOperation>();

        private static ILocalSymbol? GetDeclaredLocal(IOperation value) =>
            value is IDeclarationExpressionOperation declaration && declaration.Expression is ILocalReferenceOperation local
                ? local.Local
                : null;

        /// <summary>Returns the slot metadata for a symbol, creating it on first use.</summary>
        /// <remarks>
        /// Slot info is cached per symbol because the level of a symbol is fixed by its declaration.
        /// </remarks>
        private SlotInfo? Register(ISymbol symbol)
        {
            if (_slots.TryGetValue(symbol, out var existing))
            {
                return existing;
            }

            var info = CreateInfo(symbol);
            if (info is null)
            {
                return null;
            }

            _slots.Add(symbol, info);
            return info;
        }

        /// <summary>Builds the slot metadata of a symbol from its declaration.</summary>
        /// <remarks>
        /// A field takes its level from <c>this</c> (and is read-only when the field is), a reference
        /// variable takes it from its <c>ref</c> modifier, and a plain local owns its value.
        /// </remarks>
        private SlotInfo? CreateInfo(ISymbol symbol)
        {
            switch (symbol)
            {
                case IFieldSymbol field:
                    var fieldOwned = OwnershipModel.IsOwnershipModelType(field.Type);
                    // A member is reachable at most at the level of the symbol naming it: `this` for an
                    // instance field, and static storage owns its value outright.
                    var fieldLevel = field.IsStatic
                        ? RefLevel.Owner
                        : (field.IsReadOnly ? RefLevel.ReadOnlyRef : _thisLevel);
                    return new SlotInfo(field.Name, LocationOf(field), fieldOwned, fieldLevel, isField: true, leakChecked: false);

                case IParameterSymbol parameter:
                    var parameterOwned = OwnershipModel.IsOwnershipModelType(parameter.Type);
                    var level = ParameterLevel(parameter);
                    var leakChecked = parameterOwned
                        && level == RefLevel.Owner
                        && parameter.RefKind != RefKind.Out;
                    return new SlotInfo(parameter.Name, LocationOf(parameter), parameterOwned, level, isField: false, leakChecked: leakChecked);

                case ILocalSymbol local:
                    var localOwned = OwnershipModel.IsOwnershipModelType(local.Type);
                    var localLevel = local.IsRef
                        ? (local.RefKind == RefKind.Ref ? RefLevel.Ref : RefLevel.ReadOnlyRef)
                        : RefLevel.Owner;
                    return new SlotInfo(local.Name, LocationOf(local), localOwned, localLevel, isField: false, leakChecked: false);

                default:
                    return null;
            }
        }

        /// <summary>Level of a tracked symbol, or <c>null</c> when it is not tracked.</summary>
        private RefLevel? LevelOf(ISymbol symbol) =>
            _slots.TryGetValue(symbol, out var info) ? info.Level : (RefLevel?)null;

        /// <summary>Level of a parameter, decided entirely by its signature.</summary>
        private static RefLevel ParameterLevel(IParameterSymbol parameter)
        {
            switch (parameter.RefKind)
            {
                case RefKind.Ref:
                    return RefLevel.Ref;
                case RefKind.In:
                case RefKind.RefReadOnlyParameter:
                    return RefLevel.ReadOnlyRef;
                default:
                    // No modifier (or out) means ownership is transferred to the callee.
                    return RefLevel.Owner;
            }
        }

        private static Location LocationOf(ISymbol symbol) =>
            symbol.Locations.Length > 0 ? symbol.Locations[0] : Location.None;

        /// <summary>Records a leak for every owned slot of a program point that leaves a scope.</summary>
        /// <remarks>
        /// <paramref name="locals"/> restricts the check to the variables whose lifetime ends at that
        /// point, so an owner that is still alive on the way out of a nested scope is not reported.
        /// </remarks>
        private void CheckLeaks(OwnershipState state, ImmutableArray<ILocalSymbol>? locals)
        {
            if (_silent)
            {
                return;
            }

            // CFG 事实：ControlFlowRegion.Locals 只列本区域自己声明的局部变量（嵌套区域各自负责），
            // 所以生命周期结束时只检查这一批，不会误报外层仍存活的 owner（文档 5.3）。
            if (locals is { } declared)
            {
                foreach (var local in declared)
                {
                    CheckSlot(state, local);
                }

                return;
            }

            foreach (var pair in state.Slots)
            {
                CheckSlot(state, pair.Key);
            }
        }

        private void CheckSlot(OwnershipState state, ISymbol slot)
        {
            if (!state.Slots.TryGetValue(slot, out var status) || status.Moved == MoveStatus.Moved)
            {
                return;
            }

            // A value that was read is blamed at its use sites instead: the try rule already reported
            // the use that could skip the release, so a second "leak" at the declaration is noise.
            if (_usedSlots.Contains(ResolveRoot(slot)))
            {
                return;
            }

            RecordLeak(slot, status.Moved == MoveStatus.Owned && status.Disposed == MoveStatus.Owned);
        }

        /// <summary>Notes a leak, keeping the strongest evidence seen on any path.</summary>
        /// <remarks>
        /// An owner that is never disposed on any analyzed path is a definite leak; one that is disposed on
        /// some paths only is possible.
        /// </remarks>
        private void RecordLeak(ISymbol slot, bool definite)
        {
            if (_silent || !_slots.TryGetValue(slot, out var info) || !info.IsOwnershipModelType || !info.LeakChecked)
            {
                return;
            }

            if (_leaks.TryGetValue(slot, out var existing))
            {
                _leaks[slot] = existing || definite;
                return;
            }

            _leaks.Add(slot, definite);
        }

        // ── 步骤 7：汇总泄漏，每个槽位只发一条诊断。────────────────────────────────────
        // 原因：泄漏证据可能来自多条路径 / 多个出口，逐条上报会让一个变量刷屏；按
        //       "最强证据"归并（任一路径确定泄漏 → 整体确定），位置落在声明处。
        //       已捕获的符号与已移动的槽位在此跳过，避免与步骤 2c 的逃逸报告重复。
        /// <summary>Reports one diagnostic per leaking slot, after the whole body has been walked.</summary>
        private void ReportLeaks()
        {
            foreach (var pair in _leaks)
            {
                var info = _slots[pair.Key];
                Report(
                    pair.Value ? OwnershipRules.ResourceLeak : OwnershipRules.PossibleResourceLeak,
                    info.Location,
                    info.Name);
            }
        }

        /// <summary>Name to use in a message about the value an expression is read from.</summary>
        private string DescribeSource(IOperation value, OwnershipState state)
        {
            var slot = GetSlotRoot(value);
            if (slot is null)
            {
                return value.Syntax.ToString();
            }

            var root = ResolveRoot(slot);
            return _slots.TryGetValue(root, out var info) ? info.Name : root.Name;
        }

        /// <summary>Localized name of a level, for messages.</summary>
        private static string Describe(RefLevel level)
        {
            switch (level)
            {
                case RefLevel.Owner:
                    return Strings.Get(Strings.LevelOwner);
                case RefLevel.Ref:
                    return Strings.Get(Strings.LevelRef);
                default:
                    return Strings.Get(Strings.LevelReadOnlyRef);
            }
        }

        /// <summary>Reports a diagnostic unless it is in unsafe code or already reported.</summary>
        /// <remarks>
        /// Unsafe code opts out of the model; the deduplication key keeps a single mistake from producing
        /// the same message twice on one location.
        /// </remarks>
        private void Report(DiagnosticDescriptor descriptor, Location location, params object[] arguments)
        {
            if (_silent || location == Location.None || IsInUnsafeContext(location))
            {
                return;
            }

            var key = descriptor.Id + "@" + location.SourceSpan.Start + ":" + string.Join("|", arguments);
            if (!_reported.Add(key))
            {
                return;
            }

            _report(Diagnostic.Create(descriptor, location, arguments));
        }

        /// <summary>Whether the location sits inside an <c>unsafe</c> member, type or block.</summary>
        /// <remarks>
        /// The spans are cached per syntax tree because every diagnostic asks the question.
        /// </remarks>
        private bool IsInUnsafeContext(Location location)
        {
            var tree = location.SourceTree;
            if (tree is null)
            {
                return false;
            }

            if (!_unsafeSpans.TryGetValue(tree, out var spans))
            {
                spans = new List<TextSpan>();
                foreach (var node in tree.GetRoot().DescendantNodesAndSelf())
                {
                    var isUnsafe = node is UnsafeStatementSyntax
                        || (node is MemberDeclarationSyntax member && member.Modifiers.Any(SyntaxKind.UnsafeKeyword))
                        || (node is BaseTypeDeclarationSyntax type && type.Modifiers.Any(SyntaxKind.UnsafeKeyword));

                    if (isUnsafe)
                    {
                        spans.Add(node.Span);
                    }
                }

                _unsafeSpans.Add(tree, spans);
            }

            foreach (var span in spans)
            {
                if (span.Contains(location.SourceSpan))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Whether the call releases the value it is made on.</summary>
        /// <remarks>
        /// The implicit call a <c>using</c> statement emits binds to the disposable pattern method, which
        /// for an interface implementation is <c>IDisposable.Dispose</c> rather than the ref struct's own
        /// <c>Dispose</c>, so the receiver decides as well.
        /// </remarks>
        private bool IsDisposeCall(IInvocationOperation invocation)
        {
            // CFG 事实：using 的隐式 Dispose 在接口实现时绑定到 IDisposable.Dispose（接口方法），
            // 而不是 ref struct 自己的 Dispose；只按声明类型判断会漏掉它，所以还要看接收者（文档 P5）。
            var method = invocation.TargetMethod;
            if (OwnershipModel.IsDisposeMethod(method))
            {
                return true;
            }

            if (method.IsStatic || method.Parameters.Length != 0 || !OwnershipModel.IsDisposeMethodName(method))
            {
                return false;
            }

            if (OwnershipModel.IsOwnershipModelType(invocation.Instance?.Type))
            {
                return true;
            }

            var slot = GetSlotRoot(invocation.Instance);
            return slot is not null
                && _slots.TryGetValue(ResolveRoot(slot), out var info)
                && info.IsOwnershipModelType;
        }

        // ── 核心传递函数（步骤 4 与步骤 5 共用）：走一个基本块。────────────────────────
        // 原因：条件表达式（如 if (x.Flag)）被 CFG 放进 BranchValue 而非操作列表，
        //       return 携带的值也在这里，只有在此处理才不会漏掉这些读与移动；
        //       两遍共用同一实现，才能保证迭代语义与报告语义完全一致。
        /// <summary>Walks one basic block: its operations, then the value the branch consumes.</summary>
        /// <remarks>
        /// A conditional keeps the expression it tests in the block's branch value rather than in its
        /// operation list, so the read behind <c>if (x.Flag)</c> only happens here. The same slot carries
        /// the returned value, which is why a return block hands it to the return handler instead.
        /// </remarks>
        private void WalkBlock(BasicBlock block, ref OwnershipState state)
        {
            _currentBlock = block;
            _branchValueHandled = false;
            foreach (var operation in block.Operations)
            {
                Analyze(operation, ref state);

                // CFG 事实：表达式体成员的那一个操作可能同时出现在 Operations 与 BranchValue 中，
                // 只应分析一次，否则同一位置会重复报告（文档 P8）。
                if (ReferenceEquals(operation, block.BranchValue))
                {
                    _branchValueHandled = true;
                }
            }

            if (_branchValueHandled || block.BranchValue is null)
            {
                return;
            }

            // CFG 事实：BranchValue 既存条件值也存 return 值。带值 return 的那条出边 Semantics 是
            // Return 且 ConditionKind 为 None；据此区分"返回值要移动"与"条件只是被读一次"。
            var branch = block.FallThroughSuccessor ?? block.ConditionalSuccessor;
            if (branch is not null
                && branch.Semantics == ControlFlowBranchSemantics.Return
                && block.ConditionKind == ControlFlowConditionKind.None)
            {
                AnalyzeReturnValue(block.BranchValue, ref state);
                return;
            }

            Analyze(block.BranchValue, ref state);
        }

        /// <summary>Collects the value every flow capture stands for.</summary>
        /// <remarks>
        /// Lowering a conditional or an object initializer introduces a temporary that the rest of the
        /// expression reads back. The captured value is what carries the ownership, so the capture is
        /// mapped by id and followed when a capture reference is analyzed.
        /// </remarks>
        private void CollectCaptures(ControlFlowGraph graph)
        {
            foreach (var block in graph.Blocks)
            {
                foreach (var operation in block.Operations)
                {
                    Scan(operation);
                }

                if (block.BranchValue is not null)
                {
                    Scan(block.BranchValue);
                }
            }

            void Scan(IOperation operation)
            {
                var pending = new Stack<IOperation>();
                pending.Push(operation);

                while (pending.Count > 0)
                {
                    var current = pending.Pop();
                    if (current is IFlowCaptureOperation capture)
                    {
                        if (!_captures.TryGetValue(capture.Id, out var values))
                        {
                            values = new List<IOperation>();
                            _captures.Add(capture.Id, values);
                        }

                        values.Add(capture.Value);
                    }

                    foreach (var child in current.ChildOperations)
                    {
                        pending.Push(child);
                    }
                }
            }
        }

        /// <summary>Maps every <c>catch</c> and <c>filter</c> region to the <c>try</c> it guards.</summary>
        /// <remarks>
        /// Exceptions are not edges of the graph, so a handler has no predecessor and starts from the
        /// state its <c>try</c> region was entered with.
        /// </remarks>
        private static ImmutableArray<HandlerEntry> CollectHandlerEntries(ControlFlowGraph graph)
        {
            var entries = ImmutableArray.CreateBuilder<HandlerEntry>();
            Collect(graph.Root);

            return entries.ToImmutable();

            void Collect(ControlFlowRegion region)
            {
                if (region.Kind == ControlFlowRegionKind.Catch || region.Kind == ControlFlowRegionKind.Filter)
                {
                    // CFG 事实：catch / filter 块的 Predecessors 为空（异常不是图的边），而且 filter 与
                    // 它守护的 catch 一起放在 FilterAndHandler 里，Try 是祖父层 TryAndCatch 的孩子。
                    // 因此要先向上找到 TryAndCatch，再取它的 Try 子区域（文档 P4）。
                    var owner = region.EnclosingRegion;
                    while (owner is not null && owner.Kind != ControlFlowRegionKind.TryAndCatch)
                    {
                        owner = owner.EnclosingRegion;
                    }

                    var tryRegion = owner is null ? null : FindNestedRegion(owner, ControlFlowRegionKind.Try);
                    if (tryRegion is not null)
                    {
                        entries.Add(new HandlerEntry(region.FirstBlockOrdinal, tryRegion.FirstBlockOrdinal));
                    }
                }

                foreach (var nested in region.NestedRegions)
                {
                    Collect(nested);
                }
            }
        }

        private static ControlFlowRegion? FindNestedRegion(ControlFlowRegion region, ControlFlowRegionKind kind)
        {
            foreach (var nested in region.NestedRegions)
            {
                if (nested.Kind == kind)
                {
                    return nested;
                }
            }

            return null;
        }

        // 按 Kind 查找而不是假设"下标 0 是入口"：块序是实现细节，入口由 Entry 标出。
        private static BasicBlock? FindEntryBlock(ControlFlowGraph graph)
        {
            foreach (var block in graph.Blocks)
            {
                if (block.Kind == BasicBlockKind.Entry)
                {
                    return block;
                }
            }

            return null;
        }

        private static BasicBlock? FindExitBlock(ControlFlowGraph graph)
        {
            foreach (var block in graph.Blocks)
            {
                if (block.Kind == BasicBlockKind.Exit)
                {
                    return block;
                }
            }

            return null;
        }

        /// <summary>Whether a block belongs to a region without crossing a detached finally.</summary>
        /// <remarks>
        /// A finally region is never reached by an edge, so its blocks are executed by the edge that
        /// lists it and must be skipped by the ordinary walk. Passing <c>null</c> answers whether a
        /// block is such a detached block.
        /// </remarks>
        private static bool ExecutesInRegion(BasicBlock block, ControlFlowRegion? region)
        {
            for (var current = block.EnclosingRegion; current is not null; current = current.EnclosingRegion)
            {
                if (current.Kind == ControlFlowRegionKind.Finally && !ReferenceEquals(current, region))
                {
                    return false;
                }

                if (ReferenceEquals(current, region))
                {
                    return true;
                }
            }

            return region is null;
        }

        /// <summary>Whether an edge abandons the method instead of continuing from a scope end.</summary>
        /// <remarks>
        /// A <c>return</c> that carries a value and a <c>throw</c> are marked by the graph. A bare
        /// <c>return;</c> is not: it only shows up as a fall-through into the exit block from a block
        /// that is not the last one the region runs, because the region still has code for the paths
        /// that keep going.
        /// </remarks>
        private bool IsAbruptExit(BasicBlock block, ControlFlowBranch edge)
        {
            // CFG 事实：Semantics 说明这条边怎么离开当前块。Return（带值返回）与 Throw 是离开方法，
            // Break / Continue / Goto 是跳到别处，其余语义交给后面的 Destination 检查兜底。
            if (edge.Semantics == ControlFlowBranchSemantics.Throw || edge.Semantics == ControlFlowBranchSemantics.Return)
            {
                return true;
            }

            // CFG 事实：finally 区的最后一块以 StructuredExceptionHandling 收尾，控制权交回"运行它的
            // 那条边"，并不是中途放弃。若不排除，每个 using 的尾部都会被当成突然退出 → 泄漏误报（P1）。
            if (edge.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
            {
                return false;
            }

            if (edge.Destination is null)
            {
                return true;
            }

            if (edge.IsConditionalSuccessor || edge.Destination.Kind != BasicBlockKind.Exit)
            {
                return false;
            }

            foreach (var region in edge.LeavingRegions)
            {
                if (block.Ordinal != LastExecutableBlockOrdinal(region))
                {
                    return true;
                }
            }

            return false;
        }

        // CFG 事实：区域的 LastBlockOrdinal 会把尾部的 finally 块算进去（TryAndFinally[2..6] 的
        // 6 号块其实是 finally）。判断"是否从区域中间跳出"必须用真正能顺序执行到的最后一块（P2）。
        /// <summary>The last block of a region that ordinary flow runs.</summary>
        /// <remarks>
        /// A finally region sits at the end of the region that owns it but is never reached by an edge,
        /// so leaving a scope through it is a normal completion and not a jump out.
        /// </remarks>
        private int LastExecutableBlockOrdinal(ControlFlowRegion region)
        {
            if (_lastExecutableBlocks.TryGetValue(region, out var cached))
            {
                return cached;
            }

            var ordinal = region.LastBlockOrdinal;
            for (var candidate = region.LastBlockOrdinal; candidate >= region.FirstBlockOrdinal; candidate--)
            {
                if (ExecutesInRegion(_graph.Blocks[candidate], null))
                {
                    ordinal = candidate;
                    break;
                }
            }

            _lastExecutableBlocks.Add(region, ordinal);
            return ordinal;
        }

        private readonly struct HandlerEntry
        {
            public HandlerEntry(int handlerOrdinal, int tryOrdinal)
            {
                HandlerOrdinal = handlerOrdinal;
                TryOrdinal = tryOrdinal;
            }

            public int HandlerOrdinal { get; }

            public int TryOrdinal { get; }
        }

        private sealed class SlotInfo
        {
            public SlotInfo(string name, Location location, bool isOwnershipModelType, RefLevel level, bool isField, bool leakChecked)
            {
                Name = name;
                Location = location;
                IsOwnershipModelType = isOwnershipModelType;
                Level = level;
                IsField = isField;
                LeakChecked = leakChecked;
            }

            public string Name { get; }

            public Location Location { get; }

            /// <summary>The slot holds a tracked disposable struct.</summary>
            public bool IsOwnershipModelType { get; }

            /// <summary>Access level this symbol provides.</summary>
            public RefLevel Level { get; }

            public bool IsField { get; }

            /// <summary>Whether the slot must consume its value before leaving its scope.</summary>
            public bool LeakChecked { get; set; }

            /// <summary>Root slot when this symbol is a reference alias.</summary>
            public ISymbol? Root { get; set; }
        }
    }
}
