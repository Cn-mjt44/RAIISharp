English | [简体中文](README.zh-Hans.md)

# RAIISharp

A Roslyn analyzer that applies Rust-style ownership analysis to disposable **ref structs** — stack-bound
values that expose a parameterless `Dispose` method. (The examples below use a `ref struct Frame`
that owns a resource and implements `void Dispose()`.)

The model is deliberately narrow: it enforces a single-owner, tree-shaped program so that
use-after-dispose, double-dispose, leaked resources and dangling references become compile-time
diagnostics. Anything that would break the tree (aliasing, copying an owner, taking a whole value
through a reference) is rejected instead of being tracked.

## Design principles

1. **There are exactly three access levels: owner > reference > read-only reference.** Only the
   owner level disposes, transfers or is disposed at scope exit. A reference may read, write members
   and dispose; a read-only reference may only read.
2. **A higher level can be used as any lower one.** An owner may be bound to a `ref` or an `in`, a
   `ref` may be bound to a `ref readonly`, but a read-only reference never becomes a reference. C#
   already rejects most upgrades at compile time; the model keeps the ordering explicit.
3. **A `ref` return must borrow something that outlives the call.** The returned reference has to
   come from a `ref`/`in` parameter or from `this`, and C# additionally enforces the scope rule.
4. **An owner is used only inside the try whose finally releases it.** Once a value is acquired,
   every read of it has to sit inside a `try` block paired with a `finally` that unconditionally
   disposes it, so no exception can skip the release. A value that is released directly is allowed
   only when it is never used at all, and a value handed to someone else (returned, passed by value)
   is governed by that receiver instead.
5. **A reference is never assigned as a whole.** `ref` locals, `ref`/`in` parameters and `this` are
   references: they can only be rebound with `ref` (`r = ref other`) or have their members assigned.
   Assigning a member that itself holds a disposable struct is rejected too, because that member
   transfer needs the owner level.
6. **Assigning a whole disposable value is a copy, so only unsafe code may do it through a
   reference.** Only an owner slot can take a whole tracked value. Wrap the assignment in
   `unsafe` to opt out.
7. **`this` is an input parameter.** Inside an ordinary struct member it is a reference; inside a
   `readonly` member or a `readonly ref struct` it is a read-only reference; inside a constructor and
   inside `Dispose`, it is the owner of the instance and of the fields it holds. A class `this` owns
   its fields as well, although a class can never hold a `ref struct` field.
8. **A member is never reachable above the level of the symbol naming it.** A field of `this` has
   the level of `this` (clamped to read-only when the field is `readonly`), and a member reached
   through a reference stays a reference.
9. **Every method body is analyzed; only `ref struct`s that expose a parameterless `Dispose` method
   are tracked.** The check follows the value, so a class, a plain struct or another ref struct method
   is inspected as soon as it declares, borrows, moves or consumes one. Classes are ordinary
   garbage-collected references, plain structs are freely copyable values, async-only disposal is out
   of scope, and a tracked ref struct that never appears in a body is never reported. The `Dispose`
   method is the contract rather than `IDisposable`: a ref struct could not implement an interface
   before C# 13, and the pattern is what `using` binds to.
10. **Unsafe code is exempt.** Anything inside an `unsafe` member or `unsafe` block is not analysed.

## What each operation means

| Construct | Meaning |
| --- | --- |
| `var a = new S();` | `a` becomes the owner of a fresh value. |
| `a = b;` where `a` is an owner | Ownership **moves** from `b` to `a`; `b` is dead afterwards. Structs that own a resource are never `Copy`. |
| `a = b;` where `a` is a reference | **Rejected** (`RAII0012`): a whole assignment is a copy. Rebind with `ref` or write a member instead. |
| `ref S r = ref d;` | Reference local (exclusive). |
| `ref readonly S r = ref d;` | Read-only reference local. |
| `r = ref other;` | Rebinds the reference; no ownership changes. |
| `a.Field = b;` | Allowed when `a` is an owner. Rejected (`RAII0012`) when `a` is only a reference and `Field` holds a tracked value. |
| `var x = a.F;` | **Rejected** (`RAII0010`): an owning value cannot be copied out of a member. |
| `x.Dispose()` | Consumes the value. Needs reference level or higher. |
| `using` / `using var` | Consumes the owner at the end of the scope, on every exit path. It lowers to the `try`/`finally` the model requires. |
| `try { use } finally { d.Dispose(); }` | The only shape in which an owned value may be used (`RAII0014` otherwise). |
| `try { use } catch { }` then `d.Dispose()` | **Rejected** (`RAII0014`): a catch does not run on the success path, so the release can be skipped. |
| `finally { if (c) d.Dispose(); }` | **Rejected** (`RAII0014`): a conditional release leaves a path that leaks. |
| `return x;` | Moves `x` to the caller. |
| `M(out x)` | Transfers ownership: the previous value of `x` is dropped and `x` receives a new owner. |
| `void M(S value)` | **Transfer in.** The call site moves the argument and the callee must consume `value`. |
| `S M()` | **Transfer out.** The caller receives the owner. |
| `void M(ref S value)` | Reference: may be read, have members written and be disposed; never transferred or reassigned as a whole. |
| `void M(in S value)` / `ref readonly S value` | Read-only reference: may be read, never written or consumed. |
| `this` in an ordinary struct member | A reference: members may be read, written and disposed. |
| `this` in a `readonly` member or `readonly struct` | A read-only reference: members may only be read. |
| `this` in a constructor, in `Dispose` or in a class member | The owner of the instance and of the fields it holds. |

