using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #165: <c>dataflows</c> decided by a field's name whether a Windows Forms, WPF or
///     WebForms control read is a source. The built-in source "ASP.NET WebForms control value (by
///     control name)" was a <c>Code</c> regex anchored at the start of the operation's text, and
///     the operation walker matched it before it consulted what the read binds to, so a bound
///     System.Windows.Forms or System.Windows.Controls control read became a source only when its
///     receiver carried one of the conventional prefixes: no built-in source named either
///     namespace, so <c>_viewer.Text</c>, <c>this.txtViewer.Text</c> and a VB
///     <c>Me.txtViewer.Text</c> gave nothing while <c>txtViewer.Text</c> gave a slice. The same
///     text match fired on reads that bind to nothing control-shaped: a Dictionary loop variable
///     named <c>input</c> read through <c>.Value</c> became a webforms source, so a program that
///     reads nothing from outside was reported as a command flow. In the unbound WebForms case, a
///     legacy page whose System.Web types resolve to nothing, the anchor also dropped the
///     <c>this.</c>-qualified read of the field the bare read found.
///     Two <c>Method</c> patterns now judge a bound control read on its declaring type, for
///     Windows Forms and for WPF beside the WebForms one, and the name pattern stays the fallback
///     for reads whose receiver is a field or resolves to nothing (<c>ReceiverNameOnly</c>). The
///     bound cases read the corpus fixture issue165-desk (Dosai.Tests/Corpus/setup.sh) and skip
///     without it, since the WindowsDesktop reference pack only a restore fetches is what makes
///     the reads bind; restore-only suffices because the source pass never reads a build's output
///     for an unbuilt tree. On a bound control read the namespace pattern supersedes the name
///     fallback, so the field's name decides existence only on trees that bind nothing, and the
///     bound tests pin the one severity such a read reports; the unbound cases stay Low under the
///     confidence rule of issue #167. An unbound base-qualified read gives no source, the regex
///     naming no base qualifier; no test pins that, the report naming none either.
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

    // Run 2 of the reproducer, across method boundaries: the parameter named like a control is
    // read only inside helpers, so the summary collector decides, and its value crosses back
    // through a return, an out assignment and a field write. The program's only value is a
    // constant KeyValuePair, so nothing in it reads from outside.
    private const string HelperBoundariesProgram = """
        using System.Collections.Generic;
        using System.Diagnostics;

        namespace App;

        public static class Program
        {
            private static string held = "";

            public static void Main()
            {
                var pair = new KeyValuePair<string, string>("k", "v");
                Process.Start(Get(pair));
                string taken;
                Take(pair, out taken);
                Process.Start(taken);
                Set(pair);
                Process.Start(held);
            }

            public static string Get(KeyValuePair<string, string> input) => input.Value;

            public static void Take(KeyValuePair<string, string> input, out string value) => value = input.Value;

            public static void Set(KeyValuePair<string, string> input) => held = input.Value;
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

    // The report's main reproducer. Before the fix only txtViewer.Text came out, because the
    // name regex dropped _viewer.Text and this.txtViewer.Text although all three reads bind the
    // same System.Windows.Forms.TextBox.Text property.
    [SkippableFact]
    public void DataFlows_WinFormsControlReads_AreSourcesWhateverTheFieldIsNamed()
    {
        var result = DataFlowAnalyzer.Analyze(CorpusLocation.PathOrSkip(DeskCorpusPath));

        // The fixture must bind the controls, or the name fallback matches txtViewer.Text for
        // the wrong reason and the test proves nothing about binding.
        AssertFixtureBoundTheControlRead(result, "txtViewer.Text");
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Forms\.(TextBox|TextBoxBase|MaskedTextBox|RichTextBox|ComboBox|ListBox|CheckedListBox|ListControl|DateTimePicker|NumericUpDown|TrackBar|UpDownBase|DomainUpDown|ToolStripControlHost)\.(Text|Value|SelectedValue)$" });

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
        var result = DataFlowAnalyzer.Analyze(CorpusLocation.PathOrSkip(WpfCorpusPath));

        AssertFixtureBoundTheControlRead(result, "txtName.Text");
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Controls\.(TextBox|ComboBox|Slider|DatePicker)\.(Text|Value|SelectedValue)$" });
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Controls\.Primitives\.(TextBoxBase|Selector|RangeBase)\.(Text|Value|SelectedValue)$" });

        var missing = MissingControlReadSlices(result, WpfControlReads);
        Assert.True(missing.Count == 0,
            "the window's TextBox reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));

        Assert.Equal(["high"], SeveritiesOfControlReadSlices(result, WpfControlReads));
    }

    // The report's Visual Basic variant. Before the fix only txtViewer.Text was a source here,
    // the name regex missing the underscore field and the Visual Basic qualifier exactly as it
    // missed their C# spellings.
    [SkippableFact]
    public void DataFlows_VisualBasicControlReads_AreSourcesWhateverTheFieldIsNamed()
    {
        var result = DataFlowAnalyzer.Analyze(CorpusLocation.PathOrSkip(VbCorpusPath));

        AssertFixtureBoundTheControlRead(result, "txtViewer.Text");
        Assert.Contains(result.Patterns.Sources, pattern => pattern is { Match: DataFlowMatchKind.Regex, Pattern: @"^System\.Windows\.Forms\.(TextBox|TextBoxBase|MaskedTextBox|RichTextBox|ComboBox|ListBox|CheckedListBox|ListControl|DateTimePicker|NumericUpDown|TrackBar|UpDownBase|DomainUpDown|ToolStripControlHost)\.(Text|Value|SelectedValue)$" });

        var missing = MissingControlReadSlices(result, VbControlReads);
        Assert.True(missing.Count == 0,
            "the VB form's TextBox reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));

        Assert.Equal(["high"], SeveritiesOfControlReadSlices(result, VbControlReads));
    }

    // Run 2 of the reproducer. Before the fix the name regex matched the loop variable's text,
    // so the report held a webforms->command flow for a program that reads nothing from outside.
    [Fact]
    public void DataFlows_DictionaryLoopVariableNamedInput_IsNotAWebFormsSource()
    {
        using var fixture = new TempTree("issue165");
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

    // The same rule across method boundaries, where the summary collector decides: before it
    // shared the receiver rule, the helper's `input.Value` read seeded a webforms source into
    // the summary and the program's constant pair reached the command sink as a webforms flow
    // through the return, the out assignment and the field write.
    [Fact]
    public void DataFlows_HelperReadingAParameterNamedLikeAControl_IsNotAWebFormsSource()
    {
        using var fixture = new TempTree("issue165");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), HelperBoundariesProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        var sources = nodes.Values
            .Where(node => node.IsSource && node.Code == "input.Value")
            .Select(node => $"{node.Code} matched {string.Join(" and ", node.MatchedPatterns)}")
            .ToList();
        Assert.True(sources.Count == 0,
            "the helper's parameter named input became a source although the program reads nothing from outside:\n" + string.Join("\n", sources));

        var slices = result.Slices
            .Where(slice => slice.SourceCategory == "webforms")
            .Select(slice => $"{slice.Severity} {slice.SourceCategory}->{slice.SinkCategory} {nodes[slice.SourceId].Code}")
            .ToList();
        Assert.True(slices.Count == 0,
            "the helper-boundaries program was reported as a webforms flow although it reads nothing from outside:\n" + string.Join("\n", slices));
    }

    // Run 3 of the reproducer, the unbound case the pattern's comment says the name match exists
    // for. Before the fix the this.-qualified read found nothing although it is the same field
    // as the bare read the name fallback found.
    [Fact]
    public void DataFlows_UnboundWebFormsPage_ThisQualifiedControlReadIsASource()
    {
        using var fixture = new TempTree("issue165");
        File.WriteAllText(Path.Combine(fixture.Root, "Default.aspx.cs"), UnboundWebFormsPage);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var missing = MissingControlReadSlices(result, ["txtName.Text", "this.txtName.Text"]);
        Assert.True(missing.Count == 0,
            "the unbound page's control reads did not all become sources although each is passed to Process.Start:\n" + string.Join("\n", missing));
    }

    // A field whose bound type is a framework container is not a control whatever its
    // conventional name: the binding proved `input` a KeyValuePair, so the name fallback
    // must not judge it (the review of the #165 fix on the branch that carried it; the
    // test this replaces pinned the opposite). Source-declared and package control types
    // keep the fallback, and a read that binds nothing keeps it too.
    [Fact]
    public void DataFlows_FrameworkContainerFieldNamedLikeAControl_IsNotAWebFormsSource()
    {
        using var fixture = new TempTree("issue165");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), ConventionalFieldProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);

        Assert.DoesNotContain(result.Slices, slice => slice.SourceCategory == "webforms" && nodes[slice.SourceId].Code == "input.Value");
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

    // The review of the #165 fix: the bound patterns took every type in their namespace
    // (`System.Windows.Forms.\w+`), so a Label, a Button, the form's own title and a
    // ProgressBar were user input, while WPF's ComboBox.SelectedValue and Slider.Value —
    // declared on Selector and RangeBase under Controls.Primitives — matched nothing. The
    // stub types below declare their members where the framework declares them, so the
    // declaring-type patterns are what answer.
    private const string DesktopStubsProgram = """
        using System.Diagnostics;

        namespace System.Windows.Forms
        {
            public class Control { public string Text { get; set; } = ""; }
            public class TextBoxBase : Control { public new string Text { get; set; } = ""; }
            public class TextBox : TextBoxBase { }
            public class Label : Control { }
            public class Button : Control { }
            public class Form : Control { }
            public class ProgressBar : Control { public int Value { get; set; } }
            public class NumericUpDown : Control { public decimal Value { get; set; } }
            public class ToolStripItem { public virtual string Text { get; set; } = ""; }
            public class ToolStripLabel : ToolStripItem { }
            public class ToolStripControlHost : ToolStripItem { public override string Text { get; set; } = ""; }
            public class ToolStripTextBox : ToolStripControlHost { }
        }

        namespace System.Web.UI.WebControls
        {
            public class HiddenField { public virtual string Value { get; set; } = ""; }
            public class ListItem { public string Text { get; set; } = ""; public string Value { get; set; } = ""; }
            public class ServerValidateEventArgs { public string Value { get; } = ""; }
        }

        namespace System.Web.UI.HtmlControls
        {
            public class HtmlInputControl { public virtual string Value { get; set; } = ""; }
            public class HtmlInputHidden : HtmlInputControl { }
            public class HtmlInputFile : HtmlInputControl { public override string Value { get; set; } = ""; }
            public class HtmlInputButton : HtmlInputControl { }
            public class HtmlInputSubmit : HtmlInputButton { }
            public class HtmlInputImage : HtmlInputControl { }
            public class HtmlInputCheckBox : HtmlInputControl { }
        }

        namespace System.Windows.Controls.Primitives
        {
            public class Selector { public object SelectedValue { get; set; } }
            public class RangeBase { public double Value { get; set; } }
            public class ScrollBar : RangeBase { }
        }

        namespace System.Windows.Controls
        {
            public class TextBlock { public string Text { get; set; } = ""; }
            public class ComboBox : Primitives.Selector { }
            public class Slider : Primitives.RangeBase { }
            public class ProgressBar : Primitives.RangeBase { }
            public class DatePicker { public string Text { get; set; } = ""; }
        }

        namespace App
        {
            using System.Windows.Forms;

            public class MainForm : Form
            {
                private readonly TextBox commandBox = new();
                private readonly Label label1 = new();
                private readonly Button button1 = new();
                private readonly ProgressBar progressBar1 = new();
                private readonly NumericUpDown amount = new();

                public void Go()
                {
                    Process.Start(commandBox.Text);
                    Process.Start(label1.Text);
                    Process.Start(button1.Text);
                    Process.Start(Text);
                    Process.Start(progressBar1.Value.ToString());
                    Process.Start(amount.Value.ToString());
                    Process.Start((string)new System.Windows.Controls.ComboBox().SelectedValue);
                    Process.Start(new System.Windows.Controls.Slider().Value.ToString());
                    Process.Start(new System.Windows.Controls.TextBlock().Text);
                    Process.Start(new System.Windows.Controls.DatePicker().Text);
                    Process.Start(new System.Windows.Controls.ProgressBar().Value.ToString());
                    Process.Start(new System.Windows.Controls.Primitives.ScrollBar().Value.ToString());
                    Process.Start(ShownProgress(new System.Windows.Controls.ProgressBar()).ToString());
                    Process.Start(new ToolStripTextBox().Text);
                    Process.Start(new ToolStripLabel().Text);
                    Process.Start(new System.Web.UI.WebControls.HiddenField().Value);
                    Process.Start(new System.Web.UI.WebControls.ListItem().Text);
                    Process.Start(new System.Web.UI.WebControls.ServerValidateEventArgs().Value);
                    Process.Start(new System.Web.UI.HtmlControls.HtmlInputHidden().Value);
                    Process.Start(new System.Web.UI.HtmlControls.HtmlInputFile().Value);
                    Process.Start(new System.Web.UI.HtmlControls.HtmlInputSubmit().Value);
                    Process.Start(new System.Web.UI.HtmlControls.HtmlInputImage().Value);
                    Process.Start(new System.Web.UI.HtmlControls.HtmlInputCheckBox().Value);
                }

                private static double ShownProgress(System.Windows.Controls.ProgressBar bar) => bar.Value;
            }
        }
        """;

    [Fact]
    public void DataFlows_BoundControlReads_InputControlsAreSourcesAndDisplaysAreNot()
    {
        using var fixture = new TempTree("issue165");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), DesktopStubsProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var present = MissingControlReadSlices(result, ["commandBox.Text", "amount.Value"]);
        Assert.True(present.Count == 0,
            "input-taking control reads did not become sources:\n" + string.Join("\n", present));
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        var inputReads = new[] { "SelectedValue", "Slider().Value", "DatePicker().Text", "ToolStripTextBox().Text", "HiddenField().Value", "ListItem().Text", "ServerValidateEventArgs().Value", "HtmlInputHidden().Value", "HtmlInputFile().Value" };
        var missing = inputReads
            .Where(read => !result.Slices.Any(slice => slice.SourceCategory == "webforms" && nodes[slice.SourceId].Code?.Contains(read, StringComparison.Ordinal) == true))
            .ToList();
        Assert.True(missing.Count == 0,
            "input-taking control reads did not become sources:\n" + string.Join("\n", missing));

        var displayReads = new[] { "label1.Text", "button1.Text", "progressBar1.Value", "TextBlock().Text", "Controls.ProgressBar().Value", "ScrollBar().Value", "ShownProgress(", "ToolStripLabel().Text", "HtmlInputSubmit().Value", "HtmlInputImage().Value", "HtmlInputCheckBox().Value" };
        var unexpected = displayReads
            .Where(read => result.Slices.Any(slice => slice.SourceCategory == "webforms" && nodes[slice.SourceId].Code?.Contains(read, StringComparison.Ordinal) == true))
            .ToList();
        Assert.True(unexpected.Count == 0,
            "display-only control reads became webforms sources:\n" + string.Join("\n", unexpected));
    }

    private const string WpfCaptionProgram = """
        using System.Diagnostics;
        using System.Windows.Controls;

        namespace App;

        public class SearchBox { public string Text { get; set; } = ""; }

        public static class Program
        {
            private static readonly TextBlock txtCaption = new();
            private static readonly SearchBox txtSearch = new();

            public static void Main()
            {
                Process.Start(txtCaption.Text);
                Process.Start(txtSearch.Text);
            }
        }
        """;

    [Fact]
    public void DataFlows_WpfTextBlockFieldNamedLikeAControl_IsNotAWebFormsSource()
    {
        using var fixture = new TempTree("issue165");
        var lib = Path.Combine(fixture.Root, "lib");
        Directory.CreateDirectory(lib);
        EmitFixture.Emit(lib, "PresentationFramework", """namespace System.Windows.Controls { public class TextBlock { public string Text { get; set; } = ""; } }""", "TextBlock.cs");
        File.WriteAllText(Path.Combine(fixture.Root, "Program.cs"), WpfCaptionProgram);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        Assert.Equal(["txtSearch.Text"], result.Slices.Where(slice => slice.SourceCategory == "webforms").Select(slice => nodes[slice.SourceId].Code));
    }

    // The review's Visual Basic shape: a WithEvents member arrives as a property (the
    // compiler replaces the field), so the receiver-name fallback missed it although the
    // same control as a plain field was a source. Both reads are sources here.
    private const string VbProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Library</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <RootNamespace>VbControls</RootNamespace>
          </PropertyGroup>
        </Project>
        """;

    private const string VbSearchBox = """
        Public Class SearchBox
            Public Property Text As String
        End Class
        """;

    private const string VbMainForm = """
        Imports System.Diagnostics

        Public Class MainForm
            Friend WithEvents txtDesigner As SearchBox
            Friend txtField As SearchBox

            Public Sub Go()
                Process.Start(txtDesigner.Text)
                Process.Start(txtField.Text)
            End Sub
        End Class
        """;

    [Fact]
    public void DataFlows_VisualBasicWithEventsControlRead_IsASourceLikeTheField()
    {
        using var fixture = new TempTree("issue165");
        File.WriteAllText(Path.Combine(fixture.Root, "VbControls.vbproj"), VbProject);
        File.WriteAllText(Path.Combine(fixture.Root, "SearchBox.vb"), VbSearchBox);
        File.WriteAllText(Path.Combine(fixture.Root, "MainForm.vb"), VbMainForm);

        var result = DataFlowAnalyzer.Analyze(fixture.Root);

        var missing = MissingControlReadSlices(result, ["txtDesigner.Text", "txtField.Text"]);
        Assert.True(missing.Count == 0,
            "the WithEvents and field control reads did not both become sources:\n" + string.Join("\n", missing));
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
}
