# 所有权分析流程

本文说明 RAIISharp 如何检查一个方法体。核心实现位于
[OwnershipWalker.cs](../src/RAIISharp/Analysis/OwnershipWalker.cs)，分析器入口位于
[DisposableOwnershipAnalyzer.cs](../src/RAIISharp/DisposableOwnershipAnalyzer.cs)，被跟踪类型的判定位于
[OwnershipModel.cs](../src/RAIISharp/Analysis/OwnershipModel.cs)。完整的规则与触发条件见
[README](../README.md)。

> 当前实现是**规则／区域检查器**，不是状态机。它不会把所有权或借用状态沿控制流边传播，也没有
> 不动点迭代、状态合并或借用生命周期跟踪。"所有权区域"只用于判断某个操作是否处在合法的
> 获取／释放形状中。

## 1. 总览

```text
分析器入口（每个方法体、构造函数、访问器、初始化器）
│
├─ ControlFlowGraph.Create(body)
└─ new OwnershipWalker(report, graph, model, method).AnalyzeRegion()
   │
   ├─ MethodSymbolInfo：检查方法签名（输入、输出、this 级别）
   ├─ OwnershipSymbolInfoOfRegion：找出所有合法的释放 try
   ├─ 递归区域树：
   │   ├─ 局部函数：用 GetLocalFunctionControlFlowGraph 新建 walker
   │   ├─ 子区域：登记 / 注销当前有效的所有权符号
   │   └─ BasicBlock：收集所有权操作，检查引用；遇到 lambda / 匿名函数另建 walker
   └─ 区域遍历结束

AnalyzeTypeFields（NamedType 符号动作）
└─ 检查被跟踪类型中的字段与自动属性（RAII0014）
```

入口在 `DisposableOwnershipAnalyzer.Initialize` 中注册：

* 操作动作：`MethodBody`、`ConstructorBody`、`PropertyInitializer`、`FieldInitializer`、
  `ParameterInitializer`、`Attribute`，以及属性级表达式体对应的根 `Block`。
* 符号动作：对每个命名类型执行 `AnalyzeTypeFields`。

每个操作动作都用 `ControlFlowGraph.Create` 建图，然后新建一个 `OwnershipWalker` 并调用
`AnalyzeRegion`。局部函数由区域上的 `LocalFunctions` 递归分析，lambda / 匿名函数在块内遇到
`IFlowAnonymousFunctionOperation` 时用 `GetAnonymousFunctionControlFlowGraph` 分析。

## 2. 被跟踪的值

`OwnershipModel.IsOwnershipModelType` 判定一个类型是否参与模型：

* 必须是 `ref struct`（`TypeKind.Struct` 且 `IsRefLikeType`）。
* 要么声明一个非私有、无参数、返回 `void` 的非泛型实例方法 `Dispose`，要么实现
  `System.IDisposable`（显式实现也可，因为 C# 13 起 ref struct 可以实现接口）。

类、普通结构体、只有 `DisposeAsync` 的 ref 结构体以及没有 `Dispose` 的 ref 结构体都不被跟踪。
被跟踪的值只按类型识别，不需要任何特性。

`IsDisposeMethod` 判断一次调用是否是"释放"：方法名为 `Dispose`（忽略显式接口实现的前缀）、
无参数、非静态，并且声明类型是被跟踪类型。

## 3. 方法签名

`MethodSymbolInfo` 在构造时检查方法签名，并直接报告 `RAII0001`–`RAII0003`：

* 参数类型被跟踪且按值传递（`RefKind.None`）→ `RAII0001`；`ref`、`in`、`ref readonly`、`out`
  通过。按值参数不再继续作为输出处理。
* 一个方法至多有一个所有权输出。输出通道包括：
  * 一个被跟踪类型的 `out` 参数；
  * 一个被跟踪类型的返回值（按值、`ref` 或 `ref readonly`）；
  * 被跟踪类型的构造函数本身（构造出的实例就是输出）。
  第二个输出 → `RAII0002`。已有输出时再通过 `ref` / `ref readonly` 返回 → `RAII0003`；
  已有输出时按值返回仍属于多个输出，报告 `RAII0002`。
* `_thisLevel` 决定调用成员时接收者需要的最低级别：
  * 静态方法、构造函数、`Dispose` 本身、非被跟踪类型中的方法 → 持有（owner）；
  * `readonly` 方法或 `readonly` 类型中的方法 → 只读引用；
  * 其他被跟踪类型的方法 → 引用。

这里的"级别"是 `RefKind` 的简化映射：`Ref` = 引用，`In` = 只读引用，其余（按值、`out`、
返回值）视为持有。级别检查只发生在结果被使用的地方（见第 5 节），并没有独立的借用生命周期。

