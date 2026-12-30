# Migration to schema 5.2.0

Schema 5.2.0 ships with Dosai 5.2.0, the December 2026 batch of report fixes. It builds on
[migration-5.1.0.md](migration-5.1.0.md); a consumer moving from 5.0.0 reads both guides. No
property is added, renamed or removed. The changes are in the values of existing rows. Three of
them change ids a consumer may have matched: the method ids of by-ref and generic overloads
reach every id that names such a method, the id of a CLI entry point ends with the path of
its file, and on an assembly-only scan a private entry method takes the inventory's spelling.

## Method ids of by-ref and generic overloads (issue #164, behavioral, breaking for those ids)

The method id took its name from Roslyn's `MetadataName`, which carries no generic arity for
methods, and rendered every parameter as its type alone, so `ref`, `out` and `in` never reached
the id. Two overloads that differed only by the passing convention or by the number of type
parameters shared one id, and the call graph held one node for both.

An id now carries the metadata arity marker on a generic method's name (`Run`1`) and spells the
passing convention of a `ref`, `out`, `in` or `ref readonly` parameter as the by-ref suffix the
IL signature decoder writes (`int&`). Every id-bearing output renders through
`FormatMethodSignature`, so `Methods[].SourceSignature`, the call-graph node ids, the
data-flow caller, callee and sink ids and the framework providers' `MethodIds` move together
and stay one id per member.

A consumer that matched the old id of such a method no longer finds it. The calls and sinks of
an overload nobody calls are no longer attributed to its sibling, the uncalled overload is
listed in `DeadCode`, and an exploit chain no longer runs from an entry point to a sink in a
method no entry point reaches. `docs/compiler-engineering.md` describes the id format.

## The CLI entry point of an assembly is the method the assembly names (issue #166, behavioral)

`methods` took the CLI entry points of assembly rows from the public-member inventory, so every
row named `Main` or `<Main>$` became an entry point. The entry method is usually private, a
declared `Main` or the compiler's `<Main>` wrapper of top-level statements and of
`async Task Main`, and the inventory holds public members only. An assembly scan missed its
entry point, listed an enum's literal field named `Main` as an entry point with no method behind
it, and reachability from the real entry point came out empty.

An assembly row is a CLI entry point now only when the assembly itself names it
(`Assembly.EntryPoint`). Its row joins `Methods` when the public-member inventory lacks it, and
no other member of that assembly is reported as an entry point. The `Main`/`<Main>$` name
match still decides source rows, where the compilation knows the real entry point, and an
assembly row folds onto the source row of the member it names only when the assembly is the
tree's own build, so a `bin/` folder inside a scanned source tree gives one entry point per
`Main` instead of two rows in two spellings. A tree whose build is an `async Task Main` reports
two: the source `Main` and the assembly's `<Main>` wrapper are two methods. The wrapper's entry
point reaches only itself there, because the call graph leaves the tree's `bin/` folder to the
source analysis, which knows nothing of the compiler's wrapper; reachability of the application
is read from the source row of `Main`.

The id of a CLI entry point ends with the path of the row's file, relative to the scan root:
`ep:Cli#::Program.Main(string[]):System.Threading.Tasks.Task<int>@Program.cs` for a source row,
and for an assembly row the assembly's path, as in
`ep:Cli#::.Program.<Main>(System.String[]):System.Int32@bin/Debug/net11.0/App.dll`. Two
applications in one scan root spell the `dotnet new console` entry point alike (global-namespace
`Program.<Main>$`), and the path keeps their ids apart, so each keeps its own reachability walk.

A private entry method, which no scan reported before, is named in the inventory's spelling:
`Program.<Main>(string[]):int` is `.Program.<Main>(System.String[]):System.Int32`, and the
`dotnet new console` wrapper `Program.<Main>$(string[])` is
`.Program.<Main>(System.String[]):System.Void`. The new spelling is in the entry method's
call-graph node id, in the source ids of its `MethodCalls` rows and in its `Reachability.NodeId`,
and its reachability row gains depth 0. A public entry method was already named that way, so
only the suffix of its entry-point id changes for it. The
`dataflows` command keeps its own rule, the `cli` source nodes of a method named `Main` or
`<Main>$`, so its `EntryPoints` do not change.

