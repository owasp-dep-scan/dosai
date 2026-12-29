namespace Dosai.Tests;

/// <summary>
///     Writes the members of a <see cref="FlowProgram" />: entry methods that read a line, move it through random
///     statements of their own and pass it on to one or two helpers with random bodies. No variable is passed by
///     reference twice in one call, since neither pass follows two names for one variable.
/// </summary>
internal sealed class FlowProgramGenerator(int seed)
{
    private sealed record Helper(string Name, string[] Modes, bool Returns);

    private readonly Random _random = new(seed);
    private List<Helper> _helpers = [];
    private string[] _fields = [];
    private int _locals;

    public string Members(int cases) => string.Join("\n", Enumerable.Range(1, cases).Select(Case));

    private string Case(int number)
    {
        _helpers = [];
        _locals = 0;
        _fields = [$"Field{number}A", $"Field{number}B"];
        var members = new List<string>();
        for (var index = _random.Next(1, 3); index > 0; index--)
        {
            members.Insert(_random.Next(members.Count + 1), HelperMethod($"Help{number}{(char)('A' + index)}"));
        }

        var own = Block(["typed", "other"], depth: 0, statements: _random.Next(0, 4));
        var call = Call(_helpers[^1], ["typed", "other"]);
        members.Insert(0, $"static string {_fields[0]} = \"\", {_fields[1]} = \"\";");
        members.Insert(1, $$"""
            static void Case{{number}}()
            {
            var typed = Console.ReadLine();
            var other = "";
            {{own}}{{call}};
            {{(Chance(40) ? "Process.Start(other);" : "")}}
            }
            """);
        return string.Join("\n", members);
    }

    private string HelperMethod(string name)
    {
        var modes = Enumerable.Range(0, _random.Next(1, 3)).Select(_ => Pick("", "", "", "ref ", "ref ", "out "))
            .ToArray();
        string[] variables = [.. modes.Select((_, index) => $"p{index}")];
        var returns = Chance(50);
        var signature = string.Join(", ", modes.Select((mode, index) => $"{mode}string p{index}"));
        var assigned = modes.Select((mode, index) => mode == "out " ? $"p{index} = \"\";\n" : "");
        var body = Block(variables, depth: 0, statements: _random.Next(1, 4));
        var end = returns ? $"return {Value(variables)};" : Chance(60) ? $"Process.Start({Pick(variables)});" : "";
        _helpers.Add(new Helper(name, modes, returns));
        return $"static {(returns ? "string" : "void")} {name}({signature})\n" +
               $"{{\n{string.Concat(assigned)}{body}{end}\n}}";
    }

    private string Block(string[] variables, int depth, int statements)
    {
        var text = "";
        for (var index = 0; index < statements; index++)
        {
            if (Chance(8))
            {
                var local = $"local{_locals++}";
                text += $"var {local} = {Value(variables)};\n";
                variables = [.. variables, local];
                continue;
            }

            text += (depth < 2 && Chance(25) ? Nested(variables, depth + 1) : Statement(variables)) + "\n";
        }

        return text;
    }

    private string Statement(string[] variables)
    {
        var (target, other) = (Pick(variables), Pick(variables));
        return _random.Next(9) switch
        {
            0 or 1 => $"{target} = {Value(variables)};",
            2 => $"Process.Start({target});",
            3 => $"{Pick(_fields)} = {Value(variables)};",
            4 when target != other => $"({target}, {other}) = ({other}, {target});",
            5 => $"{target} += {Value(variables)};",
            6 => $"{target} ??= {Value(variables)};",
            7 or 8 when _helpers.Count > 0 => Call(_helpers[^1], variables) + ";",
            _ => $"{target} = {other};"
        };
    }

    private string Nested(string[] variables, int depth)
    {
        string Body() => Block(variables, depth, _random.Next(1, 3));
        return _random.Next(5) switch
        {
            0 => $"if (Flag())\n{{\n{Body()}}}",
            1 => $"if (Flag())\n{{\n{Body()}}}\nelse\n{{\n{Body()}}}",
            2 => $"while (Flag())\n{{\n{Body()}}}",
            3 => $"try\n{{\n{Body()}if (Flag()) throw new Exception();\n{Body()}}}\ncatch (Exception)\n{{\n{Body()}}}",
            _ => $"try\n{{\n{Body()}}}\nfinally\n{{\n{Body()}}}"
        };
    }

    private string Value(string[] variables) => _random.Next(20) switch
    {
        < 9 => Pick(variables),
        < 12 => Pick("\"ls\"", "\"\""),
        < 14 => $"({Pick(variables)} + \"x\")",
        < 16 => $"(Flag() ? {Pick(variables)} : {Pick(variables)})",
        16 => $"{Pick(variables)}.Trim()",
        17 => Pick(_fields),
        _ when _helpers.FindLast(helper => helper.Returns && helper.Modes.All(mode => mode == "")) is { } helper =>
            Call(helper, variables),
        _ => Pick(variables)
    };

    private string Call(Helper helper, string[] variables)
    {
        var free = variables.ToList();
        var arguments = helper.Modes.Select(mode =>
        {
            if (mode == "" || free.Count == 0) return mode == "" ? Argument(variables) : null;
            var variable = free[_random.Next(free.Count)];
            free.Remove(variable);
            return mode + variable;
        }).ToList();
        return arguments.Contains(null)
            ? $"{variables[0]} = {variables[0]}"
            : $"{helper.Name}({string.Join(", ", arguments)})";
    }

    private string Argument(string[] variables) =>
        Chance(20) ? $"({Pick(variables)} + \"x\")" : Chance(10) ? "\"\"" : Pick(variables);

    private bool Chance(int percent) => _random.Next(100) < percent;

    private string Pick(params string[] choices) => choices[_random.Next(choices.Length)];
}
