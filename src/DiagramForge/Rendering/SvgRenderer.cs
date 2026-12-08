using System.Text;
using DiagramForge.Abstractions;
using DiagramForge.Models;

namespace DiagramForge.Rendering;

/// <summary>
/// Renders a laid-out <see cref="Diagram"/> to a self-contained SVG string.
/// </summary>
/// <remarks>
/// The renderer produces clean, modern SVG with rounded corners, theme-driven colours,
/// and smooth edge paths. No external libraries or browser runtime is required.
/// </remarks>
public sealed class SvgRenderer : ISvgRenderer
{
    /// <inheritdoc/>
    public string Render(Diagram diagram, Theme theme)
    {
        ArgumentNullException.ThrowIfNull(diagram);
        ArgumentNullException.ThrowIfNull(theme);

        double width = ComputeWidth(diagram, theme);
        double height = ComputeHeight(diagram, theme);

        // Edge labels are placed from routed geometry before serialization: labels that would sit on
        // a node or another label move to the nearest free slot, and the canvas then contains the
        // final painted label boxes so nothing is clipped.
        // Scoped to state diagrams: other kinds keep their existing geometry and canvas sizing.
        var routePlan = new SvgStructureWriter.EdgeLabelPlacement();
        var (labelPlacement, labelBoxes) = IsStateDiagram(diagram)
            ? PlanAndPlaceStateLabels(diagram, theme, routePlan)
            : (routePlan, new List<SvgStructureWriter.EdgeLabelBox>());
        var (canvasWidth, canvasHeight, originX, originY) =
            ExpandCanvasForLabels(width, height, labelBoxes, theme.DiagramPadding);
        width = canvasWidth;
        height = canvasHeight;

        var sb = new StringBuilder();

        // SVG root — use F() for all numeric attributes to guarantee invariant-culture output
        sb.AppendLine($"""<svg xmlns="http://www.w3.org/2000/svg" width="{SvgRenderSupport.F(width)}" height="{SvgRenderSupport.F(height)}" viewBox="0 0 {SvgRenderSupport.F(width)} {SvgRenderSupport.F(height)}">""");

        // Definitions (arrow markers, etc.)
        SvgRenderSupport.AppendDefs(sb, theme);

        // Background
        if (!theme.TransparentBackground)
        {
            sb.AppendLine($"""  <rect width="{SvgRenderSupport.F(width)}" height="{SvgRenderSupport.F(height)}" fill="{SvgRenderSupport.Escape(theme.BackgroundColor)}" rx="{SvgRenderSupport.F(theme.BorderRadius)}" ry="{SvgRenderSupport.F(theme.BorderRadius)}"/>""");
        }

        // Title — diagram-type layouts may override font size / position via metadata.
        // Prefer the namespaced "diagram:titleFontSize" / "diagram:titleY" keys; fall back
        // to the legacy un-namespaced keys for backward compatibility.
        double renderedTitleFontSize = 0;
        double renderedTitleY = 0;
        if (!string.IsNullOrWhiteSpace(diagram.Title))
        {
            double titleFontSize;
            if (diagram.Metadata.TryGetValue("diagram:titleFontSize", out var tfsObj) ||
                diagram.Metadata.TryGetValue("titleFontSize", out tfsObj))
                titleFontSize = Convert.ToDouble(tfsObj, System.Globalization.CultureInfo.InvariantCulture);
            else
                titleFontSize = theme.TitleFontSize;

            double titleY;
            if (diagram.Metadata.TryGetValue("diagram:titleY", out var tyObj) ||
                diagram.Metadata.TryGetValue("titleY", out tyObj))
                titleY = Convert.ToDouble(tyObj, System.Globalization.CultureInfo.InvariantCulture);
            else
                titleY = theme.DiagramPadding - 4;
            sb.AppendLine($"""  <text x="{SvgRenderSupport.F(width / 2)}" y="{SvgRenderSupport.F(titleY)}" text-anchor="middle" font-family="{SvgRenderSupport.Escape(theme.FontFamily)}" font-size="{SvgRenderSupport.F(titleFontSize)}" font-weight="bold" fill="{SvgRenderSupport.Escape(theme.TitleTextColor)}">{SvgRenderSupport.Escape(diagram.Title)}</text>""");
            renderedTitleFontSize = titleFontSize;
            renderedTitleY = titleY;
        }

        // Subtitle — rendered below the title in a smaller, muted font.
        if (!string.IsNullOrWhiteSpace(diagram.Subtitle))
        {
            double subtitleFontSize = theme.FontSize;
            double subtitleY = !string.IsNullOrWhiteSpace(diagram.Title)
                ? renderedTitleY + renderedTitleFontSize + 4
                : theme.DiagramPadding - 4;
            sb.AppendLine($"""  <text x="{SvgRenderSupport.F(width / 2)}" y="{SvgRenderSupport.F(subtitleY)}" text-anchor="middle" font-family="{SvgRenderSupport.Escape(theme.FontFamily)}" font-size="{SvgRenderSupport.F(subtitleFontSize)}" fill="{SvgRenderSupport.Escape(theme.SubtleTextColor)}">{SvgRenderSupport.Escape(diagram.Subtitle)}</text>""");
        }

        // Body geometry is shifted when labels extend above or left of the node origin.
        // The title and subtitle stay in canvas coordinates above the shifted body.
        bool translateBody = originX != 0 || originY != 0;
        if (translateBody)
            sb.AppendLine($"""  <g data-label-extent="shift" transform="translate({SvgRenderSupport.F(originX)},{SvgRenderSupport.F(originY)})">""");

        // Groups (render behind nodes). Parents render first so nested child groups
        // sit on top of the parent fill instead of being washed out by it.
        var parentMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var groupsById = new Dictionary<string, Group>(StringComparer.Ordinal);
        foreach (var group in diagram.Groups)
        {
            if (!groupsById.TryAdd(group.Id, group))
                throw new InvalidOperationException(
                    $"Duplicate group id '{group.Id}' in diagram. Group IDs must be unique.");
            foreach (var childGroupId in group.ChildGroupIds)
            {
                if (!parentMap.TryGetValue(childGroupId, out var parents))
                {
                    parents = [];
                    parentMap[childGroupId] = parents;
                }

                parents.Add(group.Id);
            }
        }

        var depthCache = new Dictionary<string, int>(StringComparer.Ordinal);
        int GetGroupDepth(Group group, HashSet<string>? visiting = null)
        {
            if (depthCache.TryGetValue(group.Id, out var cachedDepth))
                return cachedDepth;

            visiting ??= new HashSet<string>(StringComparer.Ordinal);

            // Cycle detection: if already on the call stack, break the cycle by
            // treating this group as top-level to avoid infinite recursion.
            if (!visiting.Add(group.Id))
                return depthCache[group.Id] = 0;

            if (!parentMap.TryGetValue(group.Id, out var parentIds) || parentIds.Count == 0)
            {
                visiting.Remove(group.Id);
                return depthCache[group.Id] = 0;
            }

            var depth = 1 + parentIds
                .Where(groupsById.ContainsKey)
                .Select(parentId => groupsById[parentId])
                .Max(g => GetGroupDepth(g, visiting));

            visiting.Remove(group.Id);
            depthCache[group.Id] = depth;
            return depth;
        }

        int groupIndex = 0;
        foreach (var group in diagram.Groups.OrderBy(g => GetGroupDepth(g)).ThenBy(g => g.Id, StringComparer.Ordinal))
            SvgStructureWriter.AppendGroup(sb, group, theme, groupIndex++);

        // Sequence-diagram lifelines: dashed vertical lines below each participant box.
        if (diagram.Metadata.ContainsKey("sequence:canvasHeight"))
            SvgStructureWriter.AppendLifelines(sb, diagram, theme, height);

        // Sequence-diagram activation bars: narrow rectangles drawn on lifelines.
        // Rendered after lifelines so they appear on top of the dashed strokes.
        if (diagram.Metadata.ContainsKey("sequence:canvasHeight"))
            SvgStructureWriter.AppendActivationBars(sb, diagram, theme);

        // Sequence-diagram notes: styled annotation boxes positioned at their sequence Y.
        // Rendered after lifelines so the note fill sits on top of the dashed strokes.
        if (diagram.Metadata.ContainsKey("sequence:canvasHeight"))
            SvgStructureWriter.AppendSequenceNotes(sb, diagram, theme);

        // XY chart axes, grid lines, and line series.
        if (diagram.Metadata.ContainsKey("xychart:chartX"))
            SvgStructureWriter.AppendXyChartAxes(sb, diagram, theme);

        // Snake timeline: sinusoidal connector path drawn behind nodes.
        if (diagram.Metadata.ContainsKey("snake:pathData"))
            SvgStructureWriter.AppendSnakePath(sb, diagram, theme);

        // Edges: base pass renders normal connectors and any under-node endpoint segments
        // needed by diagram-specific overlay connectors.
        foreach (var edge in diagram.Edges)
        {
            // Wireframe containment edges are layout-only; they must not produce visible SVG.
            if (edge.Metadata.TryGetValue("wireframe:containment", out var isWireframeContainment) && isWireframeContainment is true)
                continue;

            if (!diagram.Nodes.TryGetValue(edge.SourceId, out var source)
                || !diagram.Nodes.TryGetValue(edge.TargetId, out var target))
                continue;

            SvgStructureWriter.AppendEdge(sb, edge, source, target, theme, diagram.LayoutHints,
                SvgStructureWriter.EdgeRenderPass.Underlay, labelPlacement);
        }

        // Sequence-diagram autonumber badges: numbered circles rendered over arrows but under nodes.
        if (diagram.Metadata.ContainsKey("sequence:autonumber"))
            SvgStructureWriter.AppendSequenceAutonumberBadges(sb, diagram, theme);

        // Nodes (pass index for palette cycling)
        int nodeIndex = 0;
        foreach (var node in diagram.Nodes.Values)
            SvgNodeWriter.AppendNode(sb, node, theme, nodeIndex++);

        // Diagram-specific overlay edges (for example target connectors that must stay visible
        // while crossing over concentric rings but tuck under their endpoints) render after nodes.
        foreach (var edge in diagram.Edges)
        {
            // Wireframe containment edges are layout-only; they must not produce visible SVG.
            if (edge.Metadata.TryGetValue("wireframe:containment", out var isWireframeContainmentOverlay) && isWireframeContainmentOverlay is true)
                continue;

            if (!diagram.Nodes.TryGetValue(edge.SourceId, out var source)
                || !diagram.Nodes.TryGetValue(edge.TargetId, out var target))
                continue;

            SvgStructureWriter.AppendEdge(sb, edge, source, target, theme, diagram.LayoutHints,
                SvgStructureWriter.EdgeRenderPass.Overlay, labelPlacement);
        }

        if (translateBody)
            sb.AppendLine("  </g>");

        sb.AppendLine("</svg>");
        return sb.ToString();
    }

