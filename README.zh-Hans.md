[English](README.md) | 简体中文

# RAIISharp

RAIISharp 是一个 **`探索学习性质的`** Roslyn 分析器，对暴露无参 `Dispose` 方法的 **ref 结构体** 强制一套明确的
所有权规则。这样的值被视为拥有唯一所有者的资源。分析器检查所有权可以采取的形状：局部变量
获得所有权后，必须由紧随其后的 `try`/`finally` 释放（或由 `using` 等等价降级形式释放）；
所有权值不存放在字段中；所有权输入通过引用传递；一个方法至多通过一个通道产生所有权。

该检查是刻意保持结构化的：它依据 Roslyn 的控制流区域验证所有权操作的形状，而不是在分支和
循环中模拟每一个值的状态。下文列出的 16 条规则就是完整的约定；特别地，分析器没有专门的
移动后使用、泄漏、重复释放或借用生命周期诊断。

## 被跟踪的类型

```csharp
internal ref struct Frame
{
    public Frame(int id) { }
    public void Render() { }
    public void Dispose() { }
}
```

只有当 `ref struct` 暴露非私有的、无参数的 `void Dispose` 方法时才会被跟踪；实现了
`System.IDisposable`（包括 C# 13 起允许的显式实现）同样算数。类是垃圾回收管理的引用，普通
结构体可以自由复制，而只提供 `DisposeAsync` 或没有 `Dispose` 的 ref 结构体不在跟踪范围内。

无论声明在什么类型中，所有方法体都会被检查：方法、构造函数、属性与索引器访问器、初始化器、
局部函数和 lambda 都在内。生成的代码会被跳过。值只按类型被跟踪，不需要任何特性或标记。

所有权值只跟踪非 ref 局部变量、`out` 参数和返回值。被跟踪类型不能声明所有权类型的字段或自动属性
（`RAII0014`）。

## 规则

| ID | 规则 | 触发条件 |
| --- | --- | --- |
| `RAII0001` | 所有权输入未通过引用传递 | 被跟踪类型的参数按值传递。 |
| `RAII0002` | 方法有多个所有权输出 | 方法有不止一个所有权输出，例如两个 `out` 参数，或一个 `out` 参数加一个返回值。 |
| `RAII0003` | 方法混合按值和按引用的所有权输出 | 方法已有一个所有权输出，同时又通过 `ref` 或 `ref readonly` 返回被跟踪的值。 |
| `RAII0004` | 无效的所有权区域 | 某个释放 `try` 登记了一个已经被外层释放 `try` 保护的符号。 |
| `RAII0005` | 无效的所有权操作 | 所有权赋值或 `Dispose` 调用不属于可识别的获取或释放。 |
| `RAII0006` | 无效的 out 位置 | 一次 `out` 写入产生了所有权值，但它不是方法被识别的唯一输出。 |
| `RAII0007` | 无效的所有权目标 | 所有权赋值或释放的目标不是非 ref 局部变量或 `out` 参数。 |
| `RAII0008` | 所有权结果引用级别不匹配 | 所有权结果在比上下文要求更弱的引用级别上被使用。 |
| `RAII0009` | 所有权结果未赋给符号 | 按值产生的所有权结果没有被赋给符号就被使用。 |
| `RAII0010` | 无效的 ref 赋值目标 | `ref` 赋值没有重新绑定一个被跟踪的 ref 局部变量。 |
| `RAII0011` | 无效的引用源 | 被跟踪的符号在其释放 `try` 之外被读取（`finally` 中的释放调用本身除外），或读取了所有权类型的字段/自动属性。 |
| `RAII0012` | 释放 try 有多个入口路径 | 释放 `try` 有不止一个入口路径，或某个入口路径不是以获取被释放符号的操作结束。 |
| `RAII0013` | 无效的释放 | `finally` 以一次释放结束，但它无法与同一符号的唯一获取配对。 |
| `RAII0014` | 成员不能持有所有权值 | 被跟踪的 ref 结构体声明了所有权类型的字段或自动属性。 |
| `RAII0015` | 所有权值被赋为 default | 对所有权槽赋值 `default`。 |
| `RAII0016` | 所有权实例被复制 | 已有的所有权局部变量、参数或 `this` 被赋给所有权槽位或按值返回。 |

