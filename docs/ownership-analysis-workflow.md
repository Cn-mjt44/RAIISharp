# 所有权分析器工作流程（OwnershipWalker）

本文档解释 RAIISharp 分析器如何对一个方法体执行 Rust 风格的所有权分析，以及每一步背后的
原因。核心实现位于 [OwnershipWalker.cs](../src/RAIISharp/Analysis/OwnershipWalker.cs)，
入口位于 [DisposableOwnershipAnalyzer.cs](../src/RAIISharp/DisposableOwnershipAnalyzer.cs)。

> 不熟悉 Roslyn 控制流图 API 的读者，建议先读文末 **第 5 节「CFG API 速查」**：
> 那里有一张真实的图 dump、每个成员的含义与本项目使用它的理由，以及 12 条
> “如果不知道就会写错”的陷阱清单。

## 0. 背景：模型与数据结构

在读流程之前，先明确分析器跟踪什么、用什么表示状态。

### 跟踪对象

* **只跟踪暴露无参 `Dispose` 方法的 `ref struct`**（见 [OwnershipModel.cs](../src/RAIISharp/Analysis/OwnershipModel.cs)）。
  原因：ref 结构体是栈上值类型，既不能被装箱也不能被闭包捕获，"一个资源、一个所有者"才是
  可执行的约束；引用类型天然由垃圾回收管理，普通结构体是可自由复制的值。
  判定依据是 `Dispose` 模式而不是 `IDisposable`（C# 13 起 ref 结构体也可以实现接口，
  其中包括显式的 `IDisposable.Dispose`，这两种写法都会被识别）。
* 每个被跟踪的值有且只有一个 owner；赋值转移所有权；成员只能持有 owner；
  引用构成严格的层级。`unsafe` 代码整体豁免。

### 访问级别（[RefLevel.cs](../src/RAIISharp/Analysis/RefLevel.cs)）

```
Owner (2)  >  Ref (1)  >  ReadOnlyRef (0)
```

高可当低用（owner 可以被当作 `ref` / `in` 传出去），反过来不行；只有 `Owner` 能
转移或释放资源。这个偏序是后面所有"级别升级"（`RefLevelUpgraded`）诊断的判据。

### 状态（[OwnershipState.cs](../src/RAIISharp/Analysis/OwnershipState.cs)）

* `Slots`：每个符号 → `SlotStatus { Moved, Disposed }`，两者都是三值格
  `Owned < MaybeMoved < Moved`。`Moved` 与 `Disposed` 分开记录，是为了把
  "移动后再用"（UseAfterMove）和"重复释放"（DoubleDispose）区分开。
* `Borrows`：当前存活的借用列表（owner、borrower、是否可变）。
* `Join`：两条路径汇合时，槽位**两边都有才保留**（没声明过该变量的路径对它无话可说），
  状态按格 join（一条路径上移走了 → `MaybeMoved`），借用**任一边有就保留**
  （owner 在两边都不再可写）。

## 1. 总览

```
编译器执行 DisposableOwnershipAnalyzer.AnalyzeMethodBody
│
├─ 步骤 0  ControlFlowGraph.Create 建图
│
└─ new OwnershipWalker(...).AnalyzeMethod(body, method)      ← 方法体分析开始
   │
   ├─ 步骤 1  AnalyzeMethod           建立方法级上下文、注册参数槽位、生成入口状态
   ├─ 步骤 2  语法层预处理             最后用途 / 方法外逃逸
   ├─ 步骤 3  AnalyzeGraph            单张 CFG 的运行环境（handler、capture、两遍调度）
   │    ├─ 步骤 4  RunFixpoint        静默迭代到不动点
   │    ├─ 步骤 5  ReportGraph        在收敛状态上走第二遍并报告
   │    └─ 步骤 6  AnalyzeNestedFunctions  递归分析 lambda / 局部函数
   └─ 步骤 7  ReportLeaks            汇总泄漏，每个槽位一条诊断
```

两遍分析是整个设计的核心：**第一遍静默地迭代到不动点，第二遍才在收敛状态上报告**。
原因：诊断必须描述程序点的*最终*状态，而不是不动点迭代过程中出现过的某个中间状态；
否则同一位置可能随着迭代反复满足/不满足条件，产生抖动甚至误报。

## 2. 步骤详解

### 步骤 0 — 建图（分析器入口）

