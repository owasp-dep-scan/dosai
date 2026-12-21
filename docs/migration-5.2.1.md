# Migration to schema 5.2.1

Schema 5.2.1 is a patch release on top of the 5.2.0 changes listed in
[migration-5.2.0.md](migration-5.2.0.md). No report property is added, renamed or
removed; the regenerated schema files differ from the 5.2.0 ones in their names and
ids only. Every change below narrows or corrects a 5.2.0 behavior that review of that
batch found wrong. Consumers that diff reports across versions see fewer slices and
findings in the named shapes, plus the diagnostics additions.

## Data flows

- A second call of one sink inside a claimed statement keeps its flow on a built tree:
  a sink in a `when` guard claims its switch label alone, a block lambda passed to a
  claiming statement keeps the call in its body, and the two arms of a conditional
  (both anchored on the statement's first line by the assembly pass) each keep one
  flow (issue #162's review).
- Windows Forms, WPF and WebForms control values are sources by their declaring type
  among the input-bearing controls only. A `Label`, `Button`, `TextBlock`, a form's
  own title and a `ProgressBar` are display, not input, and stop being `webforms`
  sources; WPF `ComboBox.SelectedValue` and `Slider.Value`, declared on `Selector`
  and `RangeBase` under `System.Windows.Controls.Primitives`, become sources, and a
  WPF `ProgressBar` or `ScrollBar`, which inherits that `Value`, does not. A
  field whose bound type is a framework container (`Lazy<string>`,
  `KeyValuePair<,>`) named like a control is no longer a source by its name. A
  Visual Basic `WithEvents` control read is a source again, like the same control as
  a plain field (issue #165's review).
- An upload or stream copy whose destination argument is statically a
  `System.IO.MemoryStream` is not a file sink: copying into memory writes no file.
  The assembly pass reads the same declared type, a field's, a parameter's or a
  returned value's as well as a local's, an array element's, a `List<T>` item's, a
  `Lazy<T>` value's, a tuple element's, a generic method's result and what a `ref`,
  `out` or `in` parameter or a `ref` local points at, and every arm's when the stream
  is chosen inside the call. The disk copy beside it keeps its `http->file` slice (issue
  #163's review). The stream holds the upload from then on, so the flow is reported
  where the stream is written out: `File.WriteAllBytes(path, buffer.ToArray())`, a
  further copy to a file, or `MemoryStream.WriteTo`, which is a file sink like
  `Stream.CopyTo`.
- `Slices[].Confidence` prints the canonical spelling (`Low`/`Medium`/`High`) of the
  lower endpoint rank, not a pattern file's own casing (issue #167's review).

## Methods

- Assembly ids spell generic method arity (`Arity\`1`, `Arity\`2`), as source ids
  do: overloads that differ only by type-parameter count no longer share one
  call-graph node on an assembly-only scan (issue #164's review).
- A generic overload whose parameters spell differently in source and assembly
  (`List<int>`, `int?`, a member of `Box<T>`) now gets a `SourceAssemblyMapping`
  row, and its IL edge names the source id instead of a node of its own beside it
  (issue #168's review). A row joins two members with as many type parameters, so
  `Result.Clear()` and `Result<T>.Clear()` have a row each.
- An application under a `packages/<name>/<version>/`-shaped path no longer takes
  that folder's purl on its source rows; the package-folder rule answers only for
  assembly files at or below the scan root (issue #160's review).
- A legacy project whose hint-path assembly file is absent binds its calls against
  a sibling project family's restore copy of the same simple assembly when its own
  family has none, keeping its own hint-path purl; the unresolved-call diagnostic
  names the absent hint path (issue #181). A hint path in a file that the project
  imports counts like its own.
- A scan root at a repository folder holding only a project file beside the
  packages answers the packages: a bare project file is not application code.

## Crypto

- A bound symbol is judged by what it binds to, not by its rendered text. An enum
  member named `Random` or `MD5`, a source class named `Random`, a call into a
  `Rand.Core` namespace and a method whose parameter type mentions
  `System.Security.Cryptography` no longer take insecure-RNG or weak-hash findings;
  the line fallback on a compiled tree likewise skips candidates the binding proves
  are enum members or source types. `rand`/`srand` match only as the called name.
  The insecure-RNG summary no longer claims a security context (issue #182).

## Dependency flows

- `--dependency-flows reachable` starts its walk from what the source pass saw in
  addition to application assemblies: the members the C# and Visual Basic sources call
  or read, with the implementations those calls dispatch to, the base constructors of
  the program's own types, and the dependency types its nodes name. What a call reaches
  stays in whether or not a tainted value passes through the call. F# sources give the
  walk no starting point. When nothing in the source reaches a package the walk keeps
  every dependency body and the report's `Diagnostics` says reachable fell back to
  analyzing all of them (issue #183).
