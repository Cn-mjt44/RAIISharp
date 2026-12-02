[English](README.md) | 简体中文

# RAIISharp

一个对暴露无参 `Dispose` 方法的**ref 结构体**（栈上值类型）应用 Rust 风格所有权分析的 Roslyn 分析器。

该模型的适用范围刻意保持狭窄：它强制程序保持单一所有者、树状结构，使释放后使用（use-after-dispose）、
重复释放（double-dispose）、资源泄漏和悬垂引用成为编译期诊断。任何会破坏这棵树的行为
（别名、复制所有者、通过引用取走整个值）都会被直接拒绝，而不是被跟踪。

## 设计原则

1. **访问级别恰好只有三种：持有 > 引用 > 只读引用。** 只有持有级别会释放、转移资源，或在作用域结束时被释放。
   引用可以读取成员、写入成员并释放；只读引用只能读取。
2. **高等级可以作为任意低等级使用。** 持有者可以绑定到 `ref` 或 `in`，`ref` 可以绑定到 `ref readonly`，
   但只读引用永远不会变成引用。C# 在编译期已经拒绝大多数升级，本模型只是把这个顺序明确表达出来。
3. **`ref` 返回值必须借用比调用存活更久的东西。** 返回的引用必须来自 `ref`/`in` 参数或 `this`，
   并且 C# 还会额外强制执行作用域规则。
4. **持有值只能在"会释放它的 try"内使用。** 值被获取之后，对它每一次读取都必须位于某个 `try` 块中，
   而配对的 `finally` 必须无条件释放它，这样异常永远不会跳过释放。只在从不使用该值时允许直接释放；
   被移交出去（返回、按值传参、写入 `out` 参数）的值由接收方负责。
5. **引用永远不会被整体赋值。** `ref` 局部变量、`ref`/`in` 参数和 `this` 都是引用：它们只能用
   `ref` 重新绑定（`r = ref other`），或者修改其成员。给本身持有可释放结构体的成员赋值同样会被拒绝，
   因为那属于需要持有级别的成员转移。
6. **整体赋值一个可释放值就是复制，因此只有 unsafe 代码才能通过引用这么做。** 只有持有槽可以接收
   整个被跟踪的值。把赋值放进 `unsafe` 中即可退出检查。
7. **`this` 是一个输入参数。** 在普通成员中它是引用；在 `readonly` 成员或 `readonly ref struct` 中它是只读引用；
   在构造函数和 `Dispose` 中，它是持有其字段的实例的所有者。类的 `this` 同样持有其字段，只是类永远不能
   拥有 ref 结构体字段。
8. **成员的可达级别永远不会高于命名它的符号的级别。** `this` 的字段具有 `this` 的级别（字段为 `readonly`
   时降为只读引用），通过引用访问到的成员仍然是引用。
9. **所有方法体都会被分析，但只有暴露无参 `Dispose` 方法的 `ref struct` 符号会被跟踪。** 检查跟随值本身，
   因此类、普通结构体或另一个 ref 结构体的方法只要声明、借用、移动或消耗了这类值，就会被检查。类本身是
   普通的垃圾回收引用，普通结构体是可自由复制的值，仅支持异步释放的情况不在范围内；没有出现过被跟踪
   值的方法体不会被报告。判定依据是 `Dispose` 方法而不是 `IDisposable`：C# 13 之前 ref 结构体无法实现
   接口，而 `using` 绑定的也正是这个模式。
10. **unsafe 代码豁免。** `unsafe` 成员或 `unsafe` 块中的任何内容都不被分析。

## 每个操作的含义