`DisposableOwnershipAnalyzer` 注册 `OperationKind.MethodBody` 操作动作，对每个方法体调用
`ControlFlowGraph.Create(body)`，把方法体降级成基本块 + 显式边的控制流图。
原因：`if` / `switch` / `?:` / `&&` / `??` / `using` 全部被降级成块与边，
分析器不必逐个理解这些语法结构，只需要描述"单个操作对一个状态做了什么"，
分支与合流交给图结构处理。

除方法体之外，`DisposableOwnershipAnalyzer` 还注册了一个**字段符号动作** `AnalyzeField`：
`ref` / `ref readonly` 字段如果借用被跟踪的 ref struct，就报告 `BorrowedRefField`（`RAII0013`）。
原因：成员只能持有它自己的值，借用不能存进成员。C# 目前用 `CS9050` 禁止 `ref` 字段引用 ref 结构体，
因此这条规则是防御性的；它不涉及控制流图，与 walker 的状态机彼此独立。

图的三个关键性质（决定了后面所有设计）：

* **合流点**是拥有多个前驱的块 → 程序点状态 = 各前驱交出状态的 join。
* **循环**是图中的环 → 反复迭代直到状态不再变化（步骤 4）。
* **`finally` 区域没有入边**：离开被保护区域的边会*列出*它必须先运行的 finally 区域。
  在每条离开的边上重放这些区域，`using` 释放、`try/finally` 清理、`lock` 释放
  才会恰好发生在离开的路径上——包括 `return` 和 `throw`。
* **`catch` / `filter` 没有前驱**（异常不是图的边）→ 它们从进入 `try` 时的状态开始，
  因为异常可能在 `try` 体的任意一点打断执行。

### 步骤 1 — 方法上下文与入口状态（`AnalyzeMethod`）

1. 计算 `_returnsLevel`：`ref` 返回 → `Ref`，`ref readonly` 返回 → `ReadOnlyRef`，
   否则按值返回 → `Owner`。原因：返回值的处理方式（移动 vs 只检查）完全由它决定。
2. 计算 `_thisLevel`（`DetermineThisLevel`）：构造函数 / 静态构造 / `Dispose` /
   非结构体类型 → `Owner`；`readonly` 成员或 `readonly struct` → `ReadOnlyRef`；
   其余结构体成员 → `Ref`。原因：`this` 就是一个输入参数——结构体里它默认是引用，
   构造函数拥有正在初始化的实例，类实例作为堆对象拥有其字段。
3. 注册每个参数为槽位；**除 `out` 外**、级别为 `Owner` 的参数在入口状态中即持有值。
   原因：进入方法时 owner 手里确实有资源，这样"从头到尾没被消费的 owner"才能在
   方法出口被判定为泄漏；`out` 参数进入时还没有值，不能凭空要求释放。

### 步骤 2 — 语法层预处理（`CollectLastUses` / `CollectEscapes`）

它们在**遍历 CFG 之前**完成，因为它们是对整个方法体的语法事实：

* **步骤 2a `CollectLastUses`**：记录每个局部变量/参数的最后一次语法使用位置。
  原因：借用的活跃度用"借用者的最后一次使用"来近似——借用结束后 owner 立刻恢复
  可写，而不是等到作用域结束。在**操作树**上收集而不是在 CFG 上，是因为 CFG 把很多
  语法结构降级掉了，只有操作树保留每个构造的原始位置。
* **步骤 2b `CollectEscapes`**：记录"会离开方法"的值——按值返回的值、按值传给别的方法的值
  （所有权随之转移）。原因：这些值的释放义务归接收方，因此不受下面的 try 规则约束；
  写入 `out` 参数的值按参数声明判断，不必在此收集。
### 步骤 3 — 单张图的分析容器（`AnalyzeGraph`）

对每一张 CFG（方法体本身，或步骤 6 中的每个闭包），先保存外层上下文、装入本图的
上下文，然后按固定顺序执行：

1. `CollectHandlerEntries`：把每个 `catch`/`filter` 区域映射到它守护的 `try` 区域
   （记录 `handlerOrdinal ← tryOrdinal`）。原因：异常不是边，handler 没有前驱；
   步骤 4 中每个进入 `try` 的块都会把**进入 `try` 时的状态** join 给 handler。
2. `CollectCaptures`：收集所有 `IFlowCaptureOperation`，把 capture id 映射到被
   捕获的表达式。原因：降级后的条件表达式、`??`、对象初始化器都会引入临时变量，
   后面的表达式从临时变量读回值；所有权就在被捕获的表达式里，所以
   `IFlowCaptureReferenceOperation` 要按 id 找回真正的来源去检查。