The frozen graph-export goldens `callgraph.graphml` and `callgraph.gexf` are regenerated for
this change.

## A call keeps the overload it calls (issue #168, fix)

On a tree that holds a build of its own projects, the call graph matches the IL record of a
call onto the source method by id. An id that names a generic instantiation never matches a
source id exactly, so it goes through a fallback. That fallback keyed a method by its name with
every generic group and arity marker stripped, and the first mapping under a key won, so the IL
record of a call to one overload was rewritten onto another overload of the same name,
sometimes onto a member of another class: `Main` gained an edge to a method nothing calls, the
overload really called lost its edge, and an overload nobody calls dropped out of `DeadCode`.

The fallback key now keeps the parameter list, with the spellings the renderers choose
differently made alike, and refuses an identity that several mapped methods share, or that
instantiates a generic arity the mapped member does not have. A refused id stays unmapped and
keeps its instantiated form in `MethodNode.GenericInstantiation`. Reports of such trees carry
the edges between the overloads actually called, list an uncalled overload in `DeadCode` again,
and name some calls by their instantiated id where they named a sibling overload before.
`docs/compiler-engineering.md` describes the key.

## Visual Basic MVC controllers read the model ASP.NET routes by (issues #170 and #161, behavioral)

A source scan of a Visual Basic ASP.NET Core web project reported MVC endpoints without the
controller's class-level `[Route]` prefix and named an action inherited from a base controller
after the base class. The MVC provider now runs for Visual Basic compilations as it does for
C#: a class `[Route]` prefixes its actions' templates, an inherited action names the deriving
controller with the base as `DeclaringType`, and the per-project route scoping of issue #173
holds for Visual Basic controllers as well. Reports of C# trees are unchanged.

The syntax-only rows are kept only where no provider endpoint names the same method in the
same file and type, so a verb-attributed method of a type that is no controller keeps its row.

On a tree with no project file, where the compilation binds no ASP.NET reference, the named
arguments of a Visual Basic attribute are read from the attribute's own syntax. The name is
matched case-insensitively over `Route`, `Name`, `Order`, `Roles`, `Policy` and
`AuthenticationSchemes`, and a `Nothing` literal fills nothing, the way ASP.NET reads null.
`<AcceptVerbs("GET", "POST", Route:="accept")>` therefore maps both verbs under the class
route with the template appended, the list ASP.NET Core builds for the same controller.

## One flow per built tree (issue #162, fix)

On a built tree, `dataflows` reported one flow twice whenever the source pass and the assembly
pass anchored one of its nodes on different lines, because the key that pairs the two passes
held the source and sink line numbers. The key now holds the files, the sink name, the
categories and the argument index, and each claimed key carries the claimed sink's statement
span. Reports of built trees carry fewer duplicate `Slices`; a tree that is only parsed is
unchanged.

## One slice per flow into a call in source (fix)

The source pass checks a call for sinks by its symbol and by its text, and it used to check the text of
an assigned value as well. `var stream = System.IO.File.Create(path);` therefore gave two slices, one with
the argument `path` and one with the argument `System.IO.File.Create(path)` and always the index 0. The
second one is gone. It could also name an argument that a pattern's `SinkParameters` leaves out, or a flow
that a sanitizer ends at the call, and those slices are gone too. The text of an assigned value still
decides when no call in it does, such as for a value stored by an object initializer.

A source that is read inside a sink call, as in `File.Delete(Console.ReadLine())`, was a new node each time
the call was checked, and could start a slice each time. It is now one node, so reports have fewer
`Nodes` and `Edges` as well. A suppression whose key ends in the text of a whole assigned call matches
nothing any more; use the text of the argument.

## The source pass reports every sink a value reaches (behavioral)

The source pass told two slices apart by their source, sink category, argument index and
argument text, so one value passed under the same name to several sinks of one category gave a
single slice, for the first of them. The sink's place in its file is now part of that key: six
calls give six slices, and a call in a loop still gives one. On a built tree the assembly pass
already reported those calls; the source pass now does, with source evidence, and each is still
reported once. The key a suppression file matches (`sourceCategory->sinkCategory:argument`) is
unchanged, so an existing suppression covers the separate slices too.