| 写法 | 含义 |
| --- | --- |
| `var a = new S();` | `a` 成为一个新值的所有者。 |
| `a = b;`（`a` 是持有者） | 所有权从 `b` **移动**到 `a`；此后 `b` 失效。持有资源的结构体永远不会是 `Copy`。 |
| `a = b;`（`a` 是引用） | **拒绝**（`RAII0012`）：整体赋值即复制。请用 `ref` 重新绑定，或改为写入成员。 |
| `ref S r = ref d;` | 引用型局部变量（独占）。 |
| `ref readonly S r = ref d;` | 只读引用型局部变量。 |
| `r = ref other;` | 重新绑定引用；所有权不变。 |
| `a.Field = b;` | `a` 是持有者时允许。若 `a` 只是引用且 `Field` 持有被跟踪的值，则**拒绝**（`RAII0012`）。 |
| `var x = a.F;` | **拒绝**（`RAII0010`）：持有型值不能被复制出成员。 |
| `x.Dispose()` | 消耗该值。需要引用级别或更高。 |
| `using` / `using var` | 在作用域结束时消耗持有者，适用于每条退出路径；它会被降级成模型要求的 `try`/`finally`。 |
| `try { 使用 } finally { d.Dispose(); }` | 持有值唯一允许的使用形态（否则报告 `RAII0014`）。 |
| `try { 使用 } catch { }` 之后 `d.Dispose()` | **拒绝**（`RAII0014`）：成功路径不会执行 `catch`，释放可能被跳过。 |
| `finally { if (c) d.Dispose(); }` | **拒绝**（`RAII0014`）：条件释放会留下未释放的路径。 |
| `return x;` | 把 `x` 移动给调用方。 |
| `M(out x)` | 转移所有权：`x` 原来的值被丢弃，`x` 接收新的所有者。 |
| `void M(S value)` | **传入转移。** 调用点移动实参，被调用方必须消耗 `value`。 |
| `S M()` | **传出转移。** 调用方获得所有者。 |
| `void M(ref S value)` | 引用：可读取、可写入成员、可释放；永远不会被转移或整体重新赋值。 |
| `void M(in S value)` / `ref readonly S value` | 只读引用：可读取，永远不可写入或消耗。 |
| 普通成员中的 `this` | 引用：成员可读、可写、可释放。 |
| `readonly` 成员或 `readonly struct` 中的 `this` | 只读引用：成员只能读取。 |
| 构造函数、`Dispose` 或类成员中的 `this` | 实例及其字段的所有者。 |

### 借用规则

* 借用在借用者的最后一次使用处之前一直存活；之后持有者可以再次被写入。
* 引用存活期间，持有者不能被读取、移动、释放或再次借用。
* 只读引用允许通过持有者读取，但禁止写入、释放或移动它。
* 释放属于写入：需要引用级别或更高。转移所有权需要持有级别，因此 `ref` 参数、引用型局部变量和
  非 readonly 的 `this` 可以释放值，但永远无法把它移出。
* `ref` 返回值必须借用某个引用型输入（`ref`/`in` 参数或 `this` 的成员）。对被跟踪的值而言 C# 本身就会拒绝
  其余情况：局部变量不能通过 `ref` 返回，ref 结构体也不能是静态字段或类字段，因此无需额外诊断。
* 捕获（lambda、局部函数）在底层会变成成员引用，但 C# 本身就禁止捕获 ref 结构体，因此被跟踪的值永远不会被捕获。
* `ref` / `ref readonly` 字段不能借用被跟踪的值（`RAII0013`）：成员只能持有它自己的值，借用不能存进成员。
  当前 C# 已经用 `CS9050` 禁止 `ref` 字段引用 ref 结构体，因此这条规则是防御性的，现有代码无法触发它。

## 规则

| ID | 严重性 | 说明 |
| --- | --- | --- |
| `RAII0001` | 警告 | 持有值在移动后被使用 |
| `RAII0002` | 信息 | 持有值可能在移动后被使用 |
| `RAII0003` | 警告 | 持有值发生泄漏（从未使用且从未释放） |
| `RAII0004` | 信息 | 持有值可能泄漏 |
| `RAII0005` | 警告 | 持有值被重复释放 |
| `RAII0006` | 警告 | 借用逃逸到成员中 |
| `RAII0007` | 警告 | 借用仍存活时持有值被使用、移动或释放 |
| `RAII0008` | 警告 | 借用值被消耗 |
| `RAII0009` | 警告 | 持有值未释放即被覆盖 |
| `RAII0010` | 警告 | 持有值被从成员中复制 |
| `RAII0011` | 警告 | 引用级别不能提升 |
| `RAII0012` | 警告 | 可释放值通过引用被整体赋值 |
| `RAII0013` | 警告 | ref 字段借用了被跟踪的值 |
| `RAII0014` | 警告 | 持有值在会释放它的 try 之外被使用 |