3. **步骤 4**：`_silent = true` 跑 `RunFixpoint`（不产生任何诊断）。
4. **步骤 5**：`_silent = false` 跑 `ReportGraph`（真正报告）。
5. 恢复外层上下文，然后 **步骤 6** 递归分析本图内的嵌套函数。

原因：lambda / 局部函数各有自己的 CFG 和上下文，嵌套调用必须能保存并还原外层状态；
`_silent` 标志则保证"迭代期间不报告、收敛之后才报告"这条铁律在两遍之间严格成立。

### 步骤 4 — 不动点迭代（`RunFixpoint`）

```
states[entry] = 入口状态
pending = { entry }
while pending 非空 且 预算未耗尽:
    取出块 → Clone 入状态 → WalkBlock 重放该块所有操作
    → 对两条出边 ApplyEdge（重放 finally）→ Join 到后继
    → 若该块是某个 try 的首块，把「进入 try 的状态」join 给对应 handler
```

* **重放而非跳过**：`Join` 只有在新状态与已见状态不等价时才把后继重新入队，
  这就是收敛条件（`OwnershipState.EquivalentTo` 比较事实而非实例）。
* **预算 `8 × 块数 + 16`**：限制病态代码上的开销。状态格是有限的
  （每个槽位 3×3 种组合 + 有限借用集合），普通方法体会远早于预算耗尽收敛。
* **handler 的入状态用 `entryState`（进入块之前的克隆）**：原因如上——异常可能在
  块内任意点发生，所以 handler 必须从"进入 try 时"的状态开始，而不是块执行到一半的状态。

`WalkBlock` 与 `Analyze` 是两遍共用的**核心传递函数**：

* `WalkBlock`：先走块的操作列表，再走 `BranchValue`。原因：条件表达式
  （`if (x.Flag)`）被 CFG 放进 `BranchValue` 而不是操作列表，`return` 携带的值也
  在这里——只有在此处理才不会漏掉这些读和移动。
* `Analyze`：只描述单个操作对*一个*状态做什么，**从不分叉状态**。原因：分支已经
  是图里的边，合流交给 `Join`；这里分叉只会让两遍的语义不一致。
* `ApplyEdge` / `RunRegion`：按嵌套顺序重放边所欠的 finally 区域；`throw` 没有
  目标边，所以从块的外层区域链上收集要展开的 finally。`RunRegion` 把 finally 当作
  子程序执行——它是一张小图，入口是首块，任何离开它的状态都是结果。

#### try 规则（`CheckRead` → `RequireReleasingTry`）

读取一个持有级别的局部变量或参数时，除了"是否已移动/被借用"，还要回答"它是否在会
释放它的 try 内"。判定完全基于区域树，不需要新的状态：

1. 从当前块的 `EnclosingRegion` 链上找 `Try` 区域，再向上找到配对的 `TryAndFinally`
   （`try/catch/finally` 的区域形状是 `TryAndFinally { Try { TryAndCatch { Try, Catch } }, Finally }`，
   外层还有一个 `Try`，所以向上找能命中）。
2. 取该 `TryAndFinally` 的兄弟 `Finally` 区域，判断它是否**无条件**释放这个值：
   在 finally 子图里从首块做一次遍历，遇到"释放该值的块"就停下，若存在一条不经过
   释放块就离开子图的路径，则这次释放是条件的，不算数（`if (c) d.Dispose();` 因此被拒）。
3. 任一祖先 try 满足即合规。

豁免：移动（`AnalyzeTransferSource` 置位 `_transferDepth`）、被带出方法的值（步骤 2b 与
`out` 参数）、以及 `unsafe` 区域。被读取过的槽位记入 `_usedSlots`，步骤 7 的泄漏检查对它们
保持沉默——证据已经在使用处报过了。

### 步骤 5 — 报告遍（`ReportGraph`）

在收敛状态上按块序再走一遍，这次 `_silent = false`，诊断真正发出。泄漏在三类程序点采集：

| 检查点 | 触发位置 | 语义 |
|---|---|---|
| 突然退出的边 | `NoteEdge` 中 `IsAbruptExit` 为真（`return` 带值、`throw`、中途跳出） | **确定**泄漏——这条路径真的丢弃了值 |
| 变量生命周期结束 | `edge.LeavingRegions` 中的 `LocalLifetime` 区域，把各条离开路径的状态 join 后检查 | join 语义：只在部分路径释放 → **可能**泄漏 |
| 方法出口 | `FindExitBlock` 的状态 | 整体兜底 |

