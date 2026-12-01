using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Depscan;

public static partial class LanguageFrontendAnalyzer
{
    private const string FrontendModule = "LanguageFrontend";
    private const string RNativeParserModule = "R.NativeParser";
    private static readonly TimeSpan DefaultRParserTimeout = TimeSpan.FromSeconds(10);

    [GeneratedRegex(@"^\s*(?:namespace|module)\s+([\w\.]+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpNamespaceOrModule();

    [GeneratedRegex(@"^\s*open\s+(?:type\s+)?([\w\.]+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpOpen();

    [GeneratedRegex(@"^\s*(#r|#load)\s+""([^""]+)""", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpDirective();

    [GeneratedRegex(@"^#\s*(if|elif|else|endif)\b(.*)$", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpConditionalDirective();

    [GeneratedRegex(@"^\s*type\s+(\w+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpType();

    [GeneratedRegex(@"^\s*(?:let|member)\s+(?:rec\s+)?(?:\w+\.)?(\w+)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpFunction();

    // The `\\(?=\()` alternative recognizes R 4.1+ lambda assignment (`name <- \(args) ...`)
    // while rejecting string literals that merely contain backslashes (`pattern <- "\d+"`):
    // the backslash must be the lambda introducer, immediately followed by `(`.
    [GeneratedRegex(@"^\s*([A-Za-z_][\w\.]*)\s*(?:<-|=)\s*(?:function\s*\(|\\\()", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex RFunction();

    [GeneratedRegex(@"(?<name>[A-Za-z_][\w\.:]*)\s*\(", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex RCall();

    [GeneratedRegex(@"^\s*(?:[\w:<>,~*&]+\s+)+(?:([A-Za-z_][\w]*)::)?([A-Za-z_~][\w~]*)\s*\([^;]*\)\s*(?:const\s*)?(?:\{|$)", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex CppFunction();

    [GeneratedRegex(@"(?<name>[A-Za-z_][\w:]*)(?:\s*<[^>]+>)?\s*\(", RegexOptions.Compiled | RegexOptions.NonBacktracking)]
    private static partial Regex CppCall();

    public static bool IsFSharpCompilerServiceAvailable => TryLoadFSharpCompilerService() is not null;

    public static bool IsRNativeParserAvailable => ResolveExecutable("Rscript") is not null;

    /// <remarks>
    ///     Each file is analyzed on its own (its declarations, calls and dependencies depend only on
    ///     the file and the shared, thread-safe framework detection), so the files run on the worker
    ///     team and their results are appended in file order: the lists are the sequential loop's
    ///     for every worker count. A tree like dotnet/runtime has tens of thousands of C/C++ files.
    /// </remarks>
    public static (List<Method> Methods, List<Dependency> Dependencies, List<MethodCalls> MethodCalls) GetMethods(string path, bool includeFSharp = true)
    {
        var files = GetFiles(path).ToList();
        var results = new (List<Method> Methods, List<Dependency> Dependencies, List<MethodCalls> Calls)[files.Count];
        DedicatedStack.ForEach("Dosai language frontends", Math.Max(1, Dosai.MaxSymbolAnalysisWorkers), files.Count, index =>
        {
            var file = files[index];
            var result = (Methods: new List<Method>(), Dependencies: new List<Dependency>(), Calls: new List<MethodCalls>());
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension is ".fs" or ".fsi" or ".fsx")
            {
                if (includeFSharp)
                {
                    AnalyzeFSharp(path, file, result.Methods, result.Dependencies, result.Calls);
                }
            }
            else if (extension is ".r" or ".rmd" or ".qmd")
            {
                AnalyzeR(path, file, result.Methods, result.Dependencies, result.Calls);
            }
            else if (extension is ".cpp" or ".cc" or ".cxx" or ".c" or ".h" or ".hpp" or ".hh")
            {
                AnalyzeCpp(path, file, result.Methods, result.Dependencies, result.Calls);
            }

            results[index] = result;
        });

        var methods = new List<Method>(results.Sum(result => result.Methods.Count));
        var dependencies = new List<Dependency>(results.Sum(result => result.Dependencies.Count));
        var methodCalls = new List<MethodCalls>(results.Sum(result => result.Calls.Count));
        foreach (var result in results)
        {
            methods.AddRange(result.Methods);
            dependencies.AddRange(result.Dependencies);
            methodCalls.AddRange(result.Calls);
        }

        return (methods, dependencies, methodCalls);
    }

    private static void AnalyzeFSharp(string basePath, string file, List<Method> methods, List<Dependency> dependencies, List<MethodCalls> calls)
    {
        const string moduleName = FrontendModule;
        var lines = SafeFileRead.TryReadAllLines(file);
        if (lines is null)
        {
            return;
        }
        var namespaceName = "Global";
        var className = "Module";
        var moduleClassName = className;
        string? currentSourceId = null;
        var currentDeclarationIndent = int.MaxValue;
        int? typeDeclarationIndent = null;
        var lexerState = new FSharpLexerState();
        // The define set mirrors the C# pipeline: preprocessor symbols of the nearest fsproj's
        // target framework, else the scan root's, falling back to the latest modern net when no
        // project file narrows it.
        var preprocessor = new FSharpPreprocessor(FrameworkPreprocessorDefines.ForFile(basePath, file, ".fsproj"));
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var code = StripFSharpComment(line, ref lexerState);
            if (string.IsNullOrWhiteSpace(code))
            {
                continue;
            }
            var trimmedCode = code.TrimStart();
            if (trimmedCode.StartsWith('#'))
            {
                // File-based app directives (`#:property`, `#:package`, ...) are ignored by the
                // F# 11 compiler wherever they appear (FS-1337); they are never code or references.
                if (trimmedCode.StartsWith("#:", StringComparison.Ordinal))
                {
                    continue;
                }

                // Conditional directives update the active region even when the line itself sits
                // in an inactive one (an `#endif` there still closes its region); other compiler
                // and script directives (`#light`, `#nowarn`, `#time`, ...) are line-scoped and
                // only skipped. `#r`/`#load` fall through so reference extraction keeps working.
                if (FSharpConditionalDirective().Match(trimmedCode) is { Success: true } conditional)
                {
                    preprocessor.Apply(conditional.Groups[1].Value, conditional.Groups[2].Value.Trim());
                    continue;
                }

                if (!preprocessor.IsActive || FSharpDirective().Match(code) is not { Success: true })
                {
                    continue;
                }
            }
            else if (!preprocessor.IsActive)
            {
                // Inactive conditional text contributes no declarations, calls, or dependencies -
                // the branches the analysis define set (modern .NET, Release-shaped) leaves out.
                continue;
            }

            var indent = code.Length - code.TrimStart().Length;
            var module = FSharpNamespaceOrModule().Match(code);
            if (module.Success)
            {
                namespaceName = module.Groups[1].Value;
                className = namespaceName.Split('.').LastOrDefault() ?? "Module";
                moduleClassName = className;
                currentDeclarationIndent = int.MaxValue;
                typeDeclarationIndent = null;
                dependencies.Add(CreateDependency(basePath, file, namespaceName, namespaceName, i + 1, Math.Max(1, line.IndexOf(namespaceName, StringComparison.Ordinal) + 1)));
                continue;
            }
            var open = FSharpOpen().Match(code);
            if (open.Success)
            {
                var importedNamespace = open.Groups[1].Value;
                dependencies.Add(CreateDependency(basePath, file, importedNamespace, importedNamespace, i + 1, Math.Max(1, line.IndexOf(importedNamespace, StringComparison.Ordinal) + 1)));
                continue;
            }
            // F# script directives: `#r "nuget: Package, Version"`, `#r "Assembly"`, and
            // `#load "File.fsx"` are the script equivalent of package/project references.
            var reference = FSharpDirective().Match(code);
            if (reference.Success)
            {
                var target = reference.Groups[2].Value.Trim();
                string? declaredPurl = null;
                if (target.StartsWith("nuget:", StringComparison.OrdinalIgnoreCase))
                {
                    target = target["nuget:".Length..].Trim();
                    var versionSeparator = target.IndexOf(',');
                    if (versionSeparator > 0)
                    {
                        var version = target[(versionSeparator + 1)..].Trim();
                        target = target[..versionSeparator].Trim();
                        declaredPurl = PackageUrlResolver.DeclaredNuGetPurl(target, version);
                    }
                }
                if (!string.IsNullOrWhiteSpace(target))
                {
                    var dependency = CreateDependency(basePath, file, target, target, i + 1, Math.Max(1, line.IndexOf(target, StringComparison.Ordinal) + 1));
                    dependency.DeclaredPurl = declaredPurl;
                    dependencies.Add(dependency);
                }
                continue;
            }
            var type = FSharpType().Match(code);
            if (type.Success)
            {
                className = type.Groups[1].Value;
                currentDeclarationIndent = int.MaxValue;
                typeDeclarationIndent = indent;
                continue;
            }
            var function = FSharpFunction().Match(code);
            if (function.Success && !IsKeyword(function.Groups[1].Value) && !IsFSharpDeclarationKeyword(function.Groups[1].Value))
            {
                if (currentSourceId is not null && indent > currentDeclarationIndent)
                {
                    continue;
                }

                var name = function.Groups[1].Value;
                // Type members are always indented past their `type` line, so a `let` at or
                // left of the last type declaration's indentation is module level - in both
                // flat scripts and `module M = ...` bodies where everything is indented.
                // Without this reset, module functions that follow a `type` declaration stay
                // attributed to that type.
                if (typeDeclarationIndent is { } typeIndent && indent <= typeIndent)
                {
                    className = moduleClassName;
                }
                currentSourceId = CreateId(namespaceName, className, name, file, i + 1);
                currentDeclarationIndent = indent;
                methods.Add(CreateMethod(basePath, file, namespaceName, className, name, moduleName, currentSourceId, i + 1, Math.Max(1, line.IndexOf(name, StringComparison.Ordinal) + 1)));
            }

            foreach (Match call in FSharpCallWordRegex().Matches(code))
            {
                var name = call.Groups[1].Value.Split('.').Last();
                if (currentSourceId is null || IsKeyword(name) || IsFSharpDeclarationKeyword(name)) continue;
                calls.Add(CreateCall(basePath, file, currentSourceId, namespaceName, className, name, i + 1, call.Index + 1));
            }
        }
    }

    /// <summary>
    ///     Removes `//` line comments and skips `(* ... *)` block-comment text so commented-out
    ///     or documentation prose (for example `// Record constructors (F# 11)`) stops producing
    ///     phantom method calls. Comment markers inside string literals are honored for all three
    ///     F# string forms - normal (`\` escapes), verbatim (`@"..."`, where `""` is the escaped
    ///     quote and `\` is literal), and triple-quoted (`"""..."""`, no escapes) - and both
    ///     block comments and the multi-line string forms carry their state across lines. Block
    ///     comments nest per the F# rules: `(*)` closes immediately (the `*` is shared), and an
    ///     inner `(*` requires its own `*)`.
    /// </summary>
    private static string StripFSharpComment(string line, ref FSharpLexerState state)
    {
        var builder = new StringBuilder(line.Length);
        // Continuation lines of a multi-line literal are string body by definition: they cannot
        // hold a declaration, a directive, or a call, so their content is dropped rather than
        // rescanned as code. Content of a literal that opens and closes on one line is kept,
        // because `#r "nuget: ..."` and `#load "file.fsx"` are read from it.
        var insideMultiLineLiteral = state.String is FSharpStringKind.Verbatim or FSharpStringKind.TripleQuoted;
        for (var i = 0; i < line.Length; i++)
        {
            var current = line[i];
            if (state.BlockCommentDepth > 0)
            {
                if (current == '(' && i + 1 < line.Length && line[i + 1] == '*')
                {
                    state.BlockCommentDepth++;
                    i++;
                }
                else if (current == '*' && i + 1 < line.Length && line[i + 1] == ')')
                {
                    state.BlockCommentDepth--;
                    i++;
                }
                continue;
            }
            if (state.String != FSharpStringKind.None)
            {
                if (!insideMultiLineLiteral)
                {
                    builder.Append(current);
                }
                switch (state.String)
                {
                    case FSharpStringKind.Normal when current == '\\' && i + 1 < line.Length:
                        if (!insideMultiLineLiteral) builder.Append(line[i + 1]);
                        i++;
                        break;
                    case FSharpStringKind.Normal when current == '"':
                        state.String = FSharpStringKind.None;
                        break;
                    // A doubled quote is the verbatim escape, so it does not close the literal.
                    case FSharpStringKind.Verbatim when current == '"' && i + 1 < line.Length && line[i + 1] == '"':
                        if (!insideMultiLineLiteral) builder.Append(line[i + 1]);
                        i++;
                        break;
                    case FSharpStringKind.Verbatim when current == '"':
                        state.String = FSharpStringKind.None;
                        insideMultiLineLiteral = false;
                        break;
                    case FSharpStringKind.TripleQuoted when current == '"' && i + 2 < line.Length && line[i + 1] == '"' && line[i + 2] == '"':
                        i += 2;
                        state.String = FSharpStringKind.None;
                        insideMultiLineLiteral = false;
                        break;
                }
                continue;
            }
            if (current == '@' && i + 1 < line.Length && line[i + 1] == '"')
            {
                builder.Append(line[i..(i + 2)]);
                i++;
                state.String = FSharpStringKind.Verbatim;
                continue;
            }
            if (current == '"')
            {
                if (i + 2 < line.Length && line[i + 1] == '"' && line[i + 2] == '"')
                {
                    builder.Append(line[i..(i + 3)]);
                    i += 2;
                    state.String = FSharpStringKind.TripleQuoted;
                    continue;
                }
                builder.Append(current);
                state.String = FSharpStringKind.Normal;
                continue;
            }
            if (current == '\'' && IsFSharpCharLiteralAt(line, i) is { } literalEnd)
            {
                // Consume the whole char literal ('a', '\n', '\u0041') at once; a bare `'` is
                // the prime of an F# identifier (`x'`, `list''`), not a string opener.
                builder.Append(line[i..(literalEnd + 1)]);
                i = literalEnd;
                continue;
            }
            if (current == '(' && i + 1 < line.Length && line[i + 1] == '*')
            {
                // `(*)` is a complete (empty) F# comment: the `*` is shared by the open and
                // close tokens, so a `)` right after `(*` closes it again immediately.
                if (i + 2 < line.Length && line[i + 2] == ')')
                {
                    i += 2;
                    continue;
                }
                state.BlockCommentDepth++;
                i++;
                continue;
            }
            if (current == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                break;
            }
            builder.Append(current);
        }
        // A normal string literal cannot span a line break, so an unterminated one is a lexing
        // artifact; dropping it keeps the damage on its own line. Verbatim and triple-quoted
        // literals legitimately continue, so their state is kept.
        if (state.String == FSharpStringKind.Normal)
        {
            state.String = FSharpStringKind.None;
        }
        return builder.ToString();
    }

    private enum FSharpStringKind
    {
        None,
        Normal,
        Verbatim,
        TripleQuoted
    }

    /// <summary>Cross-line lexer state for the F# line scanner: nested block comments and the multi-line string forms.</summary>
    private struct FSharpLexerState
    {
        public int BlockCommentDepth;
        public FSharpStringKind String;
    }

    /// <summary>
    ///     Tracks F# conditional-compilation regions (`#if`/`#elif`/`#else`/`#endif`, with `#elif`
    ///     itself new in F# 11) across the lines of one file. Dosai compiles nothing, so the
    ///     define set is the analysis one: the preprocessor symbols of the file's nearest fsproj's
    ///     target framework, else the scan root's (<see cref="FrameworkPreprocessorDefines.ForFile" />),
    ///     matching what the analyzed project's own build defines, while `DEBUG`/`TRACE` stay
    ///     undefined - a Release-shaped build. Multi-target guards (`#if NET8_0_OR_GREATER`) are
    ///     near-universal in real F# libraries; treating them as undefined turned their bodies
    ///     into dropped text, and for a security scanner a missed sink in a guarded branch is
    ///     worse than a declaration the analyzed project's own target would not compile. This
    ///     matches the C# pipeline, whose parse options define the same set.
    /// </summary>
    private sealed class FSharpPreprocessor(IReadOnlySet<string> definedSymbols)
    {
        // One entry per open region: whether the enclosing regions are all active, whether any
        // branch of this region has been taken, and whether the current branch is active.
        private readonly Stack<(bool ParentActive, bool AnyBranchTaken, bool Active)> _regions = new();

        public bool IsActive => _regions.Count == 0 || _regions.Peek().Active;

        public void Apply(string directive, string condition)
        {
            switch (directive)
            {
                case "if":
                    var parentActive = IsActive;
                    var active = parentActive && EvaluateCondition(condition);
                    _regions.Push((parentActive, active, active));
                    break;
                case "elif":
                    if (_regions.Count == 0) break;
                    var region = _regions.Pop();
                    if (region.Active)
                    {
                        // A previous branch already ran; every later branch is inactive.
                        _regions.Push((region.ParentActive, true, false));
                    }
                    else
                    {
                        var takesBranch = !region.AnyBranchTaken && region.ParentActive && EvaluateCondition(condition);
                        _regions.Push((region.ParentActive, region.AnyBranchTaken || takesBranch, takesBranch));
                    }
                    break;
                case "else":
                    if (_regions.Count == 0) break;
                    var current = _regions.Pop();
                    _regions.Push((current.ParentActive, true, current.ParentActive && !current.AnyBranchTaken));
                    break;
                case "endif":
                    if (_regions.Count > 0) _regions.Pop();
                    break;
            }
        }

        /// <summary>
        ///     Evaluates an `#if`/`#elif` condition against the analysis define set: the
        ///     detected target framework's symbols are defined, everything else (including
        ///     `DEBUG`, `TRACE`, and custom symbols) is not. Only `!`, `&amp;&amp;`, `||`,
        ///     parentheses, and identifiers have an effect.
        /// </summary>
        private bool EvaluateCondition(string condition)
        {
            var tokens = CppConditionTokenRegex().Matches(condition ?? string.Empty)
                .Select(match => match.Value)
                .ToList();
            var position = 0;
            var result = ParseOr();
            return result;

            bool ParseOr()
            {
                var value = ParseAnd();
                while (position < tokens.Count && tokens[position] == "||")
                {
                    position++;
                    var right = ParseAnd();
                    value = value || right;
                }
                return value;
            }

            bool ParseAnd()
            {
                var value = ParseUnary();
                while (position < tokens.Count && tokens[position] == "&&")
                {
                    position++;
                    var right = ParseUnary();
                    value = value && right;
                }
                return value;
            }

            bool ParseUnary()
            {
                if (position < tokens.Count && tokens[position] == "!")
                {
                    position++;
                    return !ParseUnary();
                }
                if (position < tokens.Count && tokens[position] == "(")
                {
                    position++;
                    var value = ParseOr();
                    if (position < tokens.Count && tokens[position] == ")") position++;
                    return value;
                }
                if (position < tokens.Count)
                {
                    var defined = definedSymbols.Contains(tokens[position]);
                    position++;
                    return defined;
                }

                return false;
            }
        }
    }

    private static void AnalyzeR(string basePath, string file, List<Method> methods, List<Dependency> dependencies, List<MethodCalls> calls)
    {
        if (TryAnalyzeRWithNativeParser(basePath, file, methods, dependencies, calls))
        {
            return;
        }

        var lines = SafeFileRead.TryReadAllLines(file);
        if (lines is null)
        {
            return;
        }
        // R Markdown and Quarto documents only contain R inside ```{r ...} chunks; prose and
        // other engines' chunks (python, sql, ...) must not contribute phantom functions or
        // calls, so notebook files are scanned chunk by chunk.
        var isNotebook = Path.GetExtension(file).ToLowerInvariant() is ".rmd" or ".qmd";
        var insideChunk = false;
        var insideRChunk = false;
        var currentFunction = "script";
        var currentSourceId = CreateId("R", Path.GetFileNameWithoutExtension(file), currentFunction, file, 1);
        methods.Add(CreateMethod(basePath, file, "R", Path.GetFileNameWithoutExtension(file), currentFunction, FrontendModule, currentSourceId, 1, 1));
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (isNotebook)
            {
                var fence = line.TrimStart();
                if (fence.StartsWith("```", StringComparison.Ordinal))
                {
                    if (insideChunk)
                    {
                        insideChunk = false;
                        insideRChunk = false;
                    }
                    else
                    {
                        insideChunk = true;
                        // The chunk header's first token is the engine: `{r}`, `{r, echo=TRUE}`,
                        // `{r setup}`. Requiring a delimiter after the `r` keeps other engines
                        // whose names start with r (`{rstan}`) out of the R scan.
                        insideRChunk = RFenceRegex().IsMatch(fence);
                    }
                    continue;
                }

                if (!insideRChunk)
                {
                    continue;
                }
            }

            // R only has `#` comments; stripping them keeps commented-out prose (for example
            // `# Lambda syntax (R 4.1+)`) from producing phantom calls and keeps `#` inside
            // string literals intact.
            var commentIndex = IndexOfRComment(line);
            var code = commentIndex < 0 ? line : line[..commentIndex];
            var function = RFunction().Match(code);
            if (function.Success)
            {
                currentFunction = function.Groups[1].Value;
                currentSourceId = CreateId("R", Path.GetFileNameWithoutExtension(file), currentFunction, file, i + 1);
                methods.Add(CreateMethod(basePath, file, "R", Path.GetFileNameWithoutExtension(file), currentFunction, FrontendModule, currentSourceId, i + 1, Math.Max(1, line.IndexOf(currentFunction, StringComparison.Ordinal) + 1)));
            }

            foreach (Match library in RLibraryRegex().Matches(code))
            {
                dependencies.Add(CreateDependency(basePath, file, library.Groups[1].Value, library.Groups[1].Value, i + 1, library.Index + 1));
            }

            foreach (Match call in RCall().Matches(code))
            {
                var name = call.Groups["name"].Value;
                if (IsKeyword(name)) continue;
                calls.Add(CreateCall(basePath, file, currentSourceId, "R", Path.GetFileNameWithoutExtension(file), name, i + 1, call.Index + 1));
            }
        }
    }

    /// <summary>
    ///     If a F# char literal starts at <paramref name="start" />, returns the index of its
    ///     closing quote; otherwise null. Content must be 1-8 characters with no whitespace -
    ///     covering `'a'`, `'\n'`, and `'\u0041'` - so identifier primes (`x'`, `list''`) and
    ///     an unterminated `'` are rejected instead of swallowing the rest of the line.
    /// </summary>
    private static int? IsFSharpCharLiteralAt(string line, int start)
    {
        var contentLength = 0;
        var index = start + 1;
        while (index < line.Length && contentLength <= 8)
        {
            var current = line[index];
            if (current == '\\')
            {
                if (index + 1 >= line.Length) return null;
                index += 2;
                contentLength += 2;
                continue;
            }
            if (current == '\'')
            {
                return contentLength >= 1 ? index : null;
            }
            if (char.IsWhiteSpace(current))
            {
                return null;
            }
            index++;
            contentLength++;
        }
        return null;
    }

    /// <summary>Returns the index of the first R comment marker (<c>#</c>) outside a string literal, or -1.</summary>
    private static int IndexOfRComment(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var current = line[i];
            if (quote != '\0')
            {
                if (current == '\\' && quote == '"')
                {
                    i++;
                }
                else if (current == quote)
                {
                    quote = '\0';
                }
            }
            else if (current is '"' or '\'')
            {
                quote = current;
            }
            else if (current == '#')
            {
                return i;
            }
        }
        return -1;
    }

    private static void AnalyzeCpp(string basePath, string file, List<Method> methods, List<Dependency> dependencies, List<MethodCalls> calls)
    {
        var lines = SafeFileRead.TryReadAllLines(file);
        if (lines is null)
        {
            return;
        }
        var className = Path.GetFileNameWithoutExtension(file);
        var currentFunction = "translation_unit";
        var currentSourceId = CreateId("C++", className, currentFunction, file, 1);
        methods.Add(CreateMethod(basePath, file, "C++", className, currentFunction, "VC++", currentSourceId, 1, 1));
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var include = CppIncludeRegex().Match(line);
            if (include.Success)
            {
                dependencies.Add(CreateDependency(basePath, file, include.Groups[1].Value, include.Groups[1].Value, i + 1, include.Index + 1));
            }

            var function = CppFunction().Match(line);
            var callScanOffset = 0;
            if (function.Success)
            {
                className = function.Groups[1].Success ? function.Groups[1].Value : className;
                currentFunction = function.Groups[2].Value;
                currentSourceId = CreateId("C++", className, currentFunction, file, i + 1);
                methods.Add(CreateMethod(basePath, file, "C++", className, currentFunction, "VC++", currentSourceId, i + 1, Math.Max(1, line.IndexOf(currentFunction, StringComparison.Ordinal) + 1)));

                var bodyStart = line.IndexOf('{', StringComparison.Ordinal);
                if (bodyStart < 0)
                {
                    continue;
                }

                callScanOffset = bodyStart + 1;
            }

            foreach (Match call in CppCall().Matches(line, callScanOffset))
            {
                var name = call.Groups["name"].Value;
                if (IsKeyword(name)) continue;
                calls.Add(CreateCall(basePath, file, currentSourceId, "C++", className, name, i + 1, call.Index + 1));
            }
        }
    }

    private static bool TryAnalyzeRWithNativeParser(string basePath, string file, List<Method> methods, List<Dependency> dependencies, List<MethodCalls> calls)
    {
        // Resolved through SafeProcess: only absolute PATH entries outside the scanned tree
        // are searched, so a tree-supplied Rscript cannot run.
        var rscript = SafeProcess.ResolveFromPath(["Rscript", "rscript"], [basePath]);
        if (rscript is null)
        {
            return false;
        }

        var scriptPath = Path.Combine(Path.GetTempPath(), $"dosai-r-parse-{Guid.NewGuid():N}.R");
        try
        {
            File.WriteAllText(scriptPath, """
args <- commandArgs(trailingOnly = TRUE)
pd <- getParseData(parse(file = args[[1]], keep.source = TRUE))
if (is.null(pd)) quit(status = 0)
pd <- pd[, c("line1", "col1", "token", "text", "parent", "id")]
write.table(pd, file = "", sep = "\t", row.names = FALSE, col.names = TRUE, quote = FALSE, na = "")
""");
            // --vanilla (--no-save --no-restore --no-site-file --no-init-file --no-environ)
            // keeps the scanned tree from contributing R startup files, and the neutral
            // working directory keeps anything R resolves relative to its own location out of
            // the tree. The parse script takes the file to parse as an absolute argument and
            // writes its table to stdout, so it does not depend on the working directory.
            var start = new ProcessStartInfo(rscript, $"--vanilla {Quote(scriptPath)} {Quote(Path.GetFullPath(file))}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = SafeProcess.NeutralWorkingDirectory() ?? string.Empty
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.TryWaitForExitStatus(RParserTimeout, out var exitStatus))
            {
                KillProcess(process);
                return false;
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();
            // A parser killed by a signal (memory pressure, external teardown) and a clean
            // non-zero exit are both unusable output; the caller falls back to the line parser
            // for either.
            if (exitStatus.Signal is not null || exitStatus.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return false;
            }

            var rows = ParseRParseData(stdout).ToList();
            var className = Path.GetFileNameWithoutExtension(file);
            var scriptId = CreateId("R", className, "script", file, 1);
            methods.Add(CreateMethod(basePath, file, "R", className, "script", RNativeParserModule, scriptId, 1, 1));

            foreach (var fn in InferRFunctions(rows))
            {
                methods.Add(CreateMethod(basePath, file, "R", className, fn.Name, RNativeParserModule, CreateId("R", className, fn.Name, file, fn.Line), fn.Line, fn.Column));
            }

            var sourceId = scriptId;
            foreach (var row in rows.OrderBy(row => row.Line).ThenBy(row => row.Column))
            {
                var matchingFunction = methods.Where(method => method.Module == RNativeParserModule && method.Name != "script" && method.LineNumber <= row.Line).OrderByDescending(method => method.LineNumber).FirstOrDefault();
                if (matchingFunction?.SourceSignature is not null)
                {
                    sourceId = matchingFunction.SourceSignature;
                }

                if (row.Token == "SYMBOL_FUNCTION_CALL" && !IsKeyword(row.Text))
                {
                    calls.Add(CreateCall(basePath, file, sourceId, "R", className, row.Text, row.Line, row.Column));
                }

                if (row is { Token: "SYMBOL_FUNCTION_CALL", Text: "library" or "require" })
                {
                    var package = rows.FirstOrDefault(candidate => candidate.Line == row.Line && candidate.Column > row.Column && candidate.Token is "SYMBOL" or "STR_CONST")?.Text.Trim('"', '\'');
                    if (!string.IsNullOrWhiteSpace(package))
                    {
                        dependencies.Add(CreateDependency(basePath, file, package, package, row.Line, row.Column, RNativeParserModule));
                    }
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(scriptPath)) File.Delete(scriptPath); }
            catch (IOException) { }
        }
    }

    private static TimeSpan RParserTimeout
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("DOSAI_R_PARSE_TIMEOUT_MS");
            return int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0
                ? TimeSpan.FromMilliseconds(milliseconds)
                : DefaultRParserTimeout;
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2_000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static IEnumerable<RParseRow> ParseRParseData(string stdout)
    {
        foreach (var line in stdout.Split('\n').Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length < 6 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNumber) || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var column)) continue;
            yield return new RParseRow(lineNumber, column, parts[2], parts[3], parts[4], parts[5]);
        }
    }

    private static IEnumerable<(string Name, int Line, int Column)> InferRFunctions(List<RParseRow> rows)
    {
        foreach (var functionToken in rows.Where(row => row.Token == "FUNCTION"))
        {
            var name = rows
                .Where(row => row.Line <= functionToken.Line && row.Token == "SYMBOL")
                .OrderByDescending(row => row.Line)
                .ThenByDescending(row => row.Column)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(name?.Text))
            {
                yield return (name.Text, name.Line, name.Column);
            }
        }
    }

    private static Method CreateMethod(string basePath, string file, string namespaceName, string className, string name, string module, string sourceSignature, int line, int column) => new()
    {
        Path = SafeRelative(basePath, file),
        FileName = Path.GetFileName(file),
        Assembly = "Source",
        Module = module,
        Namespace = namespaceName,
        ClassName = className,
        Attributes = "Public",
        Name = name,
        ReturnType = "Unknown",
        LineNumber = line,
        ColumnNumber = column,
        Parameters = [],
        CustomAttributes = [],
        SourceSignature = sourceSignature
    };

    private static Dependency CreateDependency(string basePath, string file, string name, string namespaceName, int line, int column, string module = FrontendModule) => new()
    {
        Path = SafeRelative(basePath, file),
        FileName = Path.GetFileName(file),
        Name = name,
        Namespace = namespaceName,
        Assembly = "Source",
        Module = module,
        LineNumber = line,
        ColumnNumber = column,
        NamespaceMembers = []
    };

    private static MethodCalls CreateCall(string basePath, string file, string sourceId, string namespaceName, string className, string targetName, int line, int column)
    {
        var targetId = $"external.{targetName}(*)";
        return new MethodCalls
        {
            Path = SafeRelative(basePath, file),
            FileName = Path.GetFileName(file),
            Assembly = "Source",
            Module = FrontendModule,
            Namespace = namespaceName,
            ClassName = className,
            CalledMethod = targetName,
            LineNumber = line,
            ColumnNumber = column,
            Arguments = [],
            ArgumentExpressions = [],
            CallType = CallType.MethodCall,
            SourceId = sourceId,
            TargetId = targetId,
            CallerMethod = sourceId.Split('.', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Split('(')[0],
            CallerNamespace = namespaceName,
            CallerClass = className,
            IsInternal = false
        };
    }

    private static string CreateId(string namespaceName, string className, string methodName, string file, int line) => $"{namespaceName}.{className}.{methodName}():Unknown@{Path.GetFileName(file)}:{line}";

    private static IEnumerable<string> GetFiles(string path)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".fs", ".fsi", ".fsx", ".r", ".rmd", ".qmd", ".cpp", ".cc", ".cxx", ".c", ".h", ".hpp", ".hh" };
        if (File.Exists(path))
        {
            return extensions.Contains(Path.GetExtension(path)) ? [path] : [];
        }
        return SafeFileRead.EnumerateAllFilesSafe(path)
            .Where(file => extensions.Contains(Path.GetExtension(file)));
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "then", "else", "elif", "for", "while", "do", "match", "with", "try", "catch", "finally", "let", "rec", "and", "fun", "function", "in", "open", "module", "type", "namespace", "return", "static", "new", "NULL", "nullptr", "sizeof", "switch", "case", "library", "require"
    };

    private static bool IsKeyword(string word) => Keywords.Contains(word);

    // F# declaration keywords that head real source lines (`inherit`, `override`, `abstract`,
    // `member`) read like calls to the line scanner but never name one. Kept separate from the
    // shared set because the R and C++ scanners use it too, and `when` (plyr) or `use` are
    // legitimate call names there.
    private static bool IsFSharpDeclarationKeyword(string word) =>
        word is "abstract" or "inherit" or "override" or "member" or "interface" or "val" or "yield" or "use" or "when" or "let" or "do" or "done" or "while" or "for" or "if" or "then" or "else" or "match";

    private static string SafeRelative(string basePath, string file) => Directory.Exists(basePath) ? SourceDocumentPaths.RelativePath(basePath, file) : Path.GetFileName(file);

    private static Assembly? TryLoadFSharpCompilerService()
    {
        try
        {
            return AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == "FSharp.Compiler.Service") ?? Assembly.Load("FSharp.Compiler.Service");
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    private static string? ResolveExecutable(string name)
    {
        // The historical candidates ("Rscript" then "rscript") are kept; resolution itself goes
        // through SafeProcess, which searches only absolute PATH entries outside the scan root
        // (no root is known for the availability probe).
        var candidates = name.Equals("Rscript", StringComparison.OrdinalIgnoreCase) ? new[] { name, "Rscript", "rscript" } : [name];
        return SafeProcess.ResolveFromPath(candidates.Distinct(StringComparer.Ordinal).ToArray(), excludedRoots: null);
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private sealed record RParseRow(int Line, int Column, string Token, string Text, string Parent, string Id);

    [GeneratedRegex(@"\b([A-Za-z_][\w\.]*)\s+(?:\(|""|[A-Za-z0-9_])", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex FSharpCallWordRegex();

    [GeneratedRegex(@"&&|\|\||!|\(|\)|[A-Za-z_][\w\.]*|\d+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CppConditionTokenRegex();

    [GeneratedRegex(@"^```\s*\{\s*r[\s,}]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RFenceRegex();

    [GeneratedRegex(@"\b(?:library|require)\s*\(\s*['\"" ]?([A-Za-z0-9_.]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex RLibraryRegex();

    [GeneratedRegex(@"^\s*#\s*include\s*[<\"" ]([^>\"" ]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CppIncludeRegex();
}
