# Data-flow custom patterns

Use `--patterns <file.json>` with the `dataflows` command to add project-specific sources, sinks, passthrough calls, and sanitizers.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --patterns ./dataflow-patterns.json \
  --o /tmp/dosai-dataflows.json \
  --graph-format graphml \
  --graph-out /tmp/dosai-dataflows.graphml
```

User patterns are merged with Dosai's built-in patterns; they do not replace the defaults. `--pattern-packs` controls optional built-in packs and defaults to `all`.

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./src \
  --patterns ./dataflow-patterns.json \
  --pattern-packs aspnet,data,filesystem \
  --o /tmp/dosai-dataflows.json
```

Supported pattern packs are `all`, `aspnet`, `data`, `filesystem`, `serialization`, `cloud`, `rpc`, `auth`, `crypto`, `grpc`, `messaging`, `ai`, `mcp`, `xss`, `xxe`, `injection`, `log`, `redos`, and `template`. See [Built-in data-flow pattern pack catalog](./pattern-packs.md) for the always-on defaults and the exact patterns added by each pack.

## Pattern file shape

The file is a JSON object with any of these arrays:

```json
{
  "sources": [],
  "sinks": [],
  "passthroughs": [],
  "sanitizers": []
}
```

Property names are case-insensitive. The examples use lowercase collection names for readability. Each pattern is normalized to the collection that contains it, so you normally do not need to set `target` inside each item.

Each pattern supports these fields:

| Field                 | Required | Values                                                                            | Purpose                                                                                                                                                                                                                   |
| --------------------- | -------- | --------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pattern`             | yes      | string                                                                            | Text or regex to match.                                                                                                                                                                                                   |
| `kind`                | no       | `Symbol`, `Method`, `Type`, `Namespace`, `Name`, `Parameter`, `Attribute`, `Code` | Which semantic/code value to compare. Defaults to `Symbol`.                                                                                                                                                               |
| `match`               | no       | `Contains`, `Exact`, `Prefix`, `Suffix`, `Regex`                                  | Match mode. Defaults to `Contains`.                                                                                                                                                                                       |
| `category`            | no       | string                                                                            | Source/sink category emitted in nodes, slices, and weakness candidates.                                                                                                                                                   |
| `purl`                | no       | package URL string                                                                | Optional package/package-like identity to attach to matching nodes.                                                                                                                                                       |
| `description`         | no       | string                                                                            | Human-readable reason for the pattern.                                                                                                                                                                                    |
| `taintKinds`          | no       | string array                                                                      | Labels carried with the taint trace, such as `user-input`, `secret`, or `path`.                                                                                                                                           |
| `removesTaintKinds`   | no       | string array                                                                      | Sanitizers only. The taint kinds the sanitizer strips (for example `insecure-random`); the rest keep flowing. Empty, with no `sanitizesCategories`, stops the whole flow.                                                 |
| `sanitizesCategories` | no       | string array                                                                      | Sanitizers only. The sink categories the sanitizer neutralizes (`xss` for an HTML encoder). The flow stays live and is suppressed only at sinks of these categories, as a `SanitizedFlows` entry.                         |
| `sinkParameters`      | no       | string array                                                                      | Sinks only. The parameter names whose argument is dangerous (`pattern` of `Regex.Replace`, `sql` of `ExecuteSqlRaw`); `this` names the receiver. Empty makes every argument a sink.                                       |
| `confidence`          | no       | string                                                                            | Confidence label. Defaults to `Medium`; common values are `Low`, `Medium`, and `High`. A slice carries the lower of its source's and its sink's confidence, and a `Low` slice is demoted one severity rank.              |
| `severity`            | no       | string                                                                            | Sinks: severity override for the slices this pattern produces, `info`, `low`, `medium`, or `high` (schema 4.1.0). Without it, severity defaults by sink category. A source pattern's override is not read; its confidence is. |

`Regex` matching is case-sensitive. Use inline regex options such as `(?i)` when a custom pattern should be case-insensitive.

## Pattern kinds

Prefer semantic kinds over `Code` when possible. Semantic matching is more accurate and avoids extra syntax-text work in hot loops.

| Kind        | What it matches                                                  | Common use                                                                |
| ----------- | ---------------------------------------------------------------- | ------------------------------------------------------------------------- |
| `Method`    | Resolved method/constructor symbol display text.                 | API sources, sinks, sanitizers, and passthrough helpers.                  |
| `Symbol`    | Resolved symbol display text for referenced members.             | Properties, fields, or broad member matches.                              |
| `Type`      | Operation type or containing type.                               | Request/context objects, command DTOs, dangerous object types.            |
| `Namespace` | Containing namespace.                                            | Framework or RPC namespace families.                                      |
| `Name`      | Simple symbol or method name.                                    | Legacy wrappers when namespaces are unstable.                             |
| `Parameter` | Method parameter name or `name type` text. Source patterns only. | Handler parameters such as `request`, `input`, or command DTO parameters. |
| `Attribute` | Method, parameter, or symbol attribute names.                    | ASP.NET, Azure Functions, queue triggers, custom binding attributes.      |
| `Code`      | Syntax text.                                                     | Last-resort fallback for unresolved references or legacy source shapes.   |

`Parameter` patterns intentionally seed method parameters only; they do not match arbitrary local variables with the same name.

`Method` and `Symbol` patterns compare a method as `Namespace.Type.Name(parameter types)` and a property, field or event as `Namespace.Type.Name`, so `^System\.IO\.Compression\.ZipArchiveEntry\.FullName$` matches the property read. A property store runs its setter (`Namespace.Type.set_Name(type)`) and a user-defined conversion runs its operator (`op_Explicit`/`op_Implicit`), so a sink pattern on either sees `cmd.CommandText = q` and `(MarkupString)html` like a call.

## Source and assembly matching behavior

For source inputs, `Code` patterns match syntax text and are useful as a fallback for unresolved references or legacy source shapes. For assembly-only inputs, Dosai has metadata symbols and IL literals rather than original syntax. To keep binary analysis precise, assembly matching applies semantic `Method`, `Symbol`, `Type`, `Namespace`, and `Name` patterns to resolved metadata members; `Code` source patterns are applied only to literal IL evidence such as `ldstr` strings, not to arbitrary metadata names. `Parameter` source patterns still seed method parameters, including `Main(string[] args)` and the top-level-statement `<Main>$` entry point's `args` as `cli`, and portable PDBs are used for source locations when available.

Short broad `Name`/`Contains` source patterns are intentionally filtered in assembly metadata mode to avoid noisy matches against compiler-generated members such as `get_Key`. Prefer `Method`, `Type`, or exact/regex `Parameter` patterns for binary-friendly custom rules.

## Category-scoped sanitizers and argument-specific sinks

An encoder neutralizes the sinks it encodes for and nothing else: `HtmlEncoder.Default.Encode(q)` stops cross-site scripting, but the encoded value still injects a shell command or a path. Give such a sanitizer `sanitizesCategories`; the flow keeps going and ends, as negative evidence in `SanitizedFlows`, only at sinks of those categories. A value built from a neutralized and a raw part (`Encode(a) + b`) stays live for every sink.

```json
{
  "sanitizers": [
    {
      "kind": "Method",
      "pattern": "MyCompany.Html.Sanitize",
      "category": "html-sanitizer",
      "sanitizesCategories": ["xss"]
    }
  ],
  "sinks": [
    {
      "kind": "Method",
      "pattern": "MyCompany.Data.RunSql",
      "category": "sql",
      "sinkParameters": ["sql"]
    }
  ]
}
```

`sinkParameters` names the dangerous arguments of a sink, so `RunSql("select * from t where id = {0}", id)` reports nothing while `RunSql("select * from t where id = " + id)` reports the flow. The same field keeps `Regex.IsMatch(input, "^[a-z]+$")` (validation) apart from `Regex.IsMatch("x", pattern)` (ReDoS). Both modes apply both fields. Assembly (IL) mode reads the callee's parameter names from its definition: from the analyzed assembly when it declares the callee, else from the referenced assembly found beside it (a package in `bin/`), in the tree's framework reference set, in the installed reference packs and shared frameworks, or in the NuGet global packages folder (`NUGET_PACKAGES`, else `~/.nuget/packages`), following type forwarders. When no definition is found, the IL sink treats every tainted argument as dangerous, so a flow is never hidden by a missing reference, and a diagnostic names the assembly.

A validator's `out` value is clean: after `int.TryParse(q, out var n)`, `n` carries no taint, and the call is recorded in `SanitizedFlows`.

Sanitizer patterns also participate in simple guard reasoning. In source mode, a condition such as `if (AllowListedCommand(input))` suppresses taint for `input` in the validated true branch. Negated guards and common `&&` and `||` forms preserve the unvalidated path instead of globally clearing taint. An early exit guards the code behind it: after `if (!Regex.IsMatch(q, "^[a-z]+$")) return;` (or `throw`, `continue`, `break`), `q` is validated until it is given a value that holds taint, or a path that was not checked comes in. A comparison with `true` or `false` is read for what it says the validator returned: `if (AllowListedCommand(input) == false)` validates `input` in its `else` and after an early exit, and `is false`, `!= true` and `is not true` read the same way. A nullable result counts only where it has to be `true`, as in `regex?.IsMatch(q) == true` or `regex?.IsMatch(q) ?? false`. The result is also read through `await`, a task's `ConfigureAwait`, `.Result` or `.GetAwaiter().GetResult()`, and a nullable's `.Value` or `.GetValueOrDefault()`. A validator call is not a guard when it is passed as an argument to another method or is one side of `^`. Assembly (IL) mode reads the same guards from the branch on the validator's result: the validated edge suppresses the values that fed the validator, by the local or argument they were loaded from and by identity when a Release build keeps the value on the stack, so an early exit (`brtrue` past a `ret`/`throw`) leaves the rest of the method validated; Debug builds' negation (`ldc.i4.0; ceq`) and local forwarding are read through. A scoped validator marks the values sanitized for its categories instead. IL mode does not read the result through `await`, those task members or a nullable's `.Value` and `.GetValueOrDefault()`, and reports the flow. This is intentionally conservative and pattern-driven. If a validator has unusual semantics, model it with a narrower custom pattern or leave it unmodeled for manual review.

## Example: custom legacy source and sink wrappers

This example marks `LegacyInput.ReadUntrusted()` as a source and `LegacyShell.Exec(...)` as a command sink. It also marks `NormalizeCommand(...)` as a passthrough so taint survives a local normalization wrapper, and `AllowListedCommand(...)` as a validator/sanitizer.

`dataflow-patterns.json`:

```json
{
  "sources": [
    {
      "kind": "Method",
      "match": "Contains",
      "pattern": "LegacyInput.ReadUntrusted",
      "category": "legacy-input",
      "description": "Legacy input helper",
      "taintKinds": ["user-input"],
      "confidence": "High"
    }
  ],
  "sinks": [
    {
      "kind": "Method",
      "match": "Contains",
      "pattern": "LegacyShell.Exec",
      "category": "command",
      "description": "Legacy shell wrapper",
      "confidence": "High"
    }
  ],
  "passthroughs": [
    {
      "kind": "Method",
      "match": "Contains",
      "pattern": "NormalizeCommand",
      "category": "string",
      "description": "Normalization preserves command taint"
    }
  ],
  "sanitizers": [
    {
      "kind": "Method",
      "match": "Contains",
      "pattern": "AllowListedCommand",
      "category": "validation",
      "description": "Allow-list validator suppresses taint in guarded true branches"
    }
  ]
}
```

Run it:

```bash
dotnet run --project ./Dosai/Dosai.csproj -- dataflows \
  --path ./path/to/repo \
  --patterns ./dataflow-patterns.json \
  --o /tmp/dosai-dataflows.json \
  --print-sources-sinks