此外每次赋值前的 `Overwrite` 会检查被覆盖的 owner（`OwnerOverwritten`），
`MoveValue` / `Consume` / `CheckRead` 分别在移动、释放、读取的瞬间做即时检查
（UseAfterMove、DoubleDispose、BorrowConflict……）。这些检查是**位置敏感**的：
诊断落在出错的那一行，而不是变量声明处。

### 步骤 6 — 闭包与局部函数（`AnalyzeNestedFunctions` → `AnalyzeClosure`）

* 局部函数：按区域枚举 `region.LocalFunctions`，从持有它的图取子图。
* lambda：扫描图中所有 `IFlowAnonymousFunctionOperation`，取各自子图。
* `AnalyzeClosure` 以**全新状态**（`new OwnershipState()`）分析子图，并调整上下文：
  结构体成员里的闭包把 `_thisLevel` 降为 `ReadOnlyRef`（结构体成员不能捕获 `this`），
  `_returnsLevel` 重置为 `Owner`。原因：闭包是隐藏成员，不继承外层的控制流状态，
  这里只关心闭包体自身的正确性。

### 步骤 7 — 泄漏汇总（`ReportLeaks`）

* `CheckSlot` 跳过已移动的槽位，以及被读取过的槽位——后者的证据已经落在使用处（见下）。
* `RecordLeak` 按"最强证据"归并：任一路径上确定泄漏 → 整体为确定。
* 最终每个槽位**只发一条**诊断（`ResourceLeak` 或 `PossibleResourceLeak`），
  位置在变量声明处。原因：泄漏证据可能来自多条路径/多个出口，
  逐条上报会让一个变量刷屏；按声明位置上报符合"谁泄漏了谁"的直觉。

## 3. 诊断一览

| 规则 ID | 含义 | 主要触发点 |
|---|---|---|
| `UseAfterMove` | 移动后再使用 | `MoveValue` / `Consume` / `CheckRead` |
| `PossibleUseAfterMove` | 某些路径移动后使用 | 同上（`MaybeMoved`） |
| `ResourceLeak` | 确定泄漏 | 步骤 5/7 |
| `PossibleResourceLeak` | 可能泄漏 | 步骤 5/7 |
| `DoubleDispose` | 重复释放 | `Consume` |
| `BorrowEscapes` | 借用逃逸到成员 | `AnalyzeAssignment` |
| `BorrowConflict` | 与存活借用冲突 | `BindRef` / `MoveValue` / `Consume` / `CheckRead` |
| `BorrowedValueConsumed` | 消费了借用值 | `MoveValue` / `Consume` / `HandleOutArgument` |
| `OwnerOverwritten` | 覆盖了未释放的 owner | `Overwrite` |
| `MemberValueCopied` | 从成员复制出被跟踪的值 | `MoveValue` |
| `RefLevelUpgraded` | 弱引用当强引用用 | `BindRef` / `EnforceArgumentLevel` / `AnalyzeFieldTarget` |
| `WholeValueCopied` | 整值拷贝进只读/引用目标 | `RejectsWholeValueCopied` |
| `BorrowedRefField` | `ref` 字段借用了被跟踪的值 | `AnalyzeField`（字段符号动作） |
| `OwnedValueOutsideTry` | 持有值在会释放它的 try 之外被使用 | `RequireReleasingTry`（经 `CheckRead`） |

所有诊断经由唯一出口 `Report` 发出，它做两件事：**`unsafe` 豁免**（文档化的逃生舱）
与**按 `id@位置:参数` 去重**（同一错误可能被多条路径触达）。

## 4. 关键设计权衡

1. **两遍 vs 单遍**：单遍边走边报会在不动点收敛前看到中间状态，产生抖动；
   两遍的代价是每个块至少被重放两次，换来诊断的确定性。
2. **最后用途是语法近似**：`CollectLastUses` 取源码位置的最大值，不区分分支
   （某分支上更早的使用可能被另一分支的更晚使用掩盖）。这是刻意的简化——
   在 CFG 精确求活跃度的成本与收益不成比例，语法近似已足够收紧借用窗口。