### Borrow rules

* A borrow stays live until the borrower's last use; the owner may be written again after that.
* While a reference is live the owner cannot be read, moved, disposed or borrowed again.
* A read-only reference allows reads through the owner but forbids writing, disposing or moving it.
* Disposing is a write: it needs reference level or higher. Transferring ownership needs owner level,
  so a `ref` parameter, a reference local and a non-readonly `this` can dispose a value but can never
  move it out.
* A `ref` return must borrow a reference input or a member of `this`. C# enforces that on its own for
  a tracked value: a local cannot be returned by `ref`, and a ref struct can be neither a static field
  nor a field of a class, so no diagnostic is needed.
* Captures (lambdas, local functions) become member references under the hood, but C# forbids
  capturing a `ref struct` in the first place, so a tracked value can never be captured.
* A `ref` or `ref readonly` field may never borrow a tracked value (`RAII0013`): a member owns what it
  holds, so a borrow cannot live in one. C# already rejects a `ref` field of a `ref struct` type
  (`CS9050`), so the rule is a safety net rather than something code can currently trigger.

### Read-only references

`in` and `ref readonly` are the same level. A read-only reference may read and be read through, but
it may never write, dispose, move or take a whole value:

```csharp
// Allowed: reading through a read-only parameter does not take ownership.
void Inspect(in Frame frame) => frame.Render();
void InspectToo(ref readonly Frame frame) => frame.Render();

// Allowed: a read-only return borrows a read-only parameter.
ref readonly Frame Identity(in Frame frame) => ref frame;

// Rejected (RAII0008): a read-only reference does not own the value, so it cannot consume it.
void Consume(in Frame frame) => frame.Dispose();

// Rejected (RAII0008): moving it into a by-value parameter is a transfer as well.
void Move(in Frame frame) => Consume(frame);
```

A read-only borrow is weaker than an exclusive one: the owner stays readable while it is live, and
the borrow ends at the alias's last use, so the owner can be disposed afterwards. Disposing is a
write, so doing it any earlier conflicts with the borrow:

```csharp
var frame = new Frame(0);
try
{
    ref readonly Frame view = ref frame;
    frame.Render();   // reading the owner is allowed while a read-only borrow is live
    view.Render();
}
finally
{
    frame.Dispose();  // and disposing is allowed once the alias has been used for the last time
}

var other = new Frame(1);
ref readonly Frame pending = ref other;
other.Dispose();  // RAII0007: the owner is still borrowed
pending.Render();
```

A read-only reference is rebound with `ref`, like any other reference, and no ownership changes:

```csharp
ref readonly Frame alias = ref first;
alias = ref second;
```

A readonly member, a readonly field and a readonly struct all clamp the reachable level to
read-only, so they can read a member's value but never dispose or reassign it. A readonly field only
takes a value from the constructor, which means the only owner of a resource must not live in one:

```csharp
internal readonly ref struct ReadOnlyFrame
{
    public readonly Frame Value;

    public ReadOnlyFrame(Frame value) => Value = value;

    public void Render() => Value.Render();    // allowed
    public void Dispose() => Value.Dispose();  // RAII0008
}
```

### Ownership through `out`

`out` is the only parameter modifier that transfers ownership *out* of the callee. It is an owner
slot on both sides: the callee writes a value into it and the caller receives a new owner, so the
callee owes no dispose and the caller does.