A method whose sink call does not bind, because an argument or a parameter has a type the tree
does not declare, had no summary of that sink, and its callers reported no flow. Summaries now
read such a call the way the flow walk does: by the qualified names of the methods Roslyn
offers for it, and by its text only when there is none. A call that does not bind is also
matched against the summary of the source method it names, so the flow reaches through several
methods.

An argument passed by name is now matched to the parameter it names. `Run(program: input,
label: "x")` was judged by the order the arguments were written in, which reported the wrong
argument or none.

## A flow through a helper has the category of its own argument's sink (behavioral)

An argument that a helper passes on to several sinks is reported under one category. The source pass
took the category of the sink it had found first in the helper, and both passes counted the sinks of
every parameter. A value that was run could be listed as `log`, `low`, and one that was only logged
as `command`, `high`. Both passes now keep the sink categories of each parameter, and the flow has
the most severe category that its own argument reaches and that the value is not sanitized for. The
same holds in the source pass for a value that reaches the sink through a member of an object, as in
`runner.Tool = tool; runner.Go();`, which was `interprocedural`, `medium`, or had the first category
of the helper. The assembly pass still gives such a value one flow for each category that it
reaches. A suppression that names the old category of a flow no longer matches it.
`MethodSummaries[].SinkCategories` still holds the categories of all parameters.

## Visual Basic methods hand their flows to their callers (behavioral)

The source pass did not know which method a Visual Basic body belongs to. No Visual Basic method
had a summary, so a value passed to a helper that runs it, returned from a helper that reads it, or
kept in a field gave no flow on a tree without a build. Those flows are now reported as they are
for C#, and the nodes in a body carry `methodId`. The bodies of constructors and operators, which
the source pass skipped, are read as well.

A parameter that is a source is one node, at the declaration of its method, where each read of it
used to be a source of its own. `Nodes` holds fewer sources for such a method, and a slice from a
parameter starts at the line of the declaration. A Visual Basic call that does not bind is still
judged by its text alone, so it reaches no summary.

## File copy sinks match the real copy surface (issue #163, behavioral)

The default pattern pack matched the bare `CopyTo` name against every method and the `CopyTo(`
text against every call, so `string.CopyTo`, `Array.CopyTo`, `ReadOnlySpan<char>.CopyTo` and a
`CopyTo` on the application's own type came out as `cli->file` flows although the application
writes no file, and `IFormFile.CopyToAsync` matched neither pattern.

The file sinks now name `System.IO.Stream.CopyTo`, `System.IO.Stream.CopyToAsync`,
`System.IO.FileInfo.CopyTo` and the upload copies of
`Microsoft.AspNetCore.Http.IFormFile`; the sink's tainted parameters are the receiver and the
destination argument, except `System.IO.FileInfo.CopyTo`, whose `destFileName` argument alone
is tainted. The bare `CopyTo` name and the `CopyTo(` text stay sinks for calls that
bind nothing only, through the new `UnboundOnly` flag of the built-in sink patterns, which a
custom pattern file cannot set: the flag is kept out of the report and out of the pattern
files' schema. `Patterns[]` in the `dataflows` report lists the pack as it now is: the two
`CopyTo` rows renamed (`Stream copy`, `Unresolved stream/file copy`) and the file-copy and
upload-copy rows added. Reports lose the
slices of in-memory copies, gain the `http->file` slice of an upload copy, and a package whose
application flows all ended at an in-memory copy drops to `Low` reachability confidence.

## A slice carries the lower of its endpoints' confidence (issue #167, fix)

`Slices[].Confidence` is the lower of the source pattern's and the sink pattern's confidence,
and the one-rank severity demotion of a `Low` confidence applies when either endpoint matched
it. A flow that starts at the built-in WebForms control-name source, or at a `Low` confidence
source of a custom pattern file, no longer keeps severity `high`. Method summaries and member
facts carry the lowest confidence of the source patterns behind their categories, so a source
propagated across methods keeps it.

