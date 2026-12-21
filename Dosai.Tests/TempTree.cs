namespace Dosai.Tests;

/// <summary>
///     A temporary directory a test writes a source tree into, removed again when the test
///     ends. The constructor creates it under the system's temporary directory, named for the
///     issue the test belongs to, so a tree a crashed run leaves behind can be told from
///     another. Removal is best effort: a file another process still holds does not fail the
///     test. A test whose tree is always the same derives its fixture from this class and
///     writes the files in its own constructor.
/// </summary>
internal class TempTree : IDisposable
{
    public TempTree(string issue)
    {
        Root = Path.Combine(Path.GetTempPath(), $"dosai-{issue}-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    /// <summary>The root of the tree, the path the analyzers scan.</summary>
    public string Root { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