所有规则默认都是 **警告**（Warning）级别。

## 方法签名

所有权输入必须通过引用传递。按值传递被跟踪的值会被拒绝，请使用 `ref`、`in`、`ref readonly` 或 `out`：

```csharp
void Create(out Frame frame) => frame = new Frame(); // 一个输出
Frame Make() => new Frame();                          // 一个输出
void Read(in Frame frame) => frame.Render();          // 只读输入
void Mutate(ref Frame frame) => frame.Render();       // 引用输入
void Consume(Frame frame) => frame.Render();          // RAII0001：按值输入
```

一个方法只能通过**一个**通道产生所有权。通道包括：单个 `out` 参数、一个返回值（按值、`ref`
或 `ref readonly`），以及被跟踪类型的构造函数所构造出的实例。两个输出会报告 `RAII0002`；
已有输出同时又按引用返回会报告 `RAII0003`。

按值产生的所有权结果必须赋给符号：

```csharp
Make();          // RAII0009：结果没有赋给任何符号
var frame = Make();
try
{
    frame.Render();
}
finally
{
    frame.Dispose();
}
```

同样的规则也适用于直接使用一个产生所有权的表达式，例如把它作为参数，或作为方法调用的接收者。

## 释放 `try` 区域

获得所有权的局部变量必须由 `try` 释放，且由其 `finally` 完成释放：

```csharp
var frame = new Frame(0);
try
{
    frame.Render();
}
finally
{
    frame.Dispose();
}
```

这个 `try` 要构成释放区域，必须满足：

* 获取操作必须是紧挨在 `try` 之前的最后一条操作，且 `try` 只有一个入口路径（`RAII0012`）；
* `finally` 必须在最后一条操作上无条件释放**同一个**符号；当最后一条 `Dispose` 调用无法与获取
  配对时，报告 `RAII0013`；
* 在嵌套的释放区域中再次获取同一个符号会被拒绝（`RAII0004`）。

`using` 与 `using var` 会降级成这种形状，因此可以通过检查。`try`/`catch`/`finally` 同样可以
通过：无论 `catch` 做什么，释放都必须发生在 `finally` 中。

获取语句本身会被识别为释放区域的入口。除此之外，目标受支持、但不属于可识别获取或释放的所有权
赋值与 `Dispose` 调用是 `RAII0005`（`out` 写入是 `RAII0006`），受保护区域之外的读取是
`RAII0011`：

```csharp
void Misuse()
{
    var frame = new Frame(0); // RAII0005：后面没有释放 try
    frame.Render();           // RAII0011：frame 未受保护
    frame.Dispose();          // RAII0005：不是可识别的释放
}
```

只有非 ref 局部变量或 `out` 参数可以作为所有权赋值或释放的目标。把 `ref`/`in` 参数、ref
局部变量、字段或 `this` 用作该目标会报告 `RAII0007`。

`out` 也会在调用方一侧产生所有权。方法唯一的 `out` 所有权参数可以直接赋值，随后调用方把声明
的局部变量当作新的所有者：

```csharp
static void Create(out Frame frame) => frame = new Frame();

static void Use()
{
    Create(out var frame);
    try
    {
        frame.Render();
    }
    finally
    {
        frame.Dispose();
    }
}
```

额外的 `out` 所有权参数会在签名处报告 `RAII0002`，多出来的那次写入会报告 `RAII0006`。

## 引用级别

级别顺序是 **持有 > 引用 > 只读引用**。按值产生的结果是持有，`ref` 产生的结果是引用，`in` 或
`ref readonly` 产生的结果是只读引用。把更强的级别用在要求更弱级别的位置是允许的，反过来不行。