## Windows Forms and WPF control values are sources by their type (issue #165, behavioral)

The built-in `webforms` sources judged a control read by the conventional name of its receiver
alone, so a text box was a source when its field was called `txtViewer` and not when the field
was called `_viewer`, and a `Dictionary` loop variable named `input` read through `.Value`
became a source for a program that reads nothing from outside.

Three namespace patterns now judge a bound control read on its declaring type, for
`System.Web.UI`, `System.Windows.Forms` and `System.Windows.Controls`, at `Medium`
confidence. The conventional-name pattern stays as the fallback, at `Low` confidence, for a
read whose receiver is a field or resolves to nothing, through the new `ReceiverNameOnly`
flag of the built-in source pattern: like `UnboundOnly`, the flag is kept out of the report,
so a custom pattern file cannot set it. The receiver rule holds in the summary collector too, the way the graph
walk's matcher applies it, so a helper that reads `input.Value` off a parameter seeds no
`webforms` source across the method boundary, whatever carries the value back: a return, an
`out` assignment or a field write. `docs/pattern-packs.md` lists the pattern set as it now is.

## Assemblies in a package repository folder are the package's own (issue #160, fix)

`methods` read the package's own tool assemblies under an in-tree `packages/` folder as the
application's code, and reported the package reachable with `High` confidence for an
application whose source never calls it. A file under `packages/<id>.<version>/`, under
`packages/<lowercased id>/<version>/`, or under a folder that a `project.assets.json`
`packageFolders` entry declares is now that package's dependency whatever the restore tables
say: its rows stay out of `Methods`, `MethodCalls` and `CallGraph`, its purl names the package,
and a real call into the package still binds and carries the purl. The rule stops at the scan
root: a `--path` that is itself a package repository folder, in either layout, analyzes that
package as the application, and so does a root at the repository folder itself or at one
package's id folder of all its versions, when nothing else under the root is application code,
so `Methods`, `MethodCalls` and `CallGraph` answer that content instead of coming out empty.

## Exceptions carry only what a call or a throw puts in them (issue #186, behavioral)

The assembly pass gave the variable of a catch the taint of every value on the evaluation stack
at any instruction of its try. Reading a tainted `bool` in an `if` was enough: a log of the
caught exception became a flow, although the exception held nothing from outside. A catch now
takes the taint of the thrown value, and of the arguments and the receiver of the calls and
object creations inside its try. An indexer, a property setter, a user-defined operator, a
`foreach` and an `await` are calls as well: a missing dictionary key is in the message of its
`KeyNotFoundException`. So are a range, an index from the end of a list, a list, slice or
positional pattern that reads an element, a deconstruction, and the `ToString()` that an
interpolated string or a concatenation calls on an object. An interpolated string is formatted at
once unless it becomes a `FormattableString` or an `IFormattable`. A `using` hands its resource to
`Dispose` and a `with` expression the record it copies. A tuple comparison hands over the elements
that an operator of their own compares, and a collection expression of a type outside `System` its
elements. Visual Basic hands over what it converts from `String` or `Object`, except to `Char`, and
the operands of its operators on `Object`. The receiver of a C# 14 extension method is its first
argument, and the value before `?.` is the receiver of the call after it.

These hand over nothing, because no exception they raise holds the value: a comparison or a
concatenation of strings, `String.Format` of numbers and strings, a `Like`, the text of a number, a
`char`, a `bool`, an enum, a `Guid`, a date or time, or a nullable of one of these, the operators
of `decimal`, `BigInteger`, `Rune` and the date types, the construction of a tuple, an anonymous
type or a span, a conversion of a number to `int?`, a `switch` on text, a `lock` or `SyncLock`, an
implicit conversion, and a getter without parameters. `Task.Result` and `Lazy.Value` are the
exception among the getters, because they throw what the work behind them threw. A call that is
given a format provider hands over its operands all the same, since the provider may be asked to
write the value. The exceptions are `null` and a provider whose type in the code is one of the
framework's, such as `CultureInfo`.