## 4. 释放 `try` 区域

`OwnershipSymbolInfoOfRegion` 惰性扫描整张图的所有区域，找出：

1. `Kind == Try`，且直接外层是 `TryAndFinally` 的区域；
2. 其配对的 `Finally` 区域的入口块中，第一个所有权操作必须是最后一个操作，且必须是某符号的
   `Dispose` 调用；
3. 进入该 `TryAndFinally` 区域的前驱块中，必须恰好有一个前驱不是条件分支，且其最后一个所有权
   操作是对 **`finally` 所释放的同一个**符号的获取。

满足条件时，记录 `(符号, 获取操作, 释放操作)`，键是外层的 `TryAndFinally` 区域；遍历区域树时，
子区域上存在这个记录就把符号登记为"当前有效"。如果该符号已经被外层区域登记，报告
`RAII0004`，并且不重复登记。

未满足条件时：

* 入口路径不唯一、入口来自条件分支、入口前驱最后一条操作不是获取、前驱没有获取操作等 →
  `RAII0012`；
* `finally` 入口块以最后一个操作释放某个符号，但入口中找不到对同一符号的获取 → `RAII0013`；
* `finally` 里没有这种位于最后的释放操作 → 这个 `try` 不会成为释放区域，其中的获取和读取会
  分别落入后面的 `RAII0005` / `RAII0011`。

`using` 与 `using var` 由编译器降级为同样的 `try`/`finally` 形状，因此不需要单独处理。
`try`/`catch`/`finally` 也可以成立，因为检查只看 `finally` 的释放形状，不关心 `catch` 的逻辑。

## 5. 块内检查

`AnalyzeBlock` 对一个基本块执行两类检查。

### 5.1 收集和归类所有权操作

`GetAllOwnershipSymbolAssignmentOrDisposeOperation` 递归扫描块的操作和分支值，识别：

* 目标的类型被跟踪的赋值：
  * 值为 `default` → `RAII0015`；
  * 目标是 `ref` 局部变量（`is ref` 赋值）时不把它当作普通所有权赋值；
  * 目标必须是**非 ref 局部变量**或 **`out` 参数**，否则 `RAII0007`。
* 值的位置是已有的所有权符号（非 ref 局部变量、参数或 `this`），且这个值要进入所有权槽位或
  被按值 `return` → `RAII0016`（所有权实例被复制）。副本与源共享同一资源，因此只有直接返回
  新建值或产生所有权的调用结果才是合法的。三种情况不触发该检查：`is ref` 重绑定转移的是借用
  而非复制；字段读取的复制由 `RAII0011` 覆盖，不会把责任归到接收者上；`ref` / `ref readonly`
  返回交出的是借用，同样不算复制。
* 对象创建（构造函数调用）：
  * 构造函数产生一个所有权输出；如果输出通过 `out` 参数产生，则把该 `out` 实参映射为目标；
  * 按值返回的结果没有被赋给符号 → `RAII0009`；
  * 所有权结果的引用级别不匹配（包括按引用返回的结果被当成按值所有权使用）→ `RAII0008`。
* 属性 getter / 索引器 getter / 普通方法调用：
  * 如果方法是 `Dispose`，记录一次释放操作；
  * 否则检查方法的输出、实参级别和接收者级别；
  * 按值所有权结果没有赋给符号 → `RAII0009`。
* 其余操作递归检查子操作。

级别检查 `CheckArgumentLevel` 和接收者检查都使用第 3 节的级别表，违反时报告 `RAII0008`。
读取 `this` 时（`IInstanceReferenceOperation`），表达式的返回引用级别直接取当前方法的
`_thisLevel`；因此只读方法中调用要求可变引用的成员也会触发接收者级别检查。

收集完成后，块内的所有权赋值／释放操作逐项归类：

* 赋给方法唯一输出 `out` 参数的操作直接放行；
* 与某个合法释放区域的获取操作或释放操作完全相同的操作放行；
* 其余都是无效操作：除最后一个外报告 `RAII0005`；最后一个如果是对 `out` 参数的赋值，
  报告 `RAII0006`，否则仍报告 `RAII0005`。

### 5.2 检查引用源与 ref 赋值

`CheckAllOwnershipSymbolReferenceOperation` 递归检查读引用：

* `out` 实参跳过检查（输出由上面的收集过程检查）。
* 被跟踪类型的 `ref` / `in` 实参只检查其值，不把参数本身当做被读取的局部变量。
* `x = ref y`（`IsRef` 赋值）：
  * 目标必须是当前区域中登记的 ref 局部变量，否则 `RAII0010`；
  * 以目标的嵌套层级过滤当前有效符号表，再检查 `y`。