3. **finally 用"重放"而不是"建边"**：图不连接 finally，由离开的边负责执行。
   这样 `return` / `throw` / 正常落出三种离开方式共享同一条清理路径，
   不会漏掉任何一种。
4. **预算兜底**：`RunFixpoint` 与 `RunRegion` 都有 `8n+16` 式预算，
   分析器永远不会在病态代码上无限循环——宁可少报，不可卡死 IDE。
5. **`unsafe` 整体豁免**：与 Rust 的 `unsafe` 对应，把逃逸检查的最终裁量权交给程序员。

## 5. CFG API 速查：每个成员是什么、代码为什么这样用

### 5.1 本项目实际读取的对象模型

下面只列**分析器真正用到的**成员。`ControlFlowGraph` 还有别的成员，但用不到就不提，
免得把 API 表抄一遍。

```
ControlFlowGraph
├─ OriginalOperation   建图用的入口操作（这里是 IMethodBodyOperation）
├─ Blocks[]            基本块；数组下标 == BasicBlock.Ordinal
└─ Root                区域（region）树的根

BasicBlock
├─ Kind                Entry / Block / Exit
├─ Operations[]        本块按序执行的顶层操作
├─ BranchValue         条件表达式 或 return 携带的值（通常不在 Operations 里；
│                      表达式体成员可能两处都有，见 P8）
├─ ConditionKind       None / WhenTrue / WhenFalse
├─ FallThroughSuccessor / ConditionalSuccessor   两条出边（可能为 null）
├─ Predecessors[]      入边；catch / filter / finally 块为空
└─ EnclosingRegion     所属区域

ControlFlowBranch
├─ Destination         目标块；throw 与 finally 结尾为 null
├─ Semantics           Regular / Return / Throw / Break / Continue / Goto /
│                      StructuredExceptionHandling 等
├─ EnteringRegions     这条边进入的区域（由外向内）
├─ LeavingRegions      这条边离开的区域（由内向外）
└─ FinallyRegions      这条边在到达目标前必须执行的 finally 区域（由内向外）

ControlFlowRegion
├─ Kind                Root / LocalLifetime / TryAndFinally / Try / Finally /
│                      TryAndCatch / Catch / FilterAndHandler / Filter
├─ FirstBlockOrdinal / LastBlockOrdinal   区间是闭区间，且**含未连边的 finally 块**
├─ NestedRegions[]     子区域
├─ Locals[]            本区域**自己**声明的局部变量（不含嵌套区域的）
└─ LocalFunctions[]    本区域声明的局部函数
```

### 5.2 一张真实的图（嵌套 try/finally）

源码：

```csharp
void Nested(bool c)
{
    var a = new SD();
    try
    {
        var b = new SD();
        try
        {
            b.Use();
            if (c) { throw new Exception(); }
        }
        finally { b.Dispose(); }
    }
    finally { a.Dispose(); }
}
```

Roslyn 给出的图（省略操作细节）：

区域树（缩进表示嵌套，`locals` 只列本区域自己声明的变量）：

```
Root [0..7]
└─ LocalLifetime [1..6]      locals = a
   └─ TryAndFinally [2..6]
      ├─ Try [2..5]         locals = b
      │  └─ TryAndFinally [3..5]
      │     ├─ Try [3..4]
      │     └─ Finally [5..5]
      └─ Finally [6..6]
```

块与边（`enter` / `leave` / `finally` 就是对应分支上的三个区域列表）：

```
bb0  Entry   preds=[]
     fall  -> bb1   Regular
bb1  Block   preds=[0]   a = new SD()
     fall  -> bb2   Regular   enter=[TryAndFinally@2, Try@2]
bb2  Block   preds=[1]   b = new SD()
     fall  -> bb3   Regular   enter=[TryAndFinally@3, Try@3]
bb3  Block   preds=[2]   b.Use()   cond=WhenFalse   branchValue=c
     fall  -> bb4   Regular
     cond  -> bb7   Regular
             leave  =[Try@3, TryAndFinally@3, Try@2, TryAndFinally@2, LocalLifetime@1]
             finally=[Finally@5, Finally@6]
bb4  Block   preds=[3]   branchValue=new Exception()
     fall  -> null  Throw
bb5  Block   preds=[]    b.Dispose()      ← 只能由 FinallyRegions 执行
     fall  -> null  StructuredExceptionHandling
bb6  Block   preds=[]    a.Dispose()      ← 只能由 FinallyRegions 执行
     fall  -> null  StructuredExceptionHandling
bb7  Exit    preds=[3]
```