```csharp
// Owner slot in the callee; the caller becomes responsible for the value.
void Create(out Frame frame) => frame = new Frame(0);

// `out var` declares a fresh owner, which then owes the releasing try like any other local.
Create(out var frame);
try
{
    frame.Render();
}
finally
{
    frame.Dispose();
}

// Rejected (RAII0014): using a produced value outside the try that releases it.
Create(out var misused);
misused.Render();
misused.Dispose();

// Rejected (RAII0003): an owner produced by `out` still leaks when it is never used or disposed.
Create(out var leaked);
```

Naming an existing slot overwrites whatever it held, so the callee drops that value. Disposing it
first is the caller's job:

```csharp
var frame = new Frame(1);
Create(out frame);  // RAII0009: the previous value is overwritten, not disposed
frame.Dispose();
```

Because `out` receives a whole disposable value, the destination must be an owner slot. A local, an
`out` parameter, a static field, a constructor's `this` and a class instance's field all qualify,
since a class owns what its fields hold. A member reached through a struct's ordinary `this` is only
a reference:

```csharp
private static Frame s_shared;
void CreateIntoStatic() => Create(out s_shared);  // allowed: static storage owns its value
void CreateIntoMember() => Create(out Current);   // RAII0008: `Current` is only a reference
```

A by-value parameter is owner storage too, but it already owns the argument it was given, so
refilling it through `out` is the same `RAII0009` overwrite as a local.

The usual `Try…` shape needs no special handling: the caller owns only when the method reports
success, and the produced value then follows the try rule like any other owner.

```csharp
bool TryCreate(int id, out Frame frame)
{
    frame = new Frame(id);
    return true;
}

if (TryCreate(2, out var frame))
{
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

## Rules

| ID | Severity | Description |
| --- | --- | --- |
| `RAII0001` | Warning | Owned value used after move |
| `RAII0002` | Info | Owned value possibly used after move |
| `RAII0003` | Warning | Owned value leaks (never used and never released) |
| `RAII0004` | Info | Owned value may leak on some path |
| `RAII0005` | Warning | Owned value disposed more than once |
| `RAII0006` | Warning | Borrow escapes into a member |
| `RAII0007` | Warning | Owner used, moved or disposed while a borrow is live |
| `RAII0008` | Warning | Borrowed value is consumed |
| `RAII0009` | Warning | Owned value overwritten without being disposed |
| `RAII0010` | Warning | Owning value copied out of a member |
| `RAII0011` | Warning | Reference level cannot be upgraded |
| `RAII0012` | Warning | Whole disposable value assigned through a reference |
| `RAII0013` | Warning | Ref field borrows a tracked value |
| `RAII0014` | Warning | Owned value used outside a try that releases it |

## Localization

Diagnostic text ships in **English** (the neutral resources) and **Simplified Chinese**
(`zh-Hans`). The message, title and description of every rule are translated, including the level
names that messages embed (`owner` / `reference` / `read-only reference`).

The language is whatever the host is running in: Roslyn resolves the text when a diagnostic is
rendered, so `dotnet build`, Visual Studio and Rider all follow their own UI language, and the
analyzer never reads the culture itself. To force a language for a CLI build, set the standard
switch:

```bash
DOTNET_CLI_UI_LANGUAGE=zh-CN dotnet build
# warning RAII0005: 持有值 'frame' 被多次释放
```

Anything other than `zh*` falls back to English, so untranslated cultures still get complete text.
Traditional Chinese uses the Simplified table, which is the closest match available.

The strings live in `src/RAIISharp/Localization/Strings.resx` with one satellite file per language.
To add a language, add `Strings.<culture>.resx`, pack the generated
`<culture>/RAIISharp.resources.dll` next to the analyzer, and nothing else changes:

```xml
<None Include="$(OutputPath)<culture>\$(AssemblyName).resources.dll"
      Pack="true" PackagePath="analyzers/dotnet/cs/<culture>" Visible="false" />
```

## Attaching the analyzer to another project

### Build the package

```bash
dotnet pack src/RAIISharp/RAIISharp.csproj -c Release -o artifacts
# artifacts/RAIISharp.1.0.0.nupkg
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
  <PackageReference Include="RAIISharp" Version="1.0.0" PrivateAssets="all" />