    /// <summary>Candidate slots searched in order (nearest first) when a label collides.</summary>
    private const int LabelSearchVerticalSteps = 6;
    private const int LabelSearchHorizontalSteps = 3;

    /// <summary>
    /// Measures every edge label from its routed position, then moves each label that would overlap a
    /// node or an earlier-placed label to the nearest free slot inside a bounded grid. Labels with no
    /// free slot keep their routed position. Returns the anchors for the render passes and the final
    /// painted label boxes used for canvas sizing.
    /// </summary>
    private static (SvgStructureWriter.EdgeLabelPlacement Placement, List<SvgStructureWriter.EdgeLabelBox> Boxes) PlanAndPlaceStateLabels(
        Diagram diagram, Theme theme, SvgStructureWriter.EdgeLabelPlacement plan)
    {
        PlanCorridorRoutes(diagram, plan, theme.DiagramPadding);
        return PlaceEdgeLabels(diagram, theme, plan);
    }

    private static (SvgStructureWriter.EdgeLabelPlacement Placement, List<SvgStructureWriter.EdgeLabelBox> Boxes) PlaceEdgeLabels(
        Diagram diagram, Theme theme, SvgStructureWriter.EdgeLabelPlacement placement)
    {
        var finalBoxes = new List<SvgStructureWriter.EdgeLabelBox>();
        if (diagram.Edges.Count == 0)
            return (placement, finalBoxes);

        // Dry-run both passes without emitting markup; overlay passes may repeat an underlay label.
        // Anchors are still empty here, so the dry run measures routed (default) positions.
        var scratch = new StringBuilder();
        var measuredPlacement = placement;
        foreach (var renderPass in new[] { SvgStructureWriter.EdgeRenderPass.Underlay, SvgStructureWriter.EdgeRenderPass.Overlay })
        {
            foreach (var edge in diagram.Edges)
            {
                if (edge.Metadata.TryGetValue("wireframe:containment", out var isContainment) && isContainment is true)
                    continue;
                if (!diagram.Nodes.TryGetValue(edge.SourceId, out var source)
                    || !diagram.Nodes.TryGetValue(edge.TargetId, out var target))
                    continue;

                SvgStructureWriter.AppendEdge(scratch, edge, source, target, theme, diagram.LayoutHints, renderPass, measuredPlacement);
                scratch.Clear();
            }
        }

        // Obstacles: node boxes, each corridor lane, and each direct state transition's own connector
        // strip (so a label never sits on the line it names). Placed labels join the list as they are fixed.
        var occupied = diagram.Nodes.Values
            .Select(node => new SvgStructureWriter.EdgeLabelBox(node.X, node.Y, node.X + node.Width, node.Y + node.Height))
            .ToList();
        foreach (var corridor in placement.Corridors.Values)
            occupied.Add(new SvgStructureWriter.EdgeLabelBox(corridor.X - 1, corridor.Top, corridor.X + 1, corridor.Bottom));

        var connectorStrips = new Dictionary<Edge, (SvgStructureWriter.EdgeLabelBox Box, bool Vertical)>(ReferenceEqualityComparer.Instance);
        foreach (var edge in diagram.Edges)
        {
            if (placement.Corridors.ContainsKey(edge) || !IsCorridorCandidate(edge))
                continue;
            if (!diagram.Nodes.TryGetValue(edge.SourceId, out var source)
                || !diagram.Nodes.TryGetValue(edge.TargetId, out var target))
                continue;

            var strip = ConnectorStrip(source, target);
            if (strip is not null)
            {
                connectorStrips[edge] = strip.Value;
                occupied.Add(strip.Value.Box);
            }
        }

        var seen = new HashSet<Edge>(ReferenceEqualityComparer.Instance);
        var unresolved = new List<string>();
        double fontSize = theme.FontSize * 0.85;
        foreach (var measurement in measuredPlacement.Measured)
        {
            if (!seen.Add(measurement.Edge))
                continue;

            var box = measurement.Box;
            if (Overlapping(box, occupied))
            {
                bool moved = false;
                double width = box.Right - box.Left;
                foreach (var (dx, dy) in LabelCandidates(measurement, width, connectorStrips, fontSize))
                {
                    var candidate = SvgStructureWriter.EdgeLabelBox.Around(
                        measurement.X + dx, measurement.Y + dy, width, fontSize);
                    if (Overlapping(candidate, occupied))
                        continue;

                    placement.Anchors[measurement.Edge] = (measurement.X + dx, measurement.Y + dy);
                    box = candidate;
                    moved = true;
                    break;
                }

                if (!moved)
                    unresolved.Add(DescribeUnresolvedLabel(measurement.Edge));
            }

            occupied.Add(box);
            finalBoxes.Add(box);
        }

        // Forwarded once per render by DiagramRenderer; the overlay pass never repeats an edge here.
        if (unresolved.Count > 0)
            diagram.Metadata[UnresolvedStateLabelsMetadataKey] = unresolved;

        // Corridor lanes are painted geometry too: a zero-width box at each lane keeps the canvas
        // extended past the lane (with padding) and spans the lane's vertical run.
        foreach (var corridor in placement.Corridors.Values)
            finalBoxes.Add(new SvgStructureWriter.EdgeLabelBox(corridor.X, corridor.Top, corridor.X, corridor.Bottom));

        return (placement, finalBoxes);
    }