从这张图可以直接读出后面所有设计的理由：

* **finally 块（bb5、bb6）没有前驱**，也不在 `fall`/`cond` 链上出现在任何位置——
  图里没有任何边指向它们。它们只出现在 bb3 那条边的 `finally=[…]` 列表里，而且
  内层在前（`@5` 是 `b.Dispose()`，`@6` 是 `a.Dispose()`），正好是执行顺序。
* **throw 块（bb4）** 的出边 `Destination == null`，`finally=[]`——异常在图中没有目标，
  也没有预先算好要展开的 finally。
* **filter / catch 块**（见 5.4 的 P4）同样是 `preds=[]`。
* **`leaving` 列表包含 Try / TryAndFinally / LocalLifetime，但不含 Finally**，
  且由内向外排列。
* 条件块（bb3）把被测表达式放在 `BranchValue`，两条出边分别对应真/假；
  `ConditionKind=WhenFalse` 表示 **`ConditionalSuccessor` 在条件为假时走**。
* **`region.LastBlockOrdinal` 会把尾部的 finally 块算进去**：`TryAndFinally [2..6]`
  的最后一块 bb6 其实是 `a.Dispose()`，正常顺序执行永远到不了它（只有边重放才会执行）。
  所以"这个区域顺序执行能到的最后一块"要另外算，判断"是否从区域中间跳出"时不能直接用
  `LastBlockOrdinal`（见 P2）。

### 5.3 成员 → 本项目怎么用 → 为什么

| API | 它表达什么 | 本项目用法 | 为什么必须这样 |
|---|---|---|---|
| `graph.Blocks` + `Ordinal` | 块数组，下标即序号 | `states[block.Ordinal]` 保存每块入状态；报告遍按数组序 | 每块一个格点；顺序固定，诊断可复现 |
| `BasicBlock.Kind` | Entry / Block / Exit | `FindEntryBlock` / `FindExitBlock` 按 Kind 查找 | 不假设"0 号就是入口、最后一块就是出口" |
| `BasicBlock.Operations` | 块内按序执行的顶层操作 | `WalkBlock` 逐个 `Analyze` | 传递函数只描述单操作；分支已由图表达 |
| `BasicBlock.BranchValue` | 条件值 / return 值 | `WalkBlock` 末尾单独处理 | `if (x.Flag)` 的读取、`return x` 的移动在这里出现（表达式体成员可能同时在 `Operations` 里，见 P8） |
| `BasicBlock.ConditionKind` + 两条 Successor | 条件真假对应的方向 | 两条都重放、都 join | 两条都是真实路径；忽略一条就丢掉"可能已移动" |
| `BasicBlock.Predecessors` | 入边 | **不用来驱动迭代**；只在理解 handler 时参考 | finally / handler 块没有前驱，靠前驱驱动会永远走不到它们 |
| `ControlFlowBranch.Destination` | 目标块；`null` = throw / finally 结束 | `ApplyEdge` / `RunRegion` 据此决定"传给下一块"还是"作为区域出口" | `null` 不代表"没有后继语义"，而是"控制权交回上一层" |
| `ControlFlowBranch.Semantics` | 边的种类 | `IsAbruptExit`、`WalkBlock` 的 return 判定 | 只有 `Return`/`Throw` 才是离开方法；`StructuredExceptionHandling` 是 finally 正常收尾；`Goto` 等由 `Destination` 检查兜底 |
| `ControlFlowBranch.FinallyRegions` | 到达目标前必须跑的 finally，内层在前 | `ApplyEdge` 依序 `RunRegion` | `using` / `try-finally` / `lock` 恰好只在该路径上执行一次 |
| `ControlFlowBranch.LeavingRegions` | 本条边离开的区域，内层在前 | `NoteEdge` 只取其中 `LocalLifetime` | 一个变量的所有离开路径在这里汇合，才能判"可能泄漏" |
| `ControlFlowBranch.EnteringRegions` | 本条边进入的区域 | **不使用** | 槽位级别由声明（`ref` 修饰符、`this` 级别）决定，与进入哪个块无关 |
| `ControlFlowRegion.Kind` | 区域种类 | 各处的 Kind 判定 | 区域树编码了 try/catch/finally/作用域的嵌套关系 |
| `ControlFlowRegion.Locals` | 本区域**自己**的局部变量 | `CheckLeaks(joined, region.Locals)` | 只检查生命周期在此结束的变量；嵌套区域自己负责 |
| `ControlFlowRegion.LocalFunctions` | 本区域声明的局部函数 | 步骤 6 收集子图 | 局部函数体不在当前图里，必须单独分析 |
| `GetLocalFunctionControlFlowGraph` / `GetAnonymousFunctionControlFlowGraph` | 取嵌套函数的子图 | 步骤 6 | 子图必须由**持有它的图**创建；`ControlFlowGraph.Create(block)` 对已有父级的操作会抛异常（P12） |
| `IFlowCaptureOperation.Id` / `IFlowCaptureReferenceOperation.Id` | 降级临时变量的编号 | `_captures: id → List<IOperation>` | 临时变量本身不是槽位；所有权在"被捕获的表达式"里 |
| `ControlFlowGraph.OriginalOperation` | 建图用的入口操作 | 不直接使用（外层已持有 `body`） | 图只用于控制流，语法层信息仍从 `body` 操作树取 |