* 普通赋值的**值**会被检查，目标由收集阶段检查。
* 读取一个非 ref 局部变量或 `out` 参数时，它必须登记在当前有效的所有权区域中，否则
  `RAII0011`。
* 有效符号只登记在 `try` 区域中。`finally` 中的释放调用本身不按引用源检查；`finally` 中的
  其他读取（包括释放之后调用该对象的方法）会报告 `RAII0011`。
* 读取被跟踪类型的字段或自动属性总是 `RAII0011`。
* 其余子操作递归检查。

每个块还会递归分析其中的匿名函数（lambda）；局部函数在 `AnalyzeRegion` 中按区域递归，
二者各自拥有独立的控制流图和 walker。

### 5.3 Unsafe 处理

分析器入口会跳过位于 `unsafe` 成员或类型中的方法体、构造体、初始化器、特性和属性级表达式体；
`AnalyzeTypeFields` 也会跳过 `unsafe` 类型。

Walker 不扫描 `BasicBlock` 或整个区域来判断它们是否属于 `unsafe`，因为那样会对同一批块反复
扫描，代价过高。`IsInUnsafeContext` 改为在遍历操作时检查其语法祖先：

* `GetAllOwnershipSymbolAssignmentOrDisposeOperation` 和
  `CheckAllOwnershipSymbolReferenceOperation` 在操作入口直接跳过 `unsafe` 成员或
  `unsafe { }` 块中的操作；
* 局部函数和 lambda 在各自的递归入口检查其声明语法，位于 `unsafe` 上下文时不再新建 walker；
* `unsafe` 操作不会登记为所有权操作，也不会影响其外部安全代码的分析。

## 6. 字段与自动属性

`AnalyzeTypeFields` 只对**被跟踪类型**运行。它遍历类型成员，对类型为被跟踪类型的字段报告
`RAII0014`；自动属性通过其隐式后备字段被识别，报告时使用属性符号和属性的位置。显式写出的
getter / setter 没有隐式后备字段，其方法体按普通访问器分析。

## 7. 规则与实现对照

| 规则 | 主要实现位置 |
| --- | --- |
| `RAII0001`、`RAII0002`、`RAII0003` | `MethodSymbolInfo` 构造函数 |
| `RAII0004` | `AnalyzeRegion` 中的有效符号登记与重复检查 |
| `RAII0005`、`RAII0006` | `AnalyzeBlock` 的无效操作归类 |
| `RAII0007` | `GetAssignmentTargetOwnershipSymbol` |
| `RAII0008` | `CheckArgumentLevel`、接收者检查、`GetOutSymbolFromMethodCall` |
| `RAII0009` | `GetOutSymbolFromMethodCall` |
| `RAII0010` | `CheckAllOwnershipSymbolReferenceOperation` 的 ref 赋值分支 |
| `RAII0011` | `CheckAllOwnershipSymbolReferenceOperation` 的局部变量、字段和自动属性分支，以及 `finally` 中合法释放调用的豁免 |
| `RAII0012`、`RAII0013` | `GetOwnershipSymbolInfoOf` |
| `RAII0014` | `DisposableOwnershipAnalyzer.AnalyzeTypeFields` |
| `RAII0015` | 赋值收集处对 `default` 值的检查 |
| `RAII0016` | `GetAllOwnershipSymbolAssignmentOrDisposeOperation` 的 `isReturnOrAssigned` 复制检查 |

## 8. 限制与设计后果

* 没有状态传播：分支、循环、`goto` 和异常路径都不会改变"某个符号当前是否拥有资源"的结论；
  分析只判断操作形状和区域成员关系。
* 没有移动后使用、泄漏、重复释放或借用生命周期规则。相关场景可能因落在错误区域而被报告为
  `RAII0005` / `RAII0011`，但这不是状态分析。
* 方法调用只使用签名信息（单个所有权输出、参数 `ref` 种类、`this` 级别），不分析被调用方体内
  的副作用。
* 所有权目标仅限非 ref 局部变量与 `out` 参数；`ref` / `in` 参数、ref 局部变量、字段和 `this`
  不能作为赋值或释放目标（`RAII0007`）。
* 按值输入被直接拒绝（`RAII0001`）；按值输出合法，但必须赋给符号（`RAII0009`）。
* 一个错误可能触发多条诊断；例如未受保护的局部变量会在获取处触发 `RAII0005`，并在后续读取处
  触发 `RAII0011`。
* 生成的代码被跳过；`unsafe` 成员或块同样被跳过。
