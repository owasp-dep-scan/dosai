using Depscan;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #165: <c>dataflows</c> decides by a field's name whether a Windows Forms, WPF or
///     WebForms control read is a source. The built-in source "ASP.NET WebForms control value (by
///     control name)" (Dosai/DataFlow.cs:1783) is a <c>Code</c> regex anchored at the start of the
///     operation's text, and the operation walker matches every <c>Code</c> source against that
///     text (Dosai/DataFlow.cs:5811-5818) before it consults what the read binds to, so a bound
///     System.Windows.Forms or System.Windows.Controls control read becomes a source only when its
///     receiver carries one of the conventional prefixes: no built-in source names either
///     namespace, so <c>_viewer.Text</c>, <c>this.txtViewer.Text</c> and a VB
///     <c>Me.txtViewer.Text</c> yield nothing while <c>txtViewer.Text</c> yields a slice. The same
///     text match fires on reads that bind to nothing control-shaped: a Dictionary loop variable
///     named <c>input</c> read through <c>.Value</c> becomes a webforms source, and the slice's
///     severity comes from the sink pattern (Dosai/DataFlow.cs:273), so a program that reads
///     nothing from outside is reported as a command flow. In the unbound WebForms case the
///     pattern's comment names (Dosai/DataFlow.cs:1777-1779), a legacy page whose System.Web types
///     resolve to nothing, the anchor also drops the <c>this.</c>-qualified read of the field the
///     bare read finds. The bound cases read the corpus fixture issue165-desk
///     (Dosai.Tests/Corpus/setup.sh) and skip without it, since the WindowsDesktop reference pack
///     only a restore fetches is what makes the reads bind; restore-only suffices because the
///     defect and the fix live in the source pass, which never reads a build's output for an
///     unbuilt tree. On a bound control read the namespace pattern supersedes the name fallback,
///     so the field's name decides existence only on trees that bind nothing, and the bound tests
///     pin the one severity such a read reports; the unbound cases stay Low under the confidence
///     rule of issue #167. An unbound base-qualified read gives no source, the regex naming no
///     base qualifier; no test pins that, the report naming none either.
/// </summary>
public sealed class Issue165ControlSourceTests
{
    // Run 1 of the reproducer, the report's Windows Forms form: every field is a
    // System.Windows.Forms.TextBox and the click handler passes each read to Process.Start.
    private const string DeskCorpusPath = "issue165-desk/Desk";

    private static readonly string[] DeskControlReads =
    [
        "_viewer.Text",
        "txtViewer.Text",
        "this.txtViewer.Text"
    ];

    // The report's WPF variant: one System.Windows.Controls.TextBox read as _nameBox.Text and
    // this._nameBox.Text, and the conventional txtName.Text the name pattern does find.
    private const string WpfCorpusPath = "issue165-desk/Wpf";

    private static readonly string[] WpfControlReads =
    [
        "_nameBox.Text",
        "txtName.Text",
        "this._nameBox.Text"
    ];

    // The report's Visual Basic variant: the same form in VB, the third read spelled with the
    // Visual Basic qualifier the regex accepts.
    private const string VbCorpusPath = "issue165-desk/Vb";

    private static readonly string[] VbControlReads =
    [
        "txtViewer.Text",
        "_viewer.Text",
        "Me.txtViewer.Text"
    ];

    // The receiver-name fallback: the conventional control name behind an optional this./Me.
    // qualifier, judged on field receivers and receivers that bind nothing only.
    private const string ReceiverNamePattern = @"^(?:(?i:this|me)\.)?(?i:(txt|tbx?|textbox|ddl|dropdown|hdn|hidden|input)[A-Za-z0-9_]*)\.(Text|Value|SelectedValue)$";

    // Run 2 of the reproducer: a console program whose only prefix-shaped read is a Dictionary
    // loop variable named input. Nothing is read from outside, so a correct report holds no
    // webforms source and no webforms slice here.
    private const string ConsoleProgram = """
        using System.Collections.Generic;
        using System.Diagnostics;

        namespace App;

        public static class Program
        {
            public static void Main()
            {
                var viewers = new Dictionary<string, string> { ["text"] = "less" };
                foreach (var input in viewers)
                {
                    Process.Start(input.Value);
                }
            }
        }
        """;