### 5.4 陷阱清单（每条都对应一处代码）

**P1 — finally 块在普通遍历里是"不可达"的。**
图不连接到 finally：既不把 finally 放进 `fall`/`cond` 链，也不给它任何前驱。
*若忽视*：只沿边遍历时 `using` 的 `Dispose` 永远不执行 → 每个 `using` 都被误报
`RAII0003`；或者用空状态硬走 finally 块 → 误报/崩溃。
*本项目*：`ApplyEdge` 按 `edge.FinallyRegions` 重放 finally（`RunRegion`），
报告遍再用 `ExecutesInRegion(block, null)` 把 finally 块显式跳过（它们本来也没有入状态）。

**P2 — `LastBlockOrdinal` 包含尾部 finally 块。**
`TryAndFinally [2..6]` 的 6 号块是 finally 而不是"正常执行终点"。
*若忽视*：判断"是不是从区域中间跳出"（裸 `return;`）会得出相反结论 → 泄漏漏报或误报。
*本项目*：`LastExecutableBlockOrdinal(region)` 从尾部往前找第一个**不在 finally 区**的块。

**P3 — throw 边的 `Destination` 和 `FinallyRegions` 都是空。**
异常在 CFG 里没有目标节点，Roslyn 也不会为它预先算 finally 列表。
*若忽视*：`throw` 前已经拿到的 owner 不会被清理 → 误报泄漏。
*本项目*：`ApplyEdge` 检测到 `Destination == null && Semantics == Throw` 时调用
`RunEnclosingFinallys`，沿 `EnclosingRegion` 链找 `Try` 的兄弟 `Finally`，由内向外重放。

**P4 — catch / filter 块没有前驱，且 filter 的 `Try` 不在直接父亲上。**
区域形状是 `TryAndCatch { Try, FilterAndHandler { Filter, Catch } }`：
从 `Filter`/`Catch` 直接向上找只会找到 `FilterAndHandler`。
*若忽视*：handler 永远拿不到入状态（状态为 null）→ catch 里的代码全被跳过，
`catch { d.Dispose(); }` 之后仍报"可能泄漏"（旧实现的实际情况）。
*本项目*：`CollectHandlerEntries` 先向上找到 `TryAndCatch`，再取它的 `Try` 子区域；
不动点里 try 首块把"进入 try 时的状态"播种给 handler。

**P5 — `using` 的隐式 `Dispose` 绑定到接口方法或模式方法。**
对实现了接口的 ref 结构体，降级后调用的是 `System.IDisposable.Dispose`，不是它自己的
`Dispose`；对纯模式释放（pattern-based）的 ref 结构体，调用的则是它自己的 `Dispose`。
`OwnershipModel.IsDisposeMethod` 只认跟踪类型的成员，会漏掉前一种情况。
*若忽视*：`using` 完全不被当作消费 → 泄漏误报。
*本项目*：`IsDisposeCall` 在方法名是 `Dispose` 时再看**接收者**的类型/槽位是否被跟踪。

**P6 — `x?.M()` 的接收者以隐式调用形式到达。**
`ConditionalAccess` 被降级成"测试 null + 一个隐式 `IInvocationOperation`"，它的
`Instance` 是 `FlowCaptureReference`，而不是 `x` 本身。
*若忽视*：`x?.Dispose()` 找不到接收者槽位 → 不消费 `x`，报泄漏。
*本项目*：`GetSlotRoot` 对 `IsImplicit` 且带 `Instance` 的调用继续向内走一层。

