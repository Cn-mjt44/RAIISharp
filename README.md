English | [简体中文](README.zh-Hans.md)

# RAIISharp

RAIISharp is a Roslyn analyzer **`learning project`**, that enforces an explicit ownership discipline for disposable
**ref structs**. A `ref struct` that exposes a parameterless `Dispose` method is treated as a
resource with one owner. The analyzer checks the shapes that ownership may take: an owned local is
released by a `try`/`finally` immediately after it is acquired (or by an equivalent lowering such
as `using`), ownership does not live in fields, ownership inputs are passed by reference, and a
method produces ownership through at most one channel.

The check is deliberately structural. It validates the shape of ownership operations against
Roslyn's control-flow regions rather than simulating every value through branches and loops. The
16 rules listed below are the complete contract; in particular, there are no dedicated
use-after-move, leak, double-dispose or borrow-lifetime diagnostics.

## Tracked types

```csharp
internal ref struct Frame
{
    public Frame(int id) { }
    public void Render() { }
    public void Dispose() { }
}
```

Only a `ref struct` with a non-private, parameterless, `void` `Dispose` method is tracked. An
implementation of `System.IDisposable`, including an explicit implementation allowed since C# 13,
also counts. Classes are garbage-collected references, ordinary structs are freely copyable, and a
ref struct with only `DisposeAsync` or without `Dispose` is not tracked.

Every method body is inspected, wherever it is declared: methods, constructors, property and
indexer accessors, initializers, local functions and lambdas. Generated code is skipped. A value
is tracked only through its type; no attribute or marker is required.

Ownership values are tracked in non-ref locals, `out` parameters and return values. A tracked type
may not declare a field or auto-property of an ownership type (`RAII0014`).

## Rules

| ID | Rule | Fires when |
| --- | --- | --- |
| `RAII0001` | Ownership input is not passed by reference | A parameter of a tracked type is passed by value. |
| `RAII0002` | Method has multiple ownership outputs | A method has more than one ownership output, such as two `out` parameters or an `out` parameter plus a return value. |
| `RAII0003` | Method mixes ownership value and reference outputs | A method that already has an ownership output also returns a tracked value by `ref` or `ref readonly`. |
| `RAII0004` | Invalid ownership region | A releasing `try` registers a symbol that is already guarded by an enclosing releasing `try`. |
| `RAII0005` | Invalid ownership operation | An ownership assignment or `Dispose` call is not part of a recognised acquisition or release. |
| `RAII0006` | Invalid out position | An `out` write produces an ownership value that is not the method's single recognised output. |
| `RAII0007` | Invalid ownership target | The target of an ownership assignment or disposal is not a non-ref local or an `out` parameter. |
| `RAII0008` | Ownership result reference level mismatch | An ownership result is used at a weaker reference level than the context requires. |
| `RAII0009` | Ownership result is not assigned to a symbol | A by-value ownership result is used without being assigned to a symbol. |
| `RAII0010` | Invalid ref assignment target | A `ref` assignment does not rebind a tracked ref local. |
| `RAII0011` | Invalid ref source | A tracked symbol is read outside its releasing `try` (the releasing `Dispose` in `finally` is exempt), or a field/auto-property of an ownership type is read. |
| `RAII0012` | Multiple try entry paths | A releasing `try` has more than one entry path, or an entry path does not end with the acquisition of the disposed symbol. |
| `RAII0013` | Invalid dispose | The `finally` ends with a disposal, but it cannot be paired with a single acquisition of the same symbol. |
| `RAII0014` | Member cannot hold an ownership value | A tracked ref struct declares a field or auto-property of an ownership type. |
| `RAII0015` | Ownership value assigned default | `default` is assigned to an ownership slot. |
| `RAII0016` | Ownership instance is copied | An existing ownership local, parameter or `this` is assigned to an owner slot or returned by value. |

Every rule is enabled by default at **Warning** severity.

## Method signatures

An ownership input must be passed by reference. Passing a tracked value by value is rejected, so
use `ref`, `in`, `ref readonly` or `out`:

```csharp
void Create(out Frame frame) => frame = new Frame(); // one output
Frame Make() => new Frame();                          // one output
void Read(in Frame frame) => frame.Render();          // read-only input
void Mutate(ref Frame frame) => frame.Render();       // reference input
void Consume(Frame frame) => frame.Render();          // RAII0001: by-value input
```

A method may produce ownership through **one** channel. The channels are a single `out` parameter,
a return value (by value, `ref`, or `ref readonly`), and, for a constructor of a tracked type, the
constructed instance. Two outputs are reported as `RAII0002`; combining an existing output with a
by-reference return is reported as `RAII0003`.

A by-value ownership result must be assigned to a symbol:

```csharp
Make();          // RAII0009: the result is not assigned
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

The same rule applies when a value-producing ownership expression is used directly, for example
as an argument or as the receiver of an invocation.

## Releasing `try` regions

An owned local must be released by a `try` whose `finally` disposes it:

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

For that `try` to count as a releasing region:

* its acquisition must be the last operation before the `try`, and the `try` must have a single
  entry path (`RAII0012`);
* the `finally` must unconditionally dispose the **same** symbol as its last operation; when a final
  `Dispose` call cannot be paired with the acquisition, `RAII0013` is reported;
* acquiring the same symbol again in a nested releasing region is rejected (`RAII0004`).

`using` and `using var` lower to this shape and are accepted. A `try`/`catch`/`finally` is accepted
too: the release has to happen in the `finally`, regardless of what the `catch` does.

The acquisition statement is recognised as the entry of the releasing region. Any ownership
assignment or `Dispose` call with a supported target that is not part of a recognised acquisition or
release is `RAII0005` (or `RAII0006` for an `out` write); a read outside the guarded region is
`RAII0011`:

```csharp
void Misuse()
{
    var frame = new Frame(0); // RAII0005: no releasing try follows
    frame.Render();           // RAII0011: frame is not guarded
    frame.Dispose();          // RAII0005: not a recognised release
}
```

Only a non-ref local or an `out` parameter can be the target of an ownership assignment or
disposal. A `ref`/`in` parameter, a ref local, a field or `this` used that way is reported as
`RAII0007`.

`out` produces ownership on the caller side as well. The method's single `out` ownership parameter
may be assigned directly, and the caller then treats the declared local as the new owner:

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

An additional `out` ownership parameter is reported at the signature as `RAII0002`; its extra write
is reported as `RAII0006`.

## Reference levels

The level hierarchy is **owner > reference > read-only reference**. An expression is an owner when
it is produced by value, a reference when it is produced by `ref`, and a read-only reference when
it is produced by `in` or `ref readonly`. Using a stronger level where a weaker one is required is
allowed; the reverse is not.

The analyzer checks arguments against the parameter's `ref` kind, checks the receiver when calling a
member, and rejects assigning a by-reference result to a by-value ownership slot. When an ownership
result is available only as a read-only reference, calling a mutable member or taking the value as
an owner is `RAII0008`:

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
        factory.Get(ref frame).Render(); // RAII0008: read-only result, mutable member required
    }
    finally
    {
        frame.Dispose();
    }
}
```

Reading through a read-only reference is fine; `in` and `ref readonly` are the same level.
A `ref` assignment only rebinds a ref local. Rebinding a `ref` parameter is rejected:

```csharp
void Rebind(ref Frame first, ref Frame second)
{
    ref Frame current = ref first;
    current = ref second; // valid: current is a tracked ref local
}

void Invalid(ref Frame first, ref Frame second)
{
    first = ref second;   // RAII0010: a ref parameter is not a rebindable target
}
```

## Fields, auto-properties and `default`

A tracked ref struct may not store ownership values in fields or auto-properties:

```csharp
ref struct Holder
{
    public Frame Value;             // RAII0014
    public Frame Current { get; }   // RAII0014 (auto-property)
    public void Dispose() { }
}
```

Such members are also never a valid reference source, so reading them is `RAII0011` as well. Use a
local, a parameter or a return value instead.

Clearing an ownership slot with `default` drops the value without disposing it, so it is rejected
even where C# accepts it:

```csharp
frame = default; // RAII0015
```

## Unsafe code

Code in an `unsafe` context is exempt from every rule. This lets low-level and interop code bypass
the ownership discipline without configuring the analyzer. An unsafe context is:

* a declaration marked `unsafe`: a type, a member (method, constructor, property, ...), an accessor
  or a local function;
* an `unsafe { ... }` statement block;
* any code nested inside one of the above, including lambdas and local functions declared there.

Only the marked part is exempt. Safe code before and after an `unsafe` block is still analyzed, and
ownership operations inside the block do not register as acquisitions or releases for the
surrounding code. An `unsafe` member skips its whole body, including nested safe blocks; an
`unsafe` type is skipped entirely, so its fields do not produce `RAII0014` either.

```csharp
unsafe void LowLevel()
{
    var frame = new Frame(0); // skipped: no releasing try is required
    int* buffer = stackalloc int[1];
    *buffer = 0;
}

void Safe()
{
    var frame = new Frame(0); // RAII0005: still analyzed
}
```

The project must enable unsafe code for this to compile, through
`<AllowUnsafeBlocks>true</AllowUnsafeBlocks>` or the `/unsafe` compiler option.

## Localization

Diagnostic text ships in **English** (the neutral resources) and **Simplified Chinese**
(`zh-Hans`). The title, message and description of every rule are translated, including the level
names embedded in `RAII0008` messages (`owner` / `reference` / `read-only reference`).

Roslyn resolves the title, message and description when a diagnostic is rendered, so the host's UI
language is used. The level names embedded as message arguments are read from the current UI
culture when the analysis runs. To force a language for a CLI build, set the standard switch:

```bash
DOTNET_CLI_UI_LANGUAGE=zh-CN dotnet build
# warning RAII0005: 'frame' 的所有权操作无效
```