    /// <summary>Distance between adjacent corridor lanes, so parallel or reverse transitions stay separate.</summary>
    private const double CorridorLaneSpacing = 14;

    /// <summary>Gap kept between a label and the connector segment it sits beside.</summary>
    private const double LabelSegmentGap = 6;

    /// <summary>Diagram metadata key holding warning messages for state labels with no collision-free slot.</summary>
    internal const string UnresolvedStateLabelsMetadataKey = "state:unresolvedLabelWarnings";

    private static string DescribeUnresolvedLabel(Edge edge) =>
        $"Warning: State transition '{edge.SourceId} --> {edge.TargetId}'" +
        (edge.Label is null ? string.Empty : $" label '{edge.Label.Text}'") +
        " overlaps another element; no collision-free position was found within the bounded search.";

    /// <summary>
    /// The state-diagram label and corridor pass runs only for state diagrams, so other diagram kinds keep
    /// their existing geometry and canvas sizing byte for byte.
    /// </summary>
    private static bool IsStateDiagram(Diagram diagram) =>
        diagram.Edges.Any(IsCorridorCandidate);

    private static bool IsCorridorCandidate(Edge edge) =>
        edge.Metadata.TryGetValue(Parsers.Mermaid.MermaidStateParser.StateCorridorMetadataKey, out var marked) && marked is true;