## 本地化

诊断文本提供**英语**（中性资源）与**简体中文**（`zh-Hans`）两种语言。所有规则的标题、消息与描述都已翻译，
消息中嵌入的级别名称（`持有` / `引用` / `只读引用`）同样如此。

语言完全由宿主决定：Roslyn 在渲染诊断时才解析文本，因此 `dotnet build`、Visual Studio 与 Rider
都会跟随各自的界面语言，分析器自身从不读取区域设置。要在命令行构建中强制指定语言，使用标准开关：

```bash
DOTNET_CLI_UI_LANGUAGE=zh-CN dotnet build
# warning RAII0005: 持有值 'frame' 被多次释放
```

除 `zh*` 之外的语言一律回落到英语，因此未翻译的区域设置也能拿到完整文本。
繁体中文使用简体表，因为这是当前最接近的可用翻译。

资源位于 `src/RAIISharp/Localization/Strings.resx`，每种语言一个卫星文件。新增语言只需添加
`Strings.<culture>.resx`，并把生成的 `<culture>/RAIISharp.resources.dll` 与分析器一起打包，其余无需改动：

```xml
<None Include="$(OutputPath)<culture>\$(AssemblyName).resources.dll"
      Pack="true" PackagePath="analyzers/dotnet/cs/<culture>" Visible="false" />
```

## 将分析器接入其他项目

### 构建包

```bash
dotnet pack src/RAIISharp/RAIISharp.csproj -c Release -o artifacts
# artifacts/RAIISharp.1.0.0.nupkg
```

该包包含分析器本体，以及每种已翻译语言一个卫星程序集：

| 路径 | 用途 |
| --- | --- |
| `analyzers/dotnet/cs/RAIISharp.dll` | 分析器本体，仅由编译器加载 |
| `analyzers/dotnet/cs/zh-Hans/RAIISharp.resources.dll` | 简体中文诊断文本 |

你的应用不会新增对 Roslyn 的运行时依赖，分析器程序集也不会被复制到输出目录。

### 安装

```xml
<ItemGroup>
  <PackageReference Include="RAIISharp" Version="1.0.0" PrivateAssets="all" />
</ItemGroup>
```

`PrivateAssets="all"` 会让分析器不进入你自己包的公开依赖面，同时对当前项目依然生效。

从本地文件夹源安装：

```bash
dotnet nuget add source ./artifacts --name raiisharp-local
dotnet add package RAIISharp --version 1.0.0 --source ./artifacts
```

任何 NuGet 源都可以用同样的方式（私有 Azure Artifacts、GitHub Packages、nuget.org……）。

```csharp
// 按值参数会取得所有权；被调用方必须消耗它。
void Consume(Frame frame) => frame.Dispose();

// ref / in 决定引用级别。
void Mutate(ref Frame frame) => frame.Dispose();
void Inspect(in Frame frame) => frame.Render();

ref struct Canvas
{
    private Frame _current;

    // 构造函数中的 `this` 是持有者，因此可以接收整个 frame。
    public Canvas(Frame current) => _current = current;

    // 普通成员中的 `this` 是引用：可以读取成员并释放。
    public void Inspect() => _current.Render();
    public void Dispose() => _current.Dispose();

    // 不能通过引用整体赋值一个可释放值。
    public void Reset() => _current = new Frame(0); // RAII0012
}
```

### 改为从源码引用

```xml
<ItemGroup>
  <ProjectReference Include="..\src\RAIISharp\RAIISharp.csproj"
                    OutputItemType="Analyzer"
                    ReferenceOutputAssembly="false" />
</ItemGroup>
```

`OutputItemType="Analyzer"` 把该项目作为编译期组件接入，而 `ReferenceOutputAssembly="false"`
让分析器实现不进入你的输出。

### 调整严重性

每条规则都可以通过 `.editorconfig` 配置：