Any culture other than `zh-Hans` falls back to the neutral English resources.

The strings live in `src/RAIISharp/Localization/Strings.resx`; Simplified Chinese is the
`Strings.zh-Hans.resx` satellite. To add a language, add `Strings.<culture>.resx`, pack the
generated `<culture>/RAIISharp.resources.dll` next to the analyzer, and nothing else changes:

```xml
<None Include="$(OutputPath)<culture>\$(AssemblyName).resources.dll"
      Pack="true" PackagePath="analyzers/dotnet/cs/<culture>" Visible="false" />
```

## Attaching the analyzer to another project

### Build the package

```bash
dotnet pack src/RAIISharp/RAIISharp.csproj -c Release -o artifacts
# artifacts/RAIISharp.0.0.5-alpha.nupkg
```

The package contains the analyzer plus one satellite assembly per translated language:

| Path | Purpose |
| --- | --- |
| `analyzers/dotnet/cs/RAIISharp.dll` | the analyzer, loaded by the compiler only |
| `analyzers/dotnet/cs/zh-Hans/RAIISharp.resources.dll` | Simplified Chinese diagnostic text |

No runtime dependency on Roslyn is added to your application, and the analyzer assembly is never
copied to the output folder.

### Install it

```xml
<ItemGroup>
  <PackageReference Include="RAIISharp" Version="0.0.5-alpha" PrivateAssets="all" />
</ItemGroup>
```

`PrivateAssets="all"` keeps the analyzer out of the public dependency surface of your own package,
while still applying to the current project.

From a local folder feed:

```bash
dotnet nuget add source ./artifacts --name raiisharp-local
dotnet add package RAIISharp --version 0.0.5-alpha --source ./artifacts
```

Any NuGet feed works the same way (private Azure Artifacts, GitHub Packages, nuget.org, ...).

### Install from source instead

```xml
<ItemGroup>
  <ProjectReference Include="..\src\RAIISharp\RAIISharp.csproj"
                    OutputItemType="Analyzer"
                    ReferenceOutputAssembly="false" />
</ItemGroup>
```

`OutputItemType="Analyzer"` wires the project in as a compile-time component while
`ReferenceOutputAssembly="false"` keeps the analyzer implementation out of your output.

### Tune severities

Every rule is configurable through `.editorconfig`:

```ini
root = true

[*.cs]
dotnet_diagnostic.RAII0005.severity = error   # unguarded ownership operations break the build
dotnet_diagnostic.RAII0001.severity = none    # allow by-value ownership inputs in this project
dotnet_diagnostic.RAII0011.severity = warning
```

### Compatibility

The analyzer targets `netstandard2.0` and builds against Roslyn 4.8, the compiler of the .NET SDK
8.0. It is meant for .NET tooling such as `dotnet build` and is verified with the .NET 8 and .NET
10 SDKs. Compiler hosts older than Roslyn 4.8 cannot load this analyzer.

`samples/RAIISharp.Sample` is a buildable playground that intentionally violates the rules and
shows the diagnostics a build reports.

## Analysis notes and limits

The implementation is described in more detail in
[docs/ownership-analysis-workflow.md](docs/ownership-analysis-workflow.md) (in Chinese).

* The analysis is structural and region-based. It validates where ownership operations sit and
  what shape they form; it does not track ownership or borrow state through joins, loops or method
  calls. There is no dedicated use-after-dispose, use-after-move, resource leak or double-dispose
  rule and no borrow-lifetime inference; using a symbol after its `finally` dispose is still an
  invalid ref source (`RAII0011`).
* A by-value ownership input is rejected rather than interpreted as a move or a copy. A by-value
  ownership result, however, is legal, but it has to be assigned to a symbol so the analysis can
  follow it.
* Ownership target positions are limited to non-ref locals and `out` parameters. `ref`/`in`
  parameters may be read and may have members used, but an ownership assignment or disposal through
  them is `RAII0007`.
* Ownership cannot be stored in fields or auto-properties. Constructors, accessors, local functions,
  lambdas and initializers are all analyzed as separate bodies.
* A single mistake can produce more than one diagnostic. For example, an unguarded local reports
  `RAII0005` at its acquisition and `RAII0011` at each later read.
* Generated code is skipped. `unsafe` code is exempt as well; see [Unsafe code](#unsafe-code).
* The analyzer ships 16 rules; their titles and severities are listed in
  [`AnalyzerReleases.Unshipped.md`](src/RAIISharp/AnalyzerReleases.Unshipped.md).

## Development

```bash
dotnet build RAIISharp.slnx
dotnet test tests/RAIISharp.Tests/RAIISharp.Tests.csproj
dotnet pack src/RAIISharp/RAIISharp.csproj -c Release -o artifacts
```

The rule tests are in `tests/RAIISharp.Tests/RuleTests.cs` and
`tests/RAIISharp.Tests/ComplexRuleTests.cs`. The diagnostic text is asserted by
`LocalizationTests.cs`.