    /// <summary>
    /// The thin box covering a direct connector between two nodes' facing sides, with its orientation.
    /// Null when the nodes touch or overlap, leaving no gap for a connector.
    /// </summary>
    private static (SvgStructureWriter.EdgeLabelBox Box, bool Vertical)? ConnectorStrip(Node source, Node target)
    {
        double sourceCenterX = source.X + source.Width / 2;
        double sourceCenterY = source.Y + source.Height / 2;
        double targetCenterX = target.X + target.Width / 2;
        double targetCenterY = target.Y + target.Height / 2;
        double dx = targetCenterX - sourceCenterX;
        double dy = targetCenterY - sourceCenterY;

        if (Math.Abs(dy) >= Math.Abs(dx))
        {
            double gapTop = dy >= 0 ? source.Y + source.Height : target.Y + target.Height;
            double gapBottom = dy >= 0 ? target.Y : source.Y;
            if (gapBottom <= gapTop)
                return null;

            double x = (sourceCenterX + targetCenterX) / 2;
            return (new SvgStructureWriter.EdgeLabelBox(x - 1, gapTop, x + 1, gapBottom), true);
        }
        else
        {
            double gapLeft = dx >= 0 ? source.X + source.Width : target.X + target.Width;
            double gapRight = dx >= 0 ? target.X : source.X;
            if (gapRight <= gapLeft)
                return null;

            double y = (sourceCenterY + targetCenterY) / 2;
            return (new SvgStructureWriter.EdgeLabelBox(gapLeft, y - 1, gapRight, y + 1), false);
        }
    }