    // The guard against over-narrowing: the same conventional name on a field of a bound tree.
    // The fallback keeps judging field receivers when the references resolve, so a fix that
    // drops the name pattern for every bound read fails here.
    private const string ConventionalFieldProgram = """
        using System.Collections.Generic;
        using System.Diagnostics;

        namespace App;

        public static class Program
        {
            private static readonly KeyValuePair<string, string> input = new("text", "less");

            public static void Main()
            {
                Process.Start(input.Value);
            }
        }
        """;

    // Run 3 of the reproducer: a WebForms code-behind analyzed with no reference assemblies, so
    // System.Web.UI.WebControls.TextBox resolves to nothing and the conventional name is all
    // that is left for the read. The two calls differ only in the this. qualification.
    private const string UnboundWebFormsPage = """
        using System;

        namespace Pages;

        public class Default : System.Web.UI.Page
        {
            private readonly System.Web.UI.WebControls.TextBox txtName = new System.Web.UI.WebControls.TextBox();

            protected void OnClick(object sender, EventArgs e)
            {
                System.Diagnostics.Process.Start(txtName.Text);
                System.Diagnostics.Process.Start(this.txtName.Text);
            }
        }
        """;

    // The report's main reproducer. Fails on the code under test: only txtViewer.Text comes out,
    // because the anchored name regex drops _viewer.Text and this.txtViewer.Text although all
    // three reads bind the same System.Windows.Forms.TextBox.Text property.
    [SkippableFact]
    public void DataFlows_WinFormsControlReads_AreSourcesWhateverTheFieldIsNamed()
    {
        var result = DataFlowAnalyzer.Analyze(CorpusPathOrSkip(DeskCorpusPath));

        // The fixture must bind the controls, or the name fallback matches txtViewer.Text for
        // the wrong reason and the test proves nothing about binding.
        AssertFixtureBoundTheControlRead(result, "txtViewer.Text");
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Forms\.\w+\.(Text|Value|SelectedValue)$" });

        var missing = MissingControlReadSlices(result, DeskControlReads);
        Assert.True(missing.Count == 0,
            "the form's TextBox reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));

        // A bound control read reports one severity whatever the field is called: the namespace
        // pattern supersedes the Low-confidence name fallback, so the field's name decides
        // existence only, and the command sink's severity stands.
        Assert.Equal(["high"], SeveritiesOfControlReadSlices(result, DeskControlReads));
    }

    // The report's WPF variant, the System.Windows.Controls half of the same defect.
    [SkippableFact]
    public void DataFlows_WpfControlReads_AreSourcesWhateverTheFieldIsNamed()
    {
        var result = DataFlowAnalyzer.Analyze(CorpusPathOrSkip(WpfCorpusPath));

        AssertFixtureBoundTheControlRead(result, "txtName.Text");
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Controls\.\w+\.(Text|Value|SelectedValue)$" });

        var missing = MissingControlReadSlices(result, WpfControlReads);
        Assert.True(missing.Count == 0,
            "the window's TextBox reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));

        Assert.Equal(["high"], SeveritiesOfControlReadSlices(result, WpfControlReads));
    }

    // The report's Visual Basic variant. Fails on the code under test: the pre-fix binary
    // sources only txtViewer.Text here, the anchored regex missing the underscore field and the
    // Visual Basic qualifier exactly as it misses their C# spellings.
    [SkippableFact]
    public void DataFlows_VisualBasicControlReads_AreSourcesWhateverTheFieldIsNamed()
    {
        var result = DataFlowAnalyzer.Analyze(CorpusPathOrSkip(VbCorpusPath));

        AssertFixtureBoundTheControlRead(result, "txtViewer.Text");
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Forms\.\w+\.(Text|Value|SelectedValue)$" });

        var missing = MissingControlReadSlices(result, VbControlReads);
        Assert.True(missing.Count == 0,
            "the VB form's TextBox reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));

        Assert.Equal(["high"], SeveritiesOfControlReadSlices(result, VbControlReads));
    }

    // Run 2 of the reproducer. Fails on the code under test: the anchored name regex matches the
    // loop variable's text, so the report holds a webforms->command flow for a program that
    // reads nothing from outside.
    [Fact]
    public void DataFlows_DictionaryLoopVariableNamedInput_IsNotAWebFormsSource()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), ConsoleProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var sources = nodes.Values
            .Where(node => node.IsSource && node.Code == "input.Value")
            .Select(node => $"{node.Code} matched {string.Join(" and ", node.MatchedPatterns)}")
            .ToList();
        Assert.True(sources.Count == 0,
            "the Dictionary loop variable named input became a source although the program reads nothing from outside:\n" + string.Join("\n", sources));

        var slices = result.Slices
            .Where(slice => slice.SourceCategory == "webforms")
            .Select(slice => $"{slice.Severity} {slice.SourceCategory}->{slice.SinkCategory} {nodes[slice.SourceId].Code}")
            .ToList();
        Assert.True(slices.Count == 0,
            "the console program was reported as a webforms flow although it reads nothing from outside:\n" + string.Join("\n", slices));
    }

    // Run 3 of the reproducer, the unbound case the pattern's comment says the name match exists
    // for. Fails on the code under test: the this.-qualified read finds nothing although it is
    // the same field as the bare read the name fallback does find.
    [Fact]
    public void DataFlows_UnboundWebFormsPage_ThisQualifiedControlReadIsASource()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "Default.aspx.cs"), UnboundWebFormsPage);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var missing = MissingControlReadSlices(result, ["txtName.Text", "this.txtName.Text"]);
        Assert.True(missing.Count == 0,
            "the unbound page's control reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));
    }

    // The fallback keeps judging field receivers on a bound tree, so over-narrowing the gate
    // (unbound reads only) fails here while the loop variable above stays correctly absent.
    // Passes on the code before the fix too: it guards, not the defect.
    [Fact]
    public void DataFlows_ConventionalFieldOnBoundTree_KeepsTheNameFallback()
    {
        using var fixture = new TempTree();
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), ConventionalFieldProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var slice = Assert.Single(result.Slices, slice => slice.SourceCategory == "webforms" && nodes[slice.SourceId].Code == "input.Value");
        Assert.Equal("command", slice.SinkCategory);
        Assert.Contains(nodes[slice.SourceId].MatchedPatterns, pattern => pattern == ReceiverNamePattern);
    }

    private static string CorpusPathOrSkip(string relative)
    {
        var path = Path.Combine(CorpusLocation.Root, relative);
        Skip.If(!Directory.Exists(path), $"Corpus app '{relative}' is not present. Run Dosai.Tests/Corpus/setup.sh to create the pinned corpus (see Dosai.Tests/Corpus/README.md).");
        return path;
    }

    // A control read the conventional name finds is bound when its source node is typed: the
    // node of a bound System.Windows.Forms.TextBox.Text read carries the property's string type
    // (the C# or the Visual Basic spelling), while a read whose receiver resolved to nothing
    // carries no type. Without this guard the fixture could lose its packages and the test
    // above would pass for lack of the defect.
    private static void AssertFixtureBoundTheControlRead(DataFlowResult result, string conventionalRead)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var bound = result.Slices.Any(slice =>
            nodes[slice.SourceId].Code == conventionalRead &&
            (nodes[slice.SourceId].Type == "string" || nodes[slice.SourceId].Type == "String"));
        Assert.True(bound,
            $"the fixture's control read '{conventionalRead}' resolved to nothing, so the WindowsDesktop reference pack is missing and this test proves nothing. Restore the fixture (Dosai.Tests/Corpus/setup.sh) and re-run.");
    }

    private static List<string> MissingControlReadSlices(DataFlowResult result, string[] reads)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        return reads
            .Where(read => !result.Slices.Any(slice =>
                slice.SourceCategory == "webforms" &&
                slice.SinkCategory == "command" &&
                nodes[slice.SourceId].Code == read))
            .ToList();
    }

    // The distinct severities every webforms->command slice of the named reads reports.
    private static List<string> SeveritiesOfControlReadSlices(DataFlowResult result, string[] reads)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        return reads
            .SelectMany(read => result.Slices
                .Where(slice => slice.SourceCategory == "webforms" && slice.SinkCategory == "command" && nodes[slice.SourceId].Code == read)
                .Select(slice => slice.Severity))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private sealed class TempTree : IDisposable
    {
        public TempTree() => Directory.CreateDirectory(Root);

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dosai-issue165-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