**P7 — 声明被降级成"隐式赋值"。**
`var d = new SD();` 在块里是 `ISimpleAssignmentOperation`，`IsImplicit == true`，
`Syntax.Kind()` 是 `VariableDeclarator`（解构是 `SingleVariableDesignation`，
catch 变量是 `CatchDeclaration`）。
*若忽视*：把声明当成普通写入 → 走"覆盖旧值"分支，误报 `OwnerOverwritten`，且不建立 owner 状态。
*本项目*：`IsDeclarator` 用 `Syntax.Kind()` 识别，交给 `AnalyzeDeclarator`。

**P8 — 表达式体可能同时出现在 `Operations` 和 `BranchValue`。**
`void M() => target = ref replacement;` 这类成员，同一操作会在两处各出现一次。
*若忽视*：同一个表达式被分析两次 → 同一位置重复诊断（实测 `RAII0012`/`RAII0008` 各报两条）。
*本项目*：`WalkBlock` 用 `ReferenceEquals(operation, block.BranchValue)` 去重。

**P9 — `foreach` 的元素赋值不是"新 owner"。**
降级后元素是 `x = (SD)current`，`Value` 是 `Conversion`。
*若忽视*：每个 `foreach` 变量都被当成新获取的资源 → 循环结束必然报泄漏。
*本项目*：`SetOwned` 只在 `TakesOwnership(value)` 为真时建立 owner 状态。

**P10 — 同一个 `CaptureId` 在不同块可能捕获不同表达式。**
`c ? a : b`、`??`、对象初始化器都会为同一个临时变量在不同分支写入不同值。
*若忽视*：假定"一个 id 一个来源"→ 把三元表达式误判成某个固定槽位。
*本项目*：`_captures` 的值是 `List<IOperation>`；`GetCaptureRoot` 只有在
**所有**捕获都能解析成同一个槽时才认为有唯一根，否则当作不可跟踪。

**P11 — 循环是图中的环，不是"走两遍就够了"。**
一个块可能在收敛前被多次重新入队；"循环体分析两遍"只是旧树遍历的近似。
*若忽视*：漏掉"第二次迭代才出现"的移动，或对收敛前状态发诊断（抖动）。
*本项目*：worklist + `OwnershipState.EquivalentTo` 作为收敛判据，`_silent` 保证
迭代期不报告。

**P12 — 嵌套函数不能用 `ControlFlowGraph.Create(block)` 建图。**
lambda / 局部函数的操作已经有父级，`Create` 会抛
`ArgumentException("给定操作具有一个非 null 父级")`。
*若忽视*：只要方法里有 lambda，整个分析方法就会以 `AD0001` 失败。
*本项目*：只用 `graph.GetAnonymousFunctionControlFlowGraph(...)` /
`graph.GetLocalFunctionControlFlowGraph(...)`，无需回到操作树取函数体。

### 5.5 想自己看一张图时

在测试工程里加一个临时程序即可（本仓库的 `RoslynCGFTry` 就是这么起步的）：

```csharp
var compilation = CSharpCompilation.Create("t", new[] { tree }, references,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
var model = compilation.GetSemanticModel(tree);
var body = (IMethodBodyOperation)model.GetOperation(methodSyntax)!;
var graph = ControlFlowGraph.Create(body, cancellationToken);

foreach (var block in graph.Blocks)
{
    Console.WriteLine($"{block.Ordinal} {block.Kind} preds=[{string.Join(",", block.Predecessors.Select(p => p.Source.Ordinal))}]");
    foreach (var op in block.Operations) Console.WriteLine($"    {op.Kind} {op.Syntax}");
    if (block.BranchValue is { } value) Console.WriteLine($"    branchValue {value.Kind}");

    foreach (var edge in new[] { block.FallThroughSuccessor, block.ConditionalSuccessor })
    {
        if (edge is null) continue;
        Console.WriteLine($"    -> {edge.Destination?.Ordinal} {edge.Semantics} " +
            $"leave={edge.LeavingRegions.Length} finally={edge.FinallyRegions.Length}");
    }
}
```

经验：**先看区域树，再看边**。`TryAndFinally` / `Finally` / `FilterAndHandler` 的嵌套
决定了 finally 与 handler 的行为，而这两类块在前驱/后继链上是"消失"的——
只看边会以为它们不存在。