    /// <summary>
    /// Label offsets to try in order. A label on a vertical connector first moves beside its segment (right,
    /// then left), which is the readable placement for an adjacent transition; then the bounded grid follows.
    /// </summary>
    private static IEnumerable<(double Dx, double Dy)> LabelCandidates(
        SvgStructureWriter.EdgeLabelMeasurement measurement,
        double width,
        Dictionary<Edge, (SvgStructureWriter.EdgeLabelBox Box, bool Vertical)> strips,
        double fontSize)
    {
        if (strips.TryGetValue(measurement.Edge, out var strip) && strip.Vertical)
        {
            double stripX = (strip.Box.Left + strip.Box.Right) / 2;
            yield return (stripX + LabelSegmentGap + width / 2 - measurement.X, 0);
            yield return (stripX - LabelSegmentGap - width / 2 - measurement.X, 0);
        }

        foreach (var offset in CandidateOffsets(fontSize))
            yield return offset;
    }

    /// <summary>
    /// Assigns an outer lane to each state transition whose straight centre-to-centre path crosses an
    /// intervening node. Lanes sit to the right of every node, one per blocked transition, in edge order.
    /// Only transitions marked by the state parser are considered; other diagram kinds keep their routing.
    /// </summary>
    private static void PlanCorridorRoutes(Diagram diagram, SvgStructureWriter.EdgeLabelPlacement plan, double padding)
    {
        if (diagram.Nodes.Count == 0)
            return;

        double laneBase = diagram.Nodes.Values.Max(n => n.X + n.Width) + padding;
        int lane = 0;
        foreach (var edge in diagram.Edges)
        {
            if (!edge.Metadata.TryGetValue(Parsers.Mermaid.MermaidStateParser.StateCorridorMetadataKey, out var marked) || marked is not true)
                continue;
            if (!diagram.Nodes.TryGetValue(edge.SourceId, out var source)
                || !diagram.Nodes.TryGetValue(edge.TargetId, out var target)
                || ReferenceEquals(source, target))
                continue;

            if (!SegmentCrossesOtherNode(diagram, source, target))
                continue;

            double laneX = laneBase + lane * CorridorLaneSpacing;
            double sourceCenterY = source.Y + source.Height / 2;
            double targetCenterY = target.Y + target.Height / 2;
            plan.Corridors[edge] = (laneX, Math.Min(sourceCenterY, targetCenterY), Math.Max(sourceCenterY, targetCenterY));
            lane++;
        }
    }

