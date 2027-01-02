using System.Globalization;

namespace Depscan.DataFlow;

/// <summary>
///     The arguments that end up in members of objects, through any number of methods, and what one object's member
///     takes from another's. No summary depends on them, so they are settled once, after the summaries: in a
///     summary, each store below a long method would bring that method back.
/// </summary>
internal sealed class StoredArguments
{
    private readonly record struct Parameter(string Method, int Index);

    private sealed class MethodParameters
    {
        public Dictionary<int, MemberSources> Sources { get; } = [];
        public Dictionary<int, HashSet<ReceiverMember>> Read { get; } = [];
        public Dictionary<Parameter, HashSet<int>> PassedOn { get; } = [];
        public Dictionary<ReceiverMember, HashSet<int>> Stored { get; } = [];
    }

    // A value of many members that is stored in many others would otherwise be kept once for each pair of them.
    private const int SmallestRoom = 10_000;

    private readonly Dictionary<string, MethodParameters> _methods = new(StringComparer.Ordinal);
    private readonly Dictionary<ReceiverMember, HashSet<ReceiverMember>> _copied = [];
    private readonly Dictionary<string, int> _rooms = new(StringComparer.Ordinal);
    private readonly HashSet<string> _full = new(StringComparer.Ordinal);
    private string _body = "";

    public string? Diagnostic => _full.Count == 0
        ? null
        : string.Create(CultureInfo.InvariantCulture,
              $"Source members: {_full.Count} method(s) store more values in members and arguments than is kept for ") +
          "their length; flows through them may be missing.";

    /// <summary>Says which method stores from here on. It has room for a value for each of its characters.</summary>
    public void BeginBody(string method, int length)
    {
        _body = method;
        _rooms.TryAdd(method, Math.Max(SmallestRoom, length));
    }

    public void Copy(IReadOnlyCollection<ReceiverMember> read, ReceiverMember member)
    {
        if (read.Count > 0)
        {
            Add(_copied, member, read);
        }
    }

    public void Store(string method, IReadOnlyCollection<int> parameters, ReceiverMember member)
    {
        if (parameters.Count > 0)
        {
            Add(Of(method).Stored, member, parameters);
        }
    }

    public void PassOn(string method, IReadOnlyCollection<int> parameters, string callee, int parameter)
    {
        if (parameters.Count > 0)
        {
            Add(Of(method).PassedOn, new Parameter(callee, parameter), parameters);
        }
    }

    public void Pass(MemberSources sources, IReadOnlyCollection<ReceiverMember> read, string callee, int parameter)
    {
        if (sources.Categories.Count > 0)
        {
            AddSources(new Parameter(callee, parameter), sources);
        }

        if (read.Count > 0)
        {
            Add(Of(callee).Read, parameter, read);
        }
    }

    public void AddSourcesTo(DataFlowMemberFacts facts)
    {
        foreach (var (name, method) in _methods)
        {
            foreach (var (parameter, read) in method.Read)
            {
                AddSources(new Parameter(name, parameter), facts.SourcesOf(read));
            }
        }

        FollowParameters();
        foreach (var method in _methods.Values)
        {
            foreach (var (member, parameters) in method.Stored)
            {
                foreach (var parameter in parameters)
                {
                    if (method.Sources.TryGetValue(parameter, out var sources))
                    {
                        // To the caller that is another object, also when the callee stores the argument in its own.
                        facts.AddSources(member.FromOutside, sources);
                    }
                }
            }
        }

        foreach (var (member, read) in _copied)
        {
            facts.AddSources(member.FromOutside, facts.SourcesOf(read));
        }
    }

    private void FollowParameters()
    {
        var waiting = new Queue<Parameter>(_methods.SelectMany(method =>
            method.Value.Sources.Keys.Select(index => new Parameter(method.Key, index))));
        while (waiting.TryDequeue(out var parameter))
        {
            var method = _methods[parameter.Method];
            foreach (var (to, parameters) in method.PassedOn)
            {
                if (parameters.Contains(parameter.Index) && AddSources(to, method.Sources[parameter.Index]))
                {
                    waiting.Enqueue(to);
                }
            }
        }
    }

    /// <summary>Whether the parameter did not have all of the sources, or had them with a higher confidence.</summary>
    private bool AddSources(Parameter parameter, MemberSources sources)
    {
        var known = Of(parameter.Method).Sources;
        var held = known.GetValueOrDefault(parameter.Index, MemberSources.None);
        var all = known[parameter.Index] = held.With(sources);
        return all.Categories.Count > held.Categories.Count || all.Confidence != held.Confidence;
    }

    private void Add<TPlace, TValue>(Dictionary<TPlace, HashSet<TValue>> places, TPlace place,
        IReadOnlyCollection<TValue> values) where TPlace : notnull
    {
        if (_rooms.GetValueOrDefault(_body) <= 0)
        {
            _full.Add(_body);
            return;
        }

        if (!places.TryGetValue(place, out var known))
        {
            places[place] = known = [];
        }

        var before = known.Count;
        known.UnionWith(values);
        _rooms[_body] -= known.Count - before;
    }

    private MethodParameters Of(string method)
    {
        if (!_methods.TryGetValue(method, out var found))
        {
            _methods[method] = found = new MethodParameters();
        }

        return found;
    }
}