分析器会对照参数的 `ref` 种类检查实参，在调用成员时检查接收者，并拒绝把按引用产生的结果赋给
按值所有权槽。当一个所有权结果只能作为只读引用使用时，调用可变成员或把它当作所有权值就是
`RAII0008`：

```csharp
interface IFactory
{
    ref readonly Frame Get(ref Frame frame);
}

void M(IFactory factory)
{
    var frame = new Frame(0);
    try
    {
        factory.Get(ref frame).Render(); // RAII0008：结果是只读引用，但需要可变成员
    }
    finally
    {
        frame.Dispose();
    }
}
```

通过只读引用读取是允许的；`in` 与 `ref readonly` 属于同一级别。`ref` 赋值只能重新绑定 ref
局部变量，重新绑定 `ref` 参数会被拒绝：

```csharp
void Rebind(ref Frame first, ref Frame second)
{
    ref Frame current = ref first;
    current = ref second; // 有效：current 是被跟踪的 ref 局部变量
}

void Invalid(ref Frame first, ref Frame second)
{
    first = ref second;   // RAII0010：ref 参数不是可重新绑定的目标
}
```

## 字段、自动属性与 `default`

被跟踪的 ref 结构体不能用字段或自动属性保存所有权值：

```csharp
ref struct Holder
{
    public Frame Value;             // RAII0014
    public Frame Current { get; }   // RAII0014（自动属性）
    public void Dispose() { }
}
```

这些成员也永远不是有效的引用源，因此读取它们同样会报告 `RAII0011`。请改用局部变量、参数或
返回值。

用 `default` 清空所有权槽会在不释放的情况下丢弃该值，所以即使 C# 接受这种写法，分析器也会拒绝：

```csharp
frame = default; // RAII0015
```

## Unsafe 代码豁免

处于 `unsafe` 上下文中的代码豁免所有规则。低层代码与互操作代码可以借此绕过所有权约束，无需
修改分析器配置。`unsafe` 上下文包括：

* 带有 `unsafe` 修饰符的声明：类型、成员（方法、构造函数、属性……）、访问器或局部函数；
* `unsafe { ... }` 语句块；
* 嵌套在上述任一位置中的代码，包括在其中声明的 lambda 与局部函数。

只有被标记的部分被豁免。`unsafe` 块之前和之后的安全代码仍会被分析，块内的所有权操作也不会
为周围代码登记获取或释放。`unsafe` 成员会跳过其整个方法体，包括其中嵌套的安全块；`unsafe`
类型则整个被跳过，因此它的字段也不会报告 `RAII0014`。

```csharp
unsafe void LowLevel()
{
    var frame = new Frame(0); // 跳过：不要求释放 try
    int* buffer = stackalloc int[1];
    *buffer = 0;
}

void Safe()
{
    var frame = new Frame(0); // RAII0005：仍会被分析
}
```

要在项目中编译这些代码，必须启用 unsafe 代码，可通过
`<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` 或 `/unsafe` 编译器选项。

## 本地化

诊断文本提供**英语**（中性资源）与**简体中文**（`zh-Hans`）两种语言。每条规则的标题、消息与
描述都已翻译，`RAII0008` 消息中嵌入的级别名称（`持有` / `引用` / `只读引用`）同样如此。

Roslyn 在显示诊断时才解析标题、消息与描述，因此使用宿主的界面语言；作为消息参数嵌入的级别名称
则在分析运行时从当前界面区域性读取。要在命令行构建中强制指定语言，使用标准开关：

```bash
DOTNET_CLI_UI_LANGUAGE=zh-CN dotnet build
# warning RAII0005: 'frame' 的所有权操作无效
```

除 `zh-Hans` 之外的语言一律回落到英语中性资源。

资源位于 `src/RAIISharp/Localization/Strings.resx`，简体中文是 `Strings.zh-Hans.resx` 卫星文件。
新增语言只需添加 `Strings.<culture>.resx`，并把生成的 `<culture>/RAIISharp.resources.dll`
与分析器一起打包，其余无需改动：