The old value of an `out` argument is not handed over, since C# does not let the called method
read it. In an assembly only the definition of that method says that the parameter is `out`, and
it is looked up in the calling assembly and in the framework. An `out` argument of a method in
any other assembly is handed over like a `ref` one. Visual Basic and F# let a method read the old
value of an `<Out>` parameter, and a flow through such a method is not reported when the
definition is found.

The same change finds flows that were missed. The body of a `catch ... when` was not analyzed at
all, a value assigned in a `finally` block did not reach the code after it, and `throw;` handed
nothing to an outer catch.

The assembly pass also stops telling apart two paths that differ only in whether a local was
given a clean value, and tells apart two that read a field differently, so a field that only one
of several branches taints keeps its flow. A method that still has more states than its budget is
analyzed again with the states of different paths joined where the paths meet. Reports carry no
`state budget` lines in `Diagnostics` any more. A `joined-run limit` line means that a method was
cut short even so, and a `joined references to different places` line that paths referring to
different variables or delegates had to be combined. In both cases the results for that method may
be incomplete.

## A write through a reference replaces the value (behavioral)

A method that took a parameter by `ref` or `out` kept the value the parameter came with, whatever
the method assigned to it. An assignment now replaces the value for later reads in that method, on
the paths that assign it, in both passes. The old value stays where a reference to the parameter
may be kept under another name, and in a Visual Basic method that uses `On Error`.

The caller's variable keeps what it held before the call, even when the method writes a constant:
an override, an exception or an alias can leave the old value in place. A source that a method
writes into such a parameter reaches the caller, also through a second method that passes the
parameter on. When the caller passes a field, only the source pass can follow it. An array element
that is passed this way can be missed by both passes.

The assembly pass lost the value of a field that a method writes to such a parameter, as in
`void Read(out string value) { value = _text; }`. The caller's variable now gets what the field
holds at the call, whichever method stored it. The step through the call is a
`CallSummary` node. An application's value can reach a package this way, and the `Confidence` of that
package in `PackageReachability` is then `High`. The source pass did so only for a source that a
method stores in the field. It now knows what the caller stored there as well, also in a collection,
as with `store.Put(name, input)` before `store.TryGet(name, out var value)`.

A source that the written value no longer holds does not reach the caller: one that a sanitizer
has cleaned, as in `port = int.Parse(Console.ReadLine())`, and one that only decides which value is
written, as in `mode = typed == "fast" ? "-f" : "-s"`. The source pass still reports a source that
another method cleaned, one cleaned before it went into a field, and one in a condition that
declares a variable.

The source pass, which had no rule for exceptions, now follows the same one in C# and Visual
Basic, so a tree that is not built reports the flows through a caught exception that its build
reports. The catch variable is an `Assignment` node reached over an `ExceptionAssignment` edge.
One case is still reported wrongly by the assembly pass: in an async method, a `finally` block
that overwrites a tainted value with a clean one does not end the flow.

## Edges lead from the last steps of a value (behavioral)

A step used to get an edge from every step its value had passed before, so the edges grew with the
square of a flow's length. An edge now leads only from the steps the value can have passed last.
After `var b = a.Trim();` a call to `Concat(a, b)` has one edge from `a` and one from `b`, and none
from the steps before them. This holds for both passes.

In the assembly pass a field that a value is stored in is a step of its own, a `DataFlowNode` of kind
`Field` that `AssemblyFieldStore` edges lead to. Without it every reader of the field had an edge
from every store. The step has the place of the first step that leads to it, and a flow through a
field has one step more.

`Slices[].NodeIds` still lists every step of a flow, and `Slices[].EdgeIds` lists the edges between
them. `PackageReachability` still lists the lines a value reached after it passed a package. A
consumer that read "passed before" from a single edge has to follow the edges instead. The exported
graphs have fewer edges.

## Flows through long chains and reassigned parameters are found (issue #200, fix)

Both passes stopped after three rounds of method summaries, and the assembly pass after three rounds
over the method bodies. A flow through four methods or four static fields could be lost, depending
on the order they were declared in. A method is now visited again whenever a summary or field it read
has changed. The visits to one method end when they have cost a fixed amount of work, and
`Diagnostics` then has a line that ends in `flows through them may be missing`. The source pass now
also follows a parameter that one constructor hands to another, but not always where one of the two
is a primary constructor.

