using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Depscan.Model;

namespace Depscan.Assemblies;

/// <summary>
///     Type forwarders, followed the same way by every IL lookup that meets one: the summary
///     lookup, stored field taint keys and the parameter-name lookup. A facade's
///     <c>TypeForwardedTo</c> row names the assembly that holds the type, and that assembly may
///     forward it again. Inspected metadata is untrusted, so a walk stops at the first
///     assembly it meets twice and after <see cref="MaxHops" /> hops.
/// </summary>
internal static class TypeForwarding
{
    /// <summary>Forwarding hops one walk follows; real chains are one or two facades long.</summary>
    internal const int MaxHops = 8;

    /// <summary>
    ///     Visits <paramref name="start" />, then each assembly <paramref name="next" /> forwards to,
    ///     until <paramref name="visit" /> answers true (the result) or the chain ends.
    /// </summary>
    public static bool Walk(string start, Func<string, bool> visit, Func<string, string?> next)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? current = start;
        for (var hop = 0; hop <= MaxHops && current is not null && seen.Add(current); hop++)
        {
            if (visit(current))
            {
                return true;
            }

            current = next(current);
        }

        return false;
    }

    /// <summary>The assembly the chain from <paramref name="start" /> ends at: the last one reached before it ends, cycles or runs out of hops.</summary>
    public static string Resolve(string start, Func<string, string?> next)
    {
        var last = start;
        Walk(start, current =>
        {
            last = current;
            return false;
        }, next);
        return last;
    }

    /// <summary>
    ///     The top-level forwarders of one assembly that name an assembly reference: the
    ///     forwarded type's full name (<c>Namespace.Name</c>) and the assembly it moved to. A
    ///     nested type moves with its enclosing type, so its own row adds nothing. A damaged row
    ///     forwards nothing; the rest of the table still reads.
    /// </summary>
    public static List<(string FullName, string Target)> Read(MetadataReader reader)
    {
        var rows = new List<(string FullName, string Target)>();
        foreach (var handle in reader.ExportedTypes)
        {
            try
            {
                var exported = reader.GetExportedType(handle);
                if (exported.IsForwarder && exported.Implementation.Kind == HandleKind.AssemblyReference)
                {
                    rows.Add((FullName(reader.GetString(exported.Namespace), reader.GetString(exported.Name)),
                        reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)exported.Implementation).Name)));
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException or KeyNotFoundException)
            {
                // One damaged row forwards nothing.
            }
        }

        return rows;
    }

    /// <summary>A forwarded type's key: <c>Namespace.Name</c>, or the name alone in the global namespace.</summary>
    public static string FullName(string ns, string name) => string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
}