```

The `--print-sources-sinks` output is useful while tuning patterns because it shows each matched source and sink with category, file location, symbol, PURL, and code.

## Example: parameter source and SQL wrapper sink

Use `Parameter` for framework or application handler parameters that should be treated as untrusted input.

```json
{
  "sources": [
    {
      "kind": "Parameter",
      "match": "Regex",
      "pattern": "^(request|command|query|input)$",
      "category": "message",
      "description": "Application message handler input",
      "taintKinds": ["user-input"]
    }
  ],
  "sinks": [
    {
      "kind": "Method",
      "match": "Contains",
      "pattern": "SqlRunner.ExecuteRaw",
      "category": "sql",
      "description": "Internal raw SQL execution wrapper"
    }
  ]
}
```

## Example: unresolved legacy API fallback

Use `Code` sparingly when references are missing and Roslyn cannot resolve a symbol. This is less precise, but useful for legacy projects.

```json
{
  "sinks": [
    {
      "kind": "Code",
      "match": "Contains",
      "pattern": "DangerousEval(",
      "category": "code-execution",
      "description": "Legacy dynamic execution helper seen in source text",
      "confidence": "Low"
    }
  ]
}
```

## Tuning workflow

1. Start with `Kind = "Method"`, `"Type"`, `"Name"`, `"Parameter"`, or `"Attribute"` before using `"Code"`.
2. Use `Match = "Contains"` while exploring, then tighten to `"Exact"`, `"Prefix"`, `"Suffix"`, or `"Regex"` to reduce false positives.
3. Run with `--print-sources-sinks` and inspect the emitted `Patterns`, `Nodes`, and `Slices` in the JSON output.
4. Add focused tests or harness cases when a custom pattern represents a reusable heuristic.
5. Keep regexes simple. Regex patterns run during analysis and can be expensive if they backtrack heavily.