Flows through a parameter that its own method assigns are found in more shapes. The source pass
follows a swap by tuple assignment, `??=`, a value that goes through a field and back, a value
assigned later in a loop, one that a call writes into a local by `out`, and one that a call moves from
one `ref` argument to another. The assembly pass follows a local or parameter that a method passes on by
`ref`, and a value that it stores in a field and reads back. It still does not follow a field or
an array element that is itself passed by `ref`.

The method summaries of the source pass follow a value into a `StringBuilder`, a collection or an
array and out of it again, as in `made.Append(text); text = made.ToString();`, also when the
container is a field of the method's own object or one that the caller passed. In the method that
reads the input, a container that takes several values through calls such as `Append` or `Add` keeps
them all, where at most the last one counted.

In the method that reads the input, the source pass took the last assignment to a variable, whatever
branch it was in. It now follows each path, so `if (text == "") text = "ls";` keeps the flow, and so
does a value that moves through locals from one round of a loop to the next. A flow is gone when the
source and the sink are in branches that exclude each other. `text += "x"` no longer ends a flow, an
`out` argument ends it unless the callee writes a source or a tainted argument to it, and a property
accessor that uses another accessor passes the value on. A variable that has different sources on
different paths gives a slice for each. Where many paths meet, the graph has a `DataFlowNode` of the
new kind `Join`, with edges of the same kind.

An application with deep call chains reports more flows than before. Most of the new ones in packages
stay inside dependency code, with `Scope: dependency` and severity `low`.

## The call graph lists the calls the compiler adds (issue #176, behavioral)

`MethodCalls` and `CallGraph` left out every call that no expression in the source names. They
now hold the disposal of a `using`, the enumerator members of a `foreach`, the awaiter members of
an `await`, user-defined operators and conversions, deconstruction, the members that list, slice
and positional patterns and implicit indexers read, the copy constructor of a `with` expression,
the construction of a collection expression, and the base constructor call of a constructor that
does not write one. The evidence of such a row says which construct made the compiler add it.
Where such a call goes into Microsoft.NETCore.App, it gives no row. The exception is a base
constructor call, which gives one for every base but `object`. An `extern` constructor has no body
and gets no base constructor call.

The methods these calls reach leave `DeadCode`, and so do static constructors, which the runtime
runs, and what the static constructor of a used type calls. A `nameof` operand is no longer
listed as a property read. A compound assignment such as `box.P += 1` lists the getter and the
setter, and a deconstruction into properties lists the setters, where each listed one accessor
before. The call-graph node of a Visual Basic constructor with parameters is spelled as its call
rows spell it, so the constructor has one node where it could have two.

## A partly readable assembly keeps the members that can be read (issue #196, fix)

`methods` left out a whole assembly, or all members of a type, when one member named a type from an
assembly that is not there, and said nothing about it. Each member is now read on its own, and so
is each attribute of a member. A type whose base type, interface, struct field or generic
constraint cannot be loaded still loses its members. Every dll that is left out or read in part is
named, with what it lost, in a line of `Diagnostics` that starts with `Assembly inventory:`. The
MCP tools `dosai.services`, `dosai.ai_components` and `dosai.reachability` return `diagnostics` as
well.

## Restore output outside the scanned folder (`--restore-output`)

`methods`, `dataflows`, `crypto` and `agent-context` take `--restore-output <file>`, repeatable, naming a `project.assets.json` of a project under `--path` that the build writes outside it, as the artifacts output layout does. A consumer that scans one project folder of such a build and passes the file gets bound package calls, package versions and purls for transitive packages. Without the option the reports are unchanged. See `docs/commands.md`.

## Narrower rows in the named shapes

The changes below narrow the rows of the sections above, or fix shapes found in their review.
Consumers that diff reports against 5.1.0 see fewer slices and findings in the named shapes,
plus the diagnostics additions.