    /// <summary>True when the straight segment between two node centres passes strictly inside another node.</summary>
    private static bool SegmentCrossesOtherNode(Diagram diagram, Node source, Node target)
    {
        double x1 = source.X + source.Width / 2;
        double y1 = source.Y + source.Height / 2;
        double x2 = target.X + target.Width / 2;
        double y2 = target.Y + target.Height / 2;
        const int samples = 64;
        const double inset = 2;

        foreach (var other in diagram.Nodes.Values)
        {
            if (ReferenceEquals(other, source) || ReferenceEquals(other, target))
                continue;

            double left = other.X + inset;
            double right = other.X + other.Width - inset;
            double top = other.Y + inset;
            double bottom = other.Y + other.Height - inset;
            for (int i = 1; i < samples; i++)
            {
                double t = i / (double)samples;
                double x = x1 + (x2 - x1) * t;
                double y = y1 + (y2 - y1) * t;
                if (x > left && x < right && y > top && y < bottom)
                    return true;
            }
        }

        return false;
    }

    private static bool Overlapping(SvgStructureWriter.EdgeLabelBox box, List<SvgStructureWriter.EdgeLabelBox> others)
    {
        foreach (var other in others)
        {
            if (box.Overlaps(other))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Bounded, deterministic slot offsets: vertical moves cost one unit per step and horizontal moves
    /// cost half a unit, so a label prefers to slide along its edge before moving sideways.
    /// </summary>
    private static IEnumerable<(double Dx, double Dy)> CandidateOffsets(double fontSize)
    {
        double stepY = fontSize * 1.25;
        double stepX = fontSize * 2;
        var offsets = new List<(double Dx, double Dy, double Cost)>();
        for (int v = -LabelSearchVerticalSteps; v <= LabelSearchVerticalSteps; v++)
        {
            for (int h = -LabelSearchHorizontalSteps; h <= LabelSearchHorizontalSteps; h++)
            {
                if (v == 0 && h == 0)
                    continue;
                offsets.Add((h * stepX, v * stepY, Math.Abs(v) + Math.Abs(h) * 0.5));
            }
        }

        return offsets
            .OrderBy(o => o.Cost)
            .ThenBy(o => o.Dy)
            .ThenBy(o => o.Dx)
            .Select(o => (o.Dx, o.Dy));
    }

    /// <summary>
    /// Grows the canvas so every label box lies inside it with <paramref name="padding"/> margin.
    /// Labels left of or above the origin shift the body by a positive origin offset.
    /// Canvases whose labels already fit are returned unchanged.
    /// </summary>
    private static (double Width, double Height, double OriginX, double OriginY) ExpandCanvasForLabels(
        double width, double height, IReadOnlyList<SvgStructureWriter.EdgeLabelBox> boxes, double padding)
    {
        if (boxes.Count == 0)
            return (width, height, 0, 0);

        double minX = boxes.Min(b => b.Left);
        double maxX = boxes.Max(b => b.Right);
        double minY = boxes.Min(b => b.Top);
        double maxY = boxes.Max(b => b.Bottom);

        double originX = minX < 0 ? padding - minX : 0;
        double originY = minY < 0 ? padding - minY : 0;

        double newWidth = width + originX;
        if (maxX + originX > newWidth)
            newWidth = maxX + originX + padding;

        double newHeight = height + originY;
        if (maxY + originY > newHeight)
            newHeight = maxY + originY + padding;

        return (newWidth, newHeight, originX, originY);
    }

    // ── Dimension helpers ─────────────────────────────────────────────────────

    private static double ComputeWidth(Diagram diagram, Theme theme)
    {
        if (diagram.Nodes.Count == 0)
            return 200;

        if (diagram.Metadata.TryGetValue("xychart:canvasWidth", out var xcW))
            return Convert.ToDouble(xcW, System.Globalization.CultureInfo.InvariantCulture);

        if (diagram.Metadata.TryGetValue("snake:canvasWidth", out var snakeW))
            return Convert.ToDouble(snakeW, System.Globalization.CultureInfo.InvariantCulture);

        // Sequence diagrams store an explicit canvas width when self-message loopback
        // arcs would extend beyond the rightmost participant's right edge.
        if (diagram.Metadata.TryGetValue("sequence:canvasWidth", out var seqW))
            return Convert.ToDouble(seqW, System.Globalization.CultureInfo.InvariantCulture);

        double maxX = diagram.Nodes.Values.Max(n => n.X + n.Width);
        // Group rects extend beyond their member nodes by their own padding;
        // without this, the group's right edge is clipped at the canvas boundary.
        if (diagram.Groups.Count > 0)
            maxX = Math.Max(maxX, diagram.Groups.Max(g => g.X + g.Width));
        if (TryGetCycleArcBounds(diagram, out var cycleMinX, out var cycleMaxX, out _, out _))
            maxX = Math.Max(maxX, cycleMaxX);
        return maxX + theme.DiagramPadding;
    }

    private static double ComputeHeight(Diagram diagram, Theme theme)
    {
        if (diagram.Nodes.Count == 0)
            return 100;

        // Sequence diagrams extend below the participant nodes with per-message rows;
        // the layout engine stores the required height so node extents don't clip messages.
        if (diagram.Metadata.TryGetValue("sequence:canvasHeight", out var seqH))
            return Convert.ToDouble(seqH, System.Globalization.CultureInfo.InvariantCulture);

        if (diagram.Metadata.TryGetValue("xychart:canvasHeight", out var xcH))
            return Convert.ToDouble(xcH, System.Globalization.CultureInfo.InvariantCulture);

        if (diagram.Metadata.TryGetValue("snake:canvasHeight", out var snakeH))
            return Convert.ToDouble(snakeH, System.Globalization.CultureInfo.InvariantCulture);

        double maxY = diagram.Nodes.Values.Max(n => n.Y + n.Height);
        if (diagram.Groups.Count > 0)
            maxY = Math.Max(maxY, diagram.Groups.Max(g => g.Y + g.Height));
        if (TryGetCycleArcBounds(diagram, out _, out _, out _, out var cycleMaxY))
            maxY = Math.Max(maxY, cycleMaxY);
        double titleOffset = !string.IsNullOrWhiteSpace(diagram.Title) ? theme.TitleFontSize + 8 : 0;
        double subtitleOffset = !string.IsNullOrWhiteSpace(diagram.Subtitle) ? theme.FontSize + 4 : 0;
        return maxY + theme.DiagramPadding + titleOffset + subtitleOffset;
    }

    private static bool TryGetCycleArcBounds(Diagram diagram, out double minX, out double maxX, out double minY, out double maxY)
    {
        minX = double.PositiveInfinity;
        maxX = double.NegativeInfinity;
        minY = double.PositiveInfinity;
        maxY = double.NegativeInfinity;

        bool found = false;

        foreach (var edge in diagram.Edges)
        {
            if (!TryGetCycleArcBounds(edge, diagram, out var edgeMinX, out var edgeMaxX, out var edgeMinY, out var edgeMaxY))
                continue;

            found = true;
            minX = Math.Min(minX, edgeMinX);
            maxX = Math.Max(maxX, edgeMaxX);
            minY = Math.Min(minY, edgeMinY);
            maxY = Math.Max(maxY, edgeMaxY);
        }

        return found;
    }

    private static bool TryGetCycleArcBounds(Edge edge, Diagram diagram, out double minX, out double maxX, out double minY, out double maxY)
    {
        minX = maxX = minY = maxY = 0;

        if (!edge.Metadata.TryGetValue("conceptual:cycleArc", out var isCycleArc) || isCycleArc is not true)
            return false;

        if (!diagram.Nodes.TryGetValue(edge.SourceId, out var source)
            || !diagram.Nodes.TryGetValue(edge.TargetId, out var target))
            return false;

        if (!edge.Metadata.TryGetValue("cycle:centerX", out var centerXObj)
            || !edge.Metadata.TryGetValue("cycle:centerY", out var centerYObj)
            || !edge.Metadata.TryGetValue("cycle:radius", out var radiusObj))
            return false;

        double centerX = Convert.ToDouble(centerXObj, System.Globalization.CultureInfo.InvariantCulture);
        double centerY = Convert.ToDouble(centerYObj, System.Globalization.CultureInfo.InvariantCulture);
        double radius = Convert.ToDouble(radiusObj, System.Globalization.CultureInfo.InvariantCulture);

        double sourceCenterX = source.X + source.Width / 2;
        double sourceCenterY = source.Y + source.Height / 2;
        double targetCenterX = target.X + target.Width / 2;
        double targetCenterY = target.Y + target.Height / 2;

        double sourceAngle = Math.Atan2(sourceCenterY - centerY, sourceCenterX - centerX);
        double targetAngle = Math.Atan2(targetCenterY - centerY, targetCenterX - centerX);
        double sweepAngle = NormalizeAngle(targetAngle - sourceAngle);
        if (sweepAngle <= 0)
            return false;

        double midAngle = sourceAngle + sweepAngle / 2;
        double midX = centerX + radius * Math.Cos(midAngle);
        double midY = centerY + radius * Math.Sin(midAngle);

        double startTangentX = -Math.Sin(sourceAngle);
        double startTangentY = Math.Cos(sourceAngle);
        double endTangentX = Math.Sin(targetAngle);
        double endTangentY = -Math.Cos(targetAngle);

        var (startX, startY) = ProjectPointToNodeBoundary(source, startTangentX, startTangentY);
        var (endX, endY) = ProjectPointToNodeBoundary(target, endTangentX, endTangentY);

        if (!TryGetArcBounds(startX, startY, midX, midY, endX, endY, out minX, out maxX, out minY, out maxY))
            return false;

        const double markerAllowance = 10.0;
        maxX += markerAllowance;
        maxY += markerAllowance;
        minX -= markerAllowance;
        minY -= markerAllowance;

        return true;
    }

    private static (double X, double Y) ProjectPointToNodeBoundary(Node node, double directionX, double directionY)
    {
        double centerX = node.X + node.Width / 2;
        double centerY = node.Y + node.Height / 2;

        if (Math.Abs(directionX) < double.Epsilon && Math.Abs(directionY) < double.Epsilon)
            return (centerX, centerY);

        double halfWidth = node.Width / 2;
        double halfHeight = node.Height / 2;
        double scale = 1 / Math.Max(Math.Abs(directionX) / halfWidth, Math.Abs(directionY) / halfHeight);
        return (centerX + directionX * scale, centerY + directionY * scale);
    }

    private static bool TryGetArcBounds(double startX, double startY, double midX, double midY, double endX, double endY, out double minX, out double maxX, out double minY, out double maxY)
    {
        minX = maxX = minY = maxY = 0;

        double determinant = 2 * (
            startX * (midY - endY)
            + midX * (endY - startY)
            + endX * (startY - midY));

        if (Math.Abs(determinant) < 0.001)
            return false;

        double startSquared = startX * startX + startY * startY;
        double midSquared = midX * midX + midY * midY;
        double endSquared = endX * endX + endY * endY;

        double centerX = (
            startSquared * (midY - endY)
            + midSquared * (endY - startY)
            + endSquared * (startY - midY)) / determinant;
        double centerY = (
            startSquared * (endX - midX)
            + midSquared * (startX - endX)
            + endSquared * (midX - startX)) / determinant;

        double radius = Math.Sqrt(Math.Pow(startX - centerX, 2) + Math.Pow(startY - centerY, 2));
        if (radius <= 0)
            return false;

        double startAngle = Math.Atan2(startY - centerY, startX - centerX);
        double middleAngle = Math.Atan2(midY - centerY, midX - centerX);
        double endAngle = Math.Atan2(endY - centerY, endX - centerX);

        double forwardSweep = NormalizeAngle(endAngle - startAngle);
        double middleSweep = NormalizeAngle(middleAngle - startAngle);
        bool useForwardSweep = middleSweep <= forwardSweep;
        double selectedSweep = useForwardSweep ? forwardSweep : NormalizeAngle(startAngle - endAngle);

        var points = new List<(double X, double Y)>
        {
            (startX, startY),
            (midX, midY),
            (endX, endY),
        };

        foreach (double cardinal in new[] { 0d, Math.PI / 2, Math.PI, 3 * Math.PI / 2 })
        {
            if (IsAngleOnArc(cardinal, startAngle, selectedSweep, useForwardSweep))
                points.Add((centerX + radius * Math.Cos(cardinal), centerY + radius * Math.Sin(cardinal)));
        }

        minX = points.Min(point => point.X);
        maxX = points.Max(point => point.X);
        minY = points.Min(point => point.Y);
        maxY = points.Max(point => point.Y);
        return true;
    }

    private static bool IsAngleOnArc(double angle, double startAngle, double sweep, bool useForwardSweep)
    {
        const double epsilon = 0.0001;
        double delta = useForwardSweep
            ? NormalizeAngle(angle - startAngle)
            : NormalizeAngle(startAngle - angle);

        return delta <= sweep + epsilon;
    }

    private static double NormalizeAngle(double angle)
    {
        const double Tau = Math.PI * 2;
        while (angle <= 0)
            angle += Tau;
        while (angle > Tau)
            angle -= Tau;
        return angle;
    }
}