```ini
root = true

[*.cs]
dotnet_diagnostic.RAII0003.severity = error   # 泄漏会中断构建
dotnet_diagnostic.RAII0002.severity = warning
dotnet_diagnostic.RAII0004.severity = none    # 隐藏“可能泄漏”
```

### 兼容性

分析器面向 `netstandard2.0`，并基于 Roslyn 4.8 构建，因此可以在 **.NET SDK 8.0 及更高版本** 和
**Visual Studio 2022 17.8 及更高版本** 中加载。已通过使用 .NET 8 与 .NET 10 SDK 构建消费方项目
完成验证。

`samples/RAIISharp.Sample` 故意违反规则，展示了构建时报告出的诊断。

## 分析说明与限制

控制流图驱动的设计（基本块与边、独立的 finally 区域、handler 播种、两遍不动点）在
[docs/ownership-analysis-workflow.md](docs/ownership-analysis-workflow.md) 中有详细解释。

* 无论方法声明在什么类型中，所有方法体都会被分析。只有暴露无参 `Dispose` 方法的 ref 结构体符号会被跟踪，
  因此类、普通结构体（即使实现了 `IDisposable`）以及没有 `Dispose` 的 ref 结构体本身永远不会成为持有者，
  但它们所使用的被跟踪 ref 结构体仍会被检查。
* 声明在方法体之外的被跟踪 ref 结构体（例如另一个 ref 结构体的字段）只会通过访问它的代码被观察到。
* 每个被分析的方法体都会沿着编译器为其构建的控制流图单独遍历：块的状态是其所有前驱交出的状态的
  合并，因此某个分支上的移动只会让该值在汇合点之后成为“可能已移动”。局部函数和 lambda 是隐藏成员，
  各自拥有独立的控制流图。
* 循环是控制流图中的一个环，会被迭代到状态不再变化为止，因此循环体中的移动会在下一次迭代中报告为
  “可能已移动”，而不是确定的误用。
* 异常流仅针对显式 `throw`、`using`、`lock` 以及 `try/finally` 清理建模。`catch` 与过滤器从进入
  `try` 时的状态开始，因为异常可能在任何位置中断它。被调用方法抛出的异常不在建模范围内。
* 按值结构体参数会取得所有权，所以传入局部变量就是移动它。若要传只读引用请改用 `in` /
  `ref readonly`，传引用则用 `ref`。
* `this` 在普通结构体成员中是引用，在 readonly 成员中是只读引用，因此释放字段不需要额外标注，
  而 readonly 成员只能读取它；构造函数、`Dispose` 以及类的 `this` 都是持有其字段的实例，
  可以向字段整体赋值。除此之外，只有持有者（构造函数或持有槽）才能把整个被跟踪的值存入成员；
  类不能拥有 ref 结构体字段，因此实际能这样做的是 ref 结构体的构造函数与 `Dispose`。
* 即使位于 `Dispose` 中，`readonly` 字段仍然是只读引用，因为释放它只会释放一个防御性副本。
  在 `readonly ref struct` 中所有字段都是 readonly，因此它的 `Dispose` 无法释放成员（`RAII0008`）。
* try 规则按"读取"检查：读取所在的块必须位于某个 `Try` 区域内，且与其配对的 `Finally` 在每条路径上都会
  释放该值。`catch`、`lock` 体、`catch` 过滤器以及 finally 区域自身都不算这样的 try。移动不属于使用
  （义务随值转给目标），被带出方法的值（返回、按值传参、写入 `out` 参数）同样豁免。
* 只要值被读取过，诊断就落在使用处，泄漏规则对它保持沉默；泄漏规则只负责从未被读取、也从未被释放的值。
* 通过引用整体赋值一个可释放结构体（`r = value`、`alias.Member = value`）会报告 `RAII0012`；
  用 `ref` 重新绑定以及不携带所有权的成员写入是允许的。
* `RAII0006` 在把引用存入成员时触发，因为成员的生命周期长于借用。闭包与 ref 返回不会产生它：
  ref 结构体不能被闭包捕获，也不能是静态字段或类字段，局部变量同样不能通过 `ref` 返回。