### Data flows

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
- A field or property that a method assigns from a source is a source where other methods read that
  member. The source pass went by its name alone, so `FileName` in one class made every `FileName` a
  source. It now goes by the type that declares the member, and for a member of an interface by the
  name, since any type may implement it. A member that only shares the name of such a member still
  counts when a source comes into it on another object: in an assignment such as
  `session.User = Console.ReadLine()`, through a constructor or a helper that stores its parameter
  there, through an `out` or `ref` argument of a method in the tree, or as an entry of the collection
  that the member holds. It also counts when its own type copies it from another object, as in
  `User = login.User`. A source that comes in through a reference of an interface type can be missed
  where the member is read through the class.
- A field that a method of the tree fills from a source through an `out` or `ref` argument is also a
  source for the other methods of its type in the source pass, as in `Read(out _name)` before another
  method runs `Process.Start(_name)`.
- `Request.Form`, `Request.Cookies` and `Request.Params` of classic ASP.NET are `http` sources where
  `System.Web` binds. The patterns that name them match no member of `System.Web`, so these three
  started no flow there, where `Request.QueryString` and, in C#, `Request["name"]` did.
- A `nameof` operand is no source and carries no taint, and the names inside `nameof` match no
  source `Code` pattern. A Visual Basic extension method that is called on its receiver hands its
  callers the same flows as one called by its full name. `dataflows` no longer ends with an `ArgumentNullException` on the
  Visual Basic lambdas whose return local has no name.
- `Slices[].Confidence` prints the canonical spelling (`Low`/`Medium`/`High`) of the
  lower endpoint rank, not a pattern file's own casing (issue #167's review).

### Methods

