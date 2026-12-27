using System.Reflection;
using Depscan.References;
using Depscan.Model;

namespace Depscan.Assemblies;

/// <summary>
///     What one copy of an assembly gave the inventory and what it could not give. Filled in place,
///     so a member that cannot be read costs that member only.
/// </summary>
internal sealed class AssemblyRead(string filePath, string? simpleName)
{
    public string FilePath { get; } = filePath;
    public List<Method> Methods { get; } = [];
    public List<string> Warnings { get; } = [];

    /// <summary>The identity to mark done: set once the copy's types were read.</summary>
    public string? Identity { get; set; }

    /// <summary>Why nothing could be read, or null when the assembly loaded.</summary>
    public string? LoadFailure { get; private set; }

    /// <summary>Whether the image is a reference assembly, which has its own counted diagnostic.</summary>
    public bool IsReferenceAssembly { get; private set; }

    /// <summary>Members of loaded types that have no row.</summary>
    public int LostMembers { get; private set; }

    /// <summary>Types the loader could not load, and the public members they declare, when countable.</summary>
    public int LostTypes { get; private set; }

    public int? LostTypeMembers { get; private set; }

    /// <summary>Rows that lack their attributes, base type or interfaces.</summary>
    public int DegradedRows { get; private set; }

    public bool EntryPointLost { get; private set; }

    /// <summary>Simple names of the referenced assemblies the load could not find.</summary>
    public HashSet<string> MissingReferences { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The missing assemblies that the report names, in ordinal order.</summary>
    public SortedSet<string> MissingDependencies { get; } = new(StringComparer.Ordinal);

    /// <summary>Every other cause, in words that carry no path, in ordinal order.</summary>
    public SortedSet<string> Reasons { get; } = new(StringComparer.Ordinal);

    private bool _lostKind;

    public bool Complete => LoadFailure is null && !_lostKind && LostMembers == 0 && LostTypes == 0
                            && DegradedRows == 0 && !EntryPointLost;

    /// <summary>Whether this copy is worth using in place of <paramref name="other" />.</summary>
    public bool IsBetterThan(AssemblyRead other)
    {
        if (Complete || other.Complete)
        {
            return Complete && !other.Complete;
        }

        if ((LoadFailure is null) != (other.LoadFailure is null))
        {
            return LoadFailure is null;
        }

        return Methods.Count != other.Methods.Count
            ? Methods.Count > other.Methods.Count
            : DegradedRows < other.DegradedRows;
    }

    public void NoteLoadFailure(Exception exception)
    {
        NoteMissing(exception);
        IsReferenceAssembly = exception.HResult == ReferenceAssemblyImage.LoadingReferenceAssemblyHResult;
        LoadFailure = MissingDependencies.Count > 0
            ? "missing dependency " + string.Join(", ", MissingDependencies)
            : AssemblyImage.RefusalReason(FilePath, exception);
    }

    public void NoteLostMember(Exception exception)
    {
        LostMembers++;
        NoteMissing(exception);
    }

    /// <summary>A whole kind of a type's members could not be listed.</summary>
    public void NoteLostKind(Exception exception)
    {
        _lostKind = true;
        NoteMissing(exception);
    }

    /// <summary>The public members that the unlisted kinds declare.</summary>
    public void NoteUnlistedMembers(int declared) => LostMembers += declared;

    public void NoteLostTypes(int types, int? declaredMembers, IEnumerable<Exception?> loaderExceptions)
    {
        LostTypes += types;
        LostTypeMembers = declaredMembers;
        foreach (var exception in loaderExceptions)
        {
            NoteMissing(exception);
        }
    }

    public void NoteDegraded(Exception exception)
    {
        DegradedRows++;
        NoteMissing(exception);
    }

    public void NoteLostEntryPoint(Exception exception)
    {
        EntryPointLost = true;
        NoteMissing(exception);
    }

    private void NoteMissing(Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        var (file, verb) = exception switch
        {
            FileNotFoundException notFound => (notFound.FileName, string.Empty),
            FileLoadException notLoaded => (notLoaded.FileName, "unloadable dependency "),
            BadImageFormatException badImage => (badImage.FileName, "unloadable dependency "),
            _ => (null, string.Empty)
        };

        if (SimpleNameOf(file) is { } name && !string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase))
        {
            MissingReferences.Add(name);
            if (exception is FileNotFoundException)
            {
                MissingDependencies.Add(name);
            }
            else
            {
                Reasons.Add(verb + name);
            }
        }
        else if (exception is TypeLoadException { TypeName: { Length: > 0 } typeName })
        {
            Reasons.Add($"type {typeName} could not be loaded");
        }
        else
        {
            Reasons.Add($"{exception.GetType().Name} while reading");
        }
    }

    // A loader exception names an assembly by its display name or by the file it tried.
    private static string? SimpleNameOf(string? file)
    {
        if (string.IsNullOrEmpty(file))
        {
            return null;
        }

        if (file.Contains('/') || file.Contains('\\'))
        {
            var last = file[(file.LastIndexOfAny(['/', '\\']) + 1)..];
            return Path.GetFileNameWithoutExtension(last) is { Length: > 0 } stem ? stem : null;
        }

        try
        {
            return new AssemblyName(file).Name is { Length: > 0 } name ? name : null;
        }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException)
        {
            return null;
        }
    }
}
