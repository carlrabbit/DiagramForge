using System.Globalization;
using DiagramForge.Layout;
using DiagramForge.Models;
using DiagramForge.Parsers.Mermaid;

namespace DiagramForge.Tests.Layout;

public class SequenceFragmentLayoutTests
{
    [Theory]
    [InlineData("loop", 13)]
    [InlineData("alt", 14)]
    [InlineData("par", 14)]
    [InlineData("critical", 24)]
    [InlineData("break", 24)]
    public void Layout_FragmentHeaderPrecedesFirstMessageLabel(string keyword, double fontSize)
    {
        var diagram = new MermaidParser().Parse($"""
            sequenceDiagram
                A->>B: Before
                {keyword} Process items
                    A->>B: First message
                    B-->>A: Result
                end
                A->>B: After
            """);
        var theme = Theme.Default;
        theme.FontSize = fontSize;
        new DefaultLayoutEngine().Layout(diagram, theme);

        var group = Assert.Single(diagram.Groups);
        var edges = diagram.Edges.ToArray();
        Assert.True(HeaderBottom(group, theme) < MessageLabelTop(edges[1], theme));
        Assert.True(group.Y > MessageY(edges[0]));
        Assert.True(group.Y + group.Height > MessageY(edges[2]));
        Assert.True(group.Y + group.Height < MessageY(edges[3]));
        Assert.True(Math.Abs(MessageY(edges[2]) - MessageY(edges[1]) - diagram.LayoutHints.VerticalSpacing) < 0.001);
        Assert.True(CanvasHeight(diagram) > MessageY(edges[3]));
    }

    [Fact]
    public void Layout_NestedFragmentsStartingTogether_ReserveSeparateHeaders()
    {
        var diagram = new MermaidParser().Parse("""
            sequenceDiagram
                loop Outer
                    alt Inner
                        A->>B: First
                        B-->>A: Result
                    end
                    A->>B: Outer message
                end
                A->>B: After
            """);
        var theme = Theme.Default;
        new DefaultLayoutEngine().Layout(diagram, theme);

        var outer = Assert.Single(diagram.Groups.Where(g => g.Label.Text == "Outer"));
        var inner = Assert.Single(diagram.Groups.Where(g => g.Label.Text == "Inner"));
        var edges = diagram.Edges.ToArray();

        Assert.True(HeaderBottom(outer, theme) < inner.Y);
        Assert.True(HeaderBottom(inner, theme) < MessageLabelTop(edges[0], theme));
        Assert.True(inner.Y + inner.Height < outer.Y + outer.Height);
        Assert.True(outer.Y + outer.Height < MessageLabelTop(edges[3], theme));
    }

    [Fact]
    public void Layout_FragmentWithNoteAndSelfMessage_EnclosesBoth()
    {
        var diagram = new MermaidParser().Parse("""
            sequenceDiagram
                loop Work
                    Note over A: Prepare
                    A->>A: Calculate
                end
                A->>B: Done
            """);
        var theme = Theme.Default;
        new DefaultLayoutEngine().Layout(diagram, theme);

        var fragment = Assert.Single(diagram.Groups.Where(g => g.Label.Text == "Work"));
        var note = Assert.Single(diagram.Groups.Where(g => g.Label.Text == "Prepare"));
        var edges = diagram.Edges.ToArray();

        Assert.True(HeaderBottom(fragment, theme) < note.Y);
        Assert.True(fragment.Y + fragment.Height >= note.Y + note.Height);
        Assert.True(fragment.Y + fragment.Height > MessageY(edges[0]) + diagram.LayoutHints.VerticalSpacing);
        Assert.True(fragment.Y + fragment.Height < MessageLabelTop(edges[1], theme));
    }

    private static double HeaderBottom(Group group, Theme theme) =>
        group.Y + theme.FontSize * 0.80 + 10;

    private static double MessageY(Edge edge) =>
        Convert.ToDouble(edge.Metadata["sequence:messageY"], CultureInfo.InvariantCulture);

    private static double MessageLabelTop(Edge edge, Theme theme) =>
        MessageY(edge) - 4 - theme.FontSize * 0.85;

    private static double CanvasHeight(Diagram diagram) =>
        Convert.ToDouble(diagram.Metadata["sequence:canvasHeight"], CultureInfo.InvariantCulture);
}