- `methods` no longer fails when a build replaces or deletes an assembly of the tree during the
  scan. `methods`, `dataflows` and `crypto` leave such a file out of the source compilation, and
  one line in `Diagnostics` counts the files and names them relative to the scan root. It replaces
  the `Could not add metadata reference` line of `dataflows` and `crypto`, which had the full path.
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
  names the absent hint path, and says a sibling's restore output is offered only
  when one holds an assembly of that name (issue #181). A hint path in a file that the project
  imports counts like its own.
- An unresolved call after `?.` keeps its `SourceUnresolved` row when another `?.` or `?[`
  follows, as in `s?.Missing()?.Length`, and a call chained on a failed `Select` loses the row
  whether the chain goes on with `?.`, `??` or `?:` (issue #174). A missing call on a cast or on
  `x as T` keeps its row, because the receiver has the type `T` whatever `x` is.
- A scan root at a repository folder holding only a project file beside the
  packages answers the packages: a bare project file is not application code.

### Crypto

- A bound symbol is judged by what it binds to, not by its rendered text. An enum
  member named `Random` or `MD5`, a source class named `Random`, a call into a
  `Rand.Core` namespace and a method whose parameter type mentions
  `System.Security.Cryptography` no longer take insecure-RNG or weak-hash findings;
  the line fallback on a compiled tree likewise skips candidates the binding proves
  are enum members or source types. `rand`/`srand` match only as the called name.
  The insecure-RNG summary no longer claims a security context (issue #182).
  Native imports (`[DllImport]` and `[LibraryImport]` methods, such as `EVP_md5`)
  and members from outside the tree whose signature takes or returns a crypto type
  (`X509Certificate2` in `DataProtectionProvider.Create` or `UseHttps`) are still
  reported, as in 5.1.0.
- `DOSAI-CRYPTO-INSECURE-RNG` has severity `Low`, down from `Medium`, for `System.Random` and
  for `rand` and `srand`. Most uses of a non-cryptographic generator protect nothing, and the
  rule does not see what the value is for. Its confidence stays `High` (issue #182).
- The line fallback judges each word where it stands. A namespace, a `using` directive or an alias,
  a generic class, a `nameof` operand and a word in a longer string give no finding. A string
  counts when its whole value names an algorithm, and it then gives every algorithm it names:
  `"DES-CBC3-SHA"` is 3DES and SHA-1, and `"RC4-MD5"` is RC4 and MD5. Only the digest of an OAEP
  padding is left out: `"RSA/ECB/OAEPWithMD5AndMGF1Padding"` is RSA. The names are those of
  BouncyCastle (`"DES/CBC/WithCTS"`, `"SHA-256withRSAandMGF1"`), of the ciphers, digests, suites
  and cipher lists of OpenSSL, of the IANA TLS suites, of JOSE (`"RSA-OAEP-256"`, `"HS256"`), of
  .NET (class names such as `"SHA1Managed"`, the names `CryptoConfig` accepts and the XML-DSig and
  XML-Enc URIs of `SignedXml`), `arcfour` and `ecdsa-sha2-nistp256` of SSH, and `PBKDF2With...` of
  Java. An HMAC is reported as one and not as the digest it uses (`"HMAC-SHA1"`, `"hmac-md5"`).
  An item that a cipher list excludes with `!` or `-`, or only moves with `+`, is not a use. Case
  does not matter in a name joined from several parts, such as `"des-ede3-cbc"`. A single word, or a
  digest and its size, counts only in upper case or in the spelling of .NET or BouncyCastle
  (`"MD5"`, `"SHA-256"`,
  `"TripleDES"`, not `"md5"` or `"sha-256"`). Every part must be a known word, so a path such as
  `"DES/index.html"` and a sentence such as an SQL query that calls `MD5(...)` do not count. A
  concatenation of constants is read as the one string it makes, and in any other concatenation
  each literal is read by itself. A literal on the line of a declaration, such as
  `=> Use("DES-ECB")`, is read too. A name that binds to nothing and code in an inactive `#if` block
  are still judged by their text (issue #182).
- A call to a method of a referenced type that is not itself a crypto type is a
  crypto operation when the method's declared signature names a crypto type. The
  crypto type its call returns now counts as well: a referenced `RSA Load(string)`
  is an RSA operation and `Task<X509Certificate2> FetchAsync(string)` an X.509 one.
  The crypto type may sit in an array, a type argument, the outer type of a nested
  type such as `Dictionary<string, X509Certificate2>.ValueCollection`, a function
  pointer or the receiver of a C# 14 extension member. A type parameter counts
  when its constraints name a crypto type, directly or through another type
  parameter: `Sign<TKey>(byte[], TKey) where TKey : AsymmetricAlgorithm` called
  with an argument of type `RSA` is an RSA operation. A generic whose own signature
  names no crypto type is no crypto operation when it is called with one:
  `Enumerable.ToArray` over certificates is not, and neither is `Get()` on a
  `Holder<RSA>`.
- Such a method is classified by its declared name and parameter types, with the
  crypto types its call takes or returns added. A class named `Random` that the
  caller declares and uses as a type argument adds no crypto word, and neither does
  a tuple element named `Md5`. A method that takes or returns a crypto type itself
  keeps its own full name and parameter types when they name a crypto namespace,
  with the crypto type its call returns added. A referenced
  `RSA GetPublicKey(X509Certificate2)` is therefore an RSA operation.

### Dependency flows

- `PackageReachability` in `dataflows` and `agent-context` has `Medium` confidence for a package whose
  flows all lie in dependency code when calls from application code lead to a method with such a flow,
  directly or through another package. It was `Low`, as for a package that nothing uses. The slices
  keep `Scope: dependency` and severity `low`.
- A controller of a package is an entry point when the application serves it: the application's
  assembly carries the SDK's `ApplicationPartAttribute` for the package and calls `MapControllers`,
  `MapControllerRoute`, `UseMvc` or a similar method. Flows from its parameters then have no
  `Scope`, keep their severity and get exploit chains. Razor pages and minimal APIs of a package, and
  parts that code adds with `AddApplicationPart`, are not covered.
- An assembly that a project references by path (`HintPath`) and that the tree does not build is a
  dependency, and so is the copy in `bin/`. `methods` no longer lists its members and calls.
- `--dependency-flows reachable` starts its walk from what the source pass saw in
  addition to application assemblies: the members the C# and Visual Basic sources call
  or read, with the implementations those calls dispatch to, the base constructors of
  the program's own types, and the dependency types its nodes name. What a call reaches
  stays in whether or not a tainted value passes through the call. F# sources give the
  walk no starting point. When nothing in the source reaches a package the walk keeps
  every dependency body and the report's `Diagnostics` says reachable fell back to
  analyzing all of them (issue #183). The calls the compiler adds are starting points too, and a
  member named in `nameof` is not.
