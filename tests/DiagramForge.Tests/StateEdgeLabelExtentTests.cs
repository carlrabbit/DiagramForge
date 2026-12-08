using System.Globalization;
using System.Text.RegularExpressions;
using DiagramForge.Abstractions;
using DiagramForge.Models;

namespace DiagramForge.Tests;

public class StateEdgeLabelExtentTests
{
    private const string LongLabel = "Kein aktiver Updatelauf und Konsistenzprüfung";

    private static readonly string StateSource = """
        stateDiagram-v2
          Geladen --> Wird_entladen: Kein aktiver Updatelauf und Konsistenzprüfung
          Wird_entladen --> Entladen: Erfolgreich entladen
          Entladen --> Wird_geladen: Laden
          Wird_geladen --> Geladen: Erfolgreich geladen
        """;

    [Fact]
    public void Render_StateLongEdgeLabel_LiesInsideViewBox()
    {
        var theme = new Theme();
        string svg = new DiagramRenderer().Render(StateSource, theme);

        var viewBox = Regex.Match(svg, @"viewBox=""0 0 ([\d.]+) ([\d.]+)""");
        Assert.True(viewBox.Success);
        double canvasWidth = double.Parse(viewBox.Groups[1].Value, CultureInfo.InvariantCulture);

        var translate = Regex.Match(svg, @"<g data-label-extent=""shift"" transform=""translate\(([-\d.]+),([-\d.]+)\)"">");
        double originX = translate.Success
            ? double.Parse(translate.Groups[1].Value, CultureInfo.InvariantCulture)
            : 0;

        var label = Regex.Match(svg, $@"<text x=""([-\d.]+)"" y=""([-\d.]+)""[^>]*>{Regex.Escape(LongLabel)}</text>");
        Assert.True(label.Success);
        double labelX = double.Parse(label.Groups[1].Value, CultureInfo.InvariantCulture) + originX;

        double fontSize = theme.FontSize * 0.85;
        double estimatedWidth = LongLabel.Length * fontSize * 0.6;
        Assert.True(labelX - estimatedWidth / 2 >= 0, "Label extends past the left edge of the canvas.");
        Assert.True(labelX + estimatedWidth / 2 <= canvasWidth, "Label extends past the right edge of the canvas.");
    }

    [Fact]
    public void Render_StateTransitionsCrossingIntermediateStates_UseOuterCorridorLanes()
    {
        string svg = new DiagramRenderer().Render(StateSource, new Theme());

        // Three transitions in this fixture have a straight path blocked by an intervening state, so each is
        // routed as source side -> outer lane -> target side (an orthogonal path of exactly three segments).
        var corridorPaths = Regex.Matches(svg, @"<path d=""M [\d.]+,[\d.]+ L [\d.]+,[\d.]+ L [\d.]+,[\d.]+ L [\d.]+,[\d.]+""");
        Assert.Equal(3, corridorPaths.Count);
    }

    [Fact]
    public void Render_DiagramWithoutOverflowingLabels_KeepsCanvasUnchanged()
    {
        string svg = new DiagramRenderer().Render("flowchart LR\n  A --> B");

        Assert.DoesNotContain("data-label-extent", svg);
    }
}