</ItemGroup>
```

`PrivateAssets="all"` keeps the analyzer out of the public dependency surface of your own package,
while still applying to the current project.

From a local folder feed:

```bash
dotnet nuget add source ./artifacts --name raiisharp-local
dotnet add package RAIISharp --version 1.0.0 --source ./artifacts
```

Any NuGet feed works the same way (private Azure Artifacts, GitHub Packages, nuget.org, ...).

```csharp
// A by-value parameter takes ownership; the callee must consume it.
void Consume(Frame frame) => frame.Dispose();

// ref / in decide the reference level.
void Mutate(ref Frame frame) => frame.Dispose();
void Inspect(in Frame frame) => frame.Render();

ref struct Canvas
{
    private Frame _current;

    // Constructor `this` is the owner, so it may take a whole frame.
    public Canvas(Frame current) => _current = current;

    // Ordinary `this` is a reference: reading and disposing a member is allowed.
    public void Inspect() => _current.Render();
    public void Dispose() => _current.Dispose();

    // A whole disposable value cannot be assigned through a reference.
    public void Reset() => _current = new Frame(0); // RAII0012
}
```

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
dotnet_diagnostic.RAII0003.severity = error   # leaks break the build
dotnet_diagnostic.RAII0002.severity = warning
dotnet_diagnostic.RAII0004.severity = none    # hide "may leak"
```

### Compatibility

The analyzer targets `netstandard2.0` and builds against Roslyn 4.8, so it loads in **.NET SDK 8.0
and later** and **Visual Studio 2022 17.8 and later**. Both are verified by building a consumer
project with the .NET 8 and .NET 10 SDKs.

`samples/RAIISharp.Sample` intentionally violates the rules and shows the diagnostics a build
reports.

## Analysis notes and limits

The CFG-driven design — basic blocks and edges, detached `finally` regions, handler seeding and the
two-pass fixpoint — is explained in [docs/ownership-analysis-workflow.md](docs/ownership-analysis-workflow.md).

* Every method body is analyzed, regardless of the type that declares it. Only symbols of ref structs
  that expose a parameterless `Dispose` method are tracked, so a class, a plain struct (even an
  `IDisposable` one) and a ref struct without `Dispose` are never themselves owners, while the tracked
  ref structs they use are.
* A tracked ref struct declared outside such a body, such as another ref struct's field, is only seen
  through the code that touches it.
* Every analyzed method body is walked separately, along the control flow graph the compiler builds for
  it. The state of a block is the join of the states its predecessors hand over, so a move on one
  branch only makes the value possibly moved after the merge. Local functions and lambdas are hidden
  members, so each one gets a graph of its own.
* A loop is a cycle in that graph and is iterated until its states stop changing, so a value moved in
  the body is reported as possibly moved on the next iteration instead of as a definite misuse.
* Exception flow is modeled for explicit `throw`, `using`, `lock` and `try/finally` cleanups. A
  `catch` and a filter start from the state the `try` was entered with, because the exception may have
  interrupted it at any point. Exceptions thrown by called methods are not modeled.
* A by-value struct parameter takes ownership, so passing a local moves it. Use `in` / `ref readonly`
  to pass a read-only reference instead, and `ref` to pass a reference.
* `this` is a reference in ordinary struct members and a read-only reference in readonly members, so
  disposing a field needs no annotation while a readonly member can only read it. A constructor, a
  `Dispose` method and a class `this` own their fields and may store a whole value into them; a class
  cannot hold a ref struct field, so in practice only ref struct constructors and `Dispose` do.
  Otherwise a whole disposable value can only be stored into a member by an owner: a constructor or
  an owner slot.
* A `readonly` field is a read-only reference even inside `Dispose`, because releasing it would
  release a defensive copy. In a `readonly ref struct` every field is readonly, so its `Dispose`
  cannot release a member (`RAII0008`).
* Assigning a whole disposable struct through a reference (`r = value`, `alias.Member = value`) is
  reported as `RAII0012`; `ref` rebinding and member writes that carry no ownership are allowed.
* The try rule is checked per read: the block holding the read must sit inside a `Try` region whose
  paired `Finally` disposes the value on every path through it. A catch, a `lock` body, a filter and
  the finally region itself are not such a try. Moves are exempt because the destination takes over
  the obligation, and so are values that leave the method (returned, passed by value, or written to an
  `out` parameter).
* A value that is read anywhere is reported at its use sites, so the leak rule stays quiet for it; the
  leak rule only fires for a value that is never read and never released.
* `RAII0006` fires when a reference is stored into a member, because the member outlives the borrow.
  Captures and ref returns cannot produce it: a `ref struct` cannot be captured by a closure and
  cannot be a static or class field, and a local cannot be returned by `ref`.