```xml
<None Include="$(OutputPath)<culture>\$(AssemblyName).resources.dll"
      Pack="true" PackagePath="analyzers/dotnet/cs/<culture>" Visible="false" />
```

## 将分析器接入其他项目

### 构建包

```bash
dotnet pack src/RAIISharp/RAIISharp.csproj -c Release -o artifacts
# artifacts/RAIISharp.0.0.5-alpha.nupkg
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
  <PackageReference Include="RAIISharp" Version="0.0.5-alpha" PrivateAssets="all" />
</ItemGroup>
```

`PrivateAssets="all"` 会让分析器不进入你自己包的公开依赖面，同时对当前项目依然生效。

从本地文件夹源安装：

```bash
dotnet nuget add source ./artifacts --name raiisharp-local
dotnet add package RAIISharp --version 0.0.5-alpha --source ./artifacts
```

任何 NuGet 源都可以用同样的方式（私有 Azure Artifacts、GitHub Packages、nuget.org……）。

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
dotnet_diagnostic.RAII0005.severity = error   # 未受保护的所有权操作会中断构建
dotnet_diagnostic.RAII0001.severity = none    # 在本项目中允许按值传递所有权输入
dotnet_diagnostic.RAII0011.severity = warning
```

### 兼容性

分析器面向 `netstandard2.0`，并基于 .NET SDK 8.0 的编译器（Roslyn 4.8）构建，适用于
`dotnet build` 这类 .NET 工具链，已验证 .NET 8 与 .NET 10 SDK。低于 Roslyn 4.8 的编译器宿主
无法加载该分析器。

`samples/RAIISharp.Sample` 是一个可构建的示例项目，故意违反规则，用来展示构建时报告出的诊断。

## 分析说明与限制

实现流程与内部数据结构在
[docs/ownership-analysis-workflow.md](docs/ownership-analysis-workflow.md) 中说明。

* 分析是结构化、基于区域的：它验证所有权操作所在的位置及其形状，不会在汇合点、循环或方法调用
  之间跟踪所有权或借用状态。分析器没有专门的释放后使用、移动后使用、资源泄漏或重复释放规则，
  也没有借用生命周期推断；在 `finally` 中释放后继续使用该符号仍会作为无效引用源报告 `RAII0011`。
* 按值传递的所有权输入会被直接拒绝，而不是解释为移动或复制。按值返回的所有权结果则是合法的，
  但必须赋给符号，分析器才能继续跟踪它。
* 所有权目标位置仅限非 ref 局部变量与 `out` 参数。`ref`/`in` 参数可以被读取、可以使用其成员，
  但通过它们进行所有权赋值或释放会报告 `RAII0007`。
* 所有权不能存入字段或自动属性。构造函数、访问器、局部函数、lambda 与初始化器都会作为独立方法体
  被分析。
* 一个错误可能产生不止一条诊断。例如，未受保护的局部变量会在获取处报告 `RAII0005`，并在之后每次
  读取时报告 `RAII0011`。
* 生成的代码会被跳过。`unsafe` 代码同样豁免，详见 [Unsafe 代码豁免](#unsafe-代码豁免)。
* 分析器共包含 16 条规则；规则的标题与严重性列在
  [`AnalyzerReleases.Unshipped.md`](src/RAIISharp/AnalyzerReleases.Unshipped.md) 中。

## 开发

```bash
dotnet build RAIISharp.slnx
dotnet test tests/RAIISharp.Tests/RAIISharp.Tests.csproj
dotnet pack src/RAIISharp/RAIISharp.csproj -c Release -o artifacts
```

规则测试位于 `tests/RAIISharp.Tests/RuleTests.cs` 与
`tests/RAIISharp.Tests/ComplexRuleTests.cs`，诊断文本由
`LocalizationTests.cs` 断言。
