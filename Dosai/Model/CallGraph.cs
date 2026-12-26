namespace Depscan.Model;

public class CallGraph
{
    public List<MethodCallEdge> Edges { get; set; } = [];
    public List<MethodNode> Nodes { get; set; } = [];

    /// <summary>
    ///     Source methods named as a candidate by a call site that did not bind cleanly (issue
    ///     #144), kept as a row or not. The call may reach any of them, so DeadCode never lists
    ///     them. Not serialized: the rows themselves are the published evidence.
    /// </summary>
    internal HashSet<string> UnboundCallCandidates { get; } = new(StringComparer.Ordinal);
}
