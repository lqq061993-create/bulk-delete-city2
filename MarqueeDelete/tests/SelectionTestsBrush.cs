using System;

namespace MarqueeDelete.Tests
{
    internal static partial class Program
    {
        private static void TestBrushSelection()
        {
            var draft = new BrushDraft();
            draft.Start(default, BrushKind.Circle, 32);
            draft.Append(new CoordXZ(100, 0));
            MarqueeShapeXZ circle = draft.Finish();
            AssertTrue(circle.IsUsable(), "Brush.Circle sweep is a usable selection");
            AssertTrue(circle.ContainsPoint(new CoordXZ(50, 16)), "Brush.Circle covers the full sweep up to its radius");
            AssertTrue(!circle.ContainsPoint(new CoordXZ(-14, 14)), "Brush.Circle start cap excludes square corners");
            AssertTrue(circle.IntersectsSegment(new CoordXZ(50, -100), new CoordXZ(50, 100)), "Brush.Circle catches a crossing road without endpoints inside");
            AssertTrue(circle.IntersectsSegment(new CoordXZ(40, 16), new CoordXZ(60, 16)), "Brush.Circle catches a tangent road");
            AssertTrue(!circle.IntersectsSegment(new CoordXZ(40, 16.1f), new CoordXZ(60, 16.1f)), "Brush.Circle excludes parallel roads clear of the stroke");
            AssertTrue(circle.IntersectsTriangle(new CoordXZ(110, 10), new CoordXZ(130, 10), new CoordXZ(130, 30)), "Brush.Circle clips a triangle near the rounded cap");
            AssertTrue(!circle.IntersectsAabb(112, 130, 12, 30), "Brush.Circle rejects an AABB outside the rounded cap");

            draft.Start(default, BrushKind.Square, 32);
            draft.Append(new CoordXZ(100, 100));
            MarqueeShapeXZ square = draft.Finish();
            AssertTrue(square.ContainsPoint(new CoordXZ(60, 40)), "Brush.Square sweeps its corners along a diagonal");
            AssertTrue(!square.ContainsPoint(new CoordXZ(45, 80)), "Brush.Square does not fill the whole diagonal bounds");
            AssertTrue(square.IntersectsOrientedRect(new CoordXZ(60, 35), new CoordXZ(8, 8), new CoordXZ(-4, 4)), "Brush.Square catches a rotated footprint");

            draft.Start(default, BrushKind.Star, 32);
            MarqueeShapeXZ star = draft.Finish();
            AssertTrue(star.ContainsPoint(new CoordXZ(0, 15)), "Brush.Star paints the tip");
            AssertTrue(!star.IntersectsAabb(7, 8, 10, 11), "Brush.Star does not paint the notch");
            AssertTrue(star.IntersectsSegment(new CoordXZ(-15, 12), new CoordXZ(15, 12)), "Brush.Star catches a segment crossing the tip");
            draft.Start(default, BrushKind.Star, 32);
            draft.Append(new CoordXZ(100, 0));
            AssertTrue(draft.Finish().ContainsPoint(new CoordXZ(50, 15)), "Brush.Star sweeps its tip without gaps");

            draft.Start(new CoordXZ(250, 0), BrushKind.Star, 64);
            MarqueeShapeXZ both = circle.AppendBrushSelection(draft.Finish());
            AssertTrue(both.ContainsPoint(new CoordXZ(250, 30)) && both.ContainsPoint(new CoordXZ(50, 16)), "Brush.Successive strokes retain different shapes and sizes");
            AssertTrue(!both.ContainsPoint(new CoordXZ(175, 0)) && !circle.ContainsPoint(new CoordXZ(250, 0)), "Brush.Successive strokes leave a gap and preserve the prior selection");
            AssertTrue(!SelectionHistoryPolicy.IsEquivalent(in both, in circle), "Brush.History distinguishes different strokes");

            draft.Start(default, BrushKind.Circle, 16);
            draft.Append(new CoordXZ(48, 0));
            draft.Break();
            draft.Append(new CoordXZ(128, 0));
            MarqueeShapeXZ afterBreak = draft.Snapshot(2);
            AssertTrue(afterBreak.ContainsPoint(new CoordXZ(128, 0)) && !afterBreak.ContainsPoint(new CoordXZ(88, 0)),
                "Brush.Live preview starts a new stamp across a pointer gap");
            draft.Append(new CoordXZ(176, 0));
            MarqueeShapeXZ lastSweep = draft.Snapshot(3);
            AssertTrue(lastSweep.ContainsPoint(new CoordXZ(152, 0)) && !lastSweep.ContainsPoint(new CoordXZ(24, 0)),
                "Brush.Live preview includes the sweep from the previous sample across refreshes");
            AssertTrue(draft.IsActive && !afterBreak.ContainsPoint(new CoordXZ(176, 0)),
                "Brush.A preview keeps the draft active and leaves earlier snapshots unchanged");
            MarqueeShapeXZ fullSweep = draft.Finish();
            AssertTrue(fullSweep.ContainsPoint(new CoordXZ(24, 0)) && fullSweep.ContainsPoint(new CoordXZ(152, 0)) &&
                !fullSweep.ContainsPoint(new CoordXZ(88, 0)), "Brush.Release collects the full stroke with its gap intact");

            var session = new MarqueeToolSession();
            session.SetMode(MarqueeSelectionMode.Brush);
            var gate = new EscapeFrameGate();
            var input = MakeStepInput(gate, 1, 0);
            input.LeftPressedThisFrame = true;
            input.LeftStillPressed = true;
            input.BrushSize = 16;
            AssertEqual(ToolStepOutcome.BrushStrokeStarted, session.StepFrame(in input).Outcome, "Brush.Press starts a stroke");
            AssertTrue(session.IsMouseButtonActive, "Brush.Held mouse blocks selection confirmation");

            input = MakeStepInput(gate, 2, 0.1);
            input.LeftStillPressed = true;
            input.MouseOverUi = true;
            session.StepFrame(in input);
            input = MakeStepInput(gate, 3, 0.2);
            input.CursorWorldXZ = new CoordXZ(100, 0);
            input.HasPending = true;
            input.ConfirmActionPressed = true;
            ToolStepResult released = session.StepFrame(in input);
            AssertEqual(ToolStepOutcome.CompleteBrushStroke, released.Outcome, "Brush.Release completes selection without confirming");
            AssertTrue(!session.IsBusy && released.ClosedShape.ContainsPoint(default) && released.ClosedShape.ContainsPoint(input.CursorWorldXZ), "Brush.Release retains the stamps on both sides of UI");
            AssertTrue(!released.ClosedShape.ContainsPoint(new CoordXZ(50, 0)), "Brush.Moving across UI breaks the stroke");

            input = MakeStepInput(gate, 4, 0.3);
            input.LeftPressedThisFrame = true;
            input.LeftStillPressed = true;
            session.StepFrame(in input);
            input = MakeStepInput(gate, 5, 0.4);
            input.EscapePressedThisFrame = true;
            AssertEqual(ToolStepOutcome.CancelledActiveInteraction, session.StepFrame(in input).Outcome, "Brush.Escape cancels the draft");
            AssertTrue(!session.IsBusy, "Brush.Canceled draft is idle");

            input = MakeStepInput(gate, 6, 0.5);
            input.LeftPressedThisFrame = true;
            input.LeftStillPressed = true;
            session.StepFrame(in input);
            input = MakeStepInput(gate, 7, 0.6);
            input.AllowInput = false;
            AssertEqual(ToolStepOutcome.None, session.StepFrame(in input).Outcome, "Brush.Focus loss does not complete a stroke");
            AssertTrue(!session.IsBusy, "Brush.Focus loss clears the draft");

            input = MakeStepInput(gate, 8, 0.7);
            input.LeftPressedThisFrame = true;
            input.PressGroundWorldXZ = new CoordXZ(48, 0);
            input.BrushShape = (int)BrushKind.Square;
            input.BrushSize = 16;
            ToolStepResult tap = session.StepFrame(in input);
            AssertEqual(ToolStepOutcome.CompleteBrushStroke, tap.Outcome, "Brush.Press and release in the same frame paints one stamp");
            AssertTrue(tap.ClosedShape.ContainsPoint(new CoordXZ(56, 8)) && !tap.ClosedShape.ContainsPoint(default),
                "Brush.A quick tap uses its press location and configured footprint");
            AssertTrue(!session.IsBusy, "Brush.Single-frame tap keeps the tool idle");
        }

        private static void TestBrushOverlay()
        {
            var geometry = new BrushOverlayGeometry();
            var draft = new BrushDraft();
            draft.Start(default, BrushKind.Circle, 32);
            draft.Append(new CoordXZ(80, 0));

            AssertTrue(geometry.Update(null, draft), "Brush overlay builds a live sweep");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(40, 14)), "Round brush fills the width along the sweep");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(-14, 14)), "Round brush preserves its rounded cap");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(40, 17)), "Round brush excludes points outside its radius");
            AssertTrue(!geometry.Update(null, draft), "An unchanged draft reuses the same overlay geometry");

            draft.Append(default);
            AssertTrue(!geometry.Update(null, draft), "Retracing the same sweep does not change unioned geometry");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(40, 8)), "Overlapping sweeps do not double the fill");
            AssertTrue(!HasBrushOutlineNear(geometry, new CoordXZ(40, 8)), "Overlapping sweeps have no interior contour");

            draft.Break();
            draft.Append(new CoordXZ(160, 0));
            AssertTrue(geometry.Update(null, draft), "A stamp across UI updates the overlay");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(120, 0)), "Inactive pointer samples leave a gap");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(160, 0)), "A sample after the gap paints its full footprint");

            BrushSelection finished = draft.Finish().Brush;
            AssertTrue(geometry.Update(finished, null), "Release builds the retained brush area");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(40, 14)), "The middle of the sweep survives release");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(120, 0)), "The gap survives release");
            AssertTrue(!geometry.Update(finished, null), "An unchanged retained brush reuses the overlay");

            draft.Start(default, BrushKind.Square, 32);
            draft.Append(new CoordXZ(100, 100));
            geometry.Update(null, draft);
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(60, 40)), "Square brush sweeps its corners on a diagonal");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(45, 80)), "A diagonal does not fill the square sweep's bounds");

            draft.Start(default, BrushKind.Star, 32);
            geometry.Update(null, draft);
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(0, 14)), "Star brush fills its tip");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(7.5f, 10.5f)), "Star brush keeps its notch open");
            draft.Append(new CoordXZ(80, 0));
            geometry.Update(null, draft);
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(40, 14)), "The star's tip sweeps continuously");

            geometry.Update(finished, draft);
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(40, 8)), "Draft and retained coverage share a single fill");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(160, 0)), "An earlier separate stamp stays visible");
            BrushSelection combined = finished.Append(draft.Finish().Brush);
            AssertTrue(geometry.Update(combined, null), "An appended immutable selection refreshes the cache key");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(40, 8)), "Overlapping retained strokes share a single fill");
            AssertTrue(!HasBrushOutlineNear(geometry, new CoordXZ(40, 8)), "Overlapping retained strokes have no interior contour");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(120, 0)), "A gap between retained strokes stays open");

            draft.Start(new CoordXZ(-12000f, -12000f), BrushKind.Star, 8);
            draft.Break();
            draft.Append(new CoordXZ(12000f, 12000f));
            geometry.Update(draft.Finish().Brush, null);
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(-12000f, -11997f)), "A far-separated minimum-size star retains its tip");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(12000f, 12000f)), "The far-separated sample is visible");
            AssertEqual(0, CountBrushFillAt(geometry, default), "A map-wide gap creates no overlay in between");

            draft.Start(new CoordXZ(-900f, -900f), BrushKind.Circle, 8);
            draft.Append(new CoordXZ(900f, 900f));
            draft.Break();
            draft.Append(new CoordXZ(-1200f, 1248f));
            geometry.Update(draft.Finish().Brush, null);
            AssertEqual(1, CountBrushFillAt(geometry, default), "The smallest diagonal brush survives band coarsening");
            AssertEqual(1, CountBrushFillAt(geometry, new CoordXZ(-1200f, 1248f)), "A small isolated stamp survives band coarsening");
            AssertEqual(0, CountBrushFillAt(geometry, new CoordXZ(0f, 40f)), "Coarsening does not widen the diagonal sweep's bounds");
            AssertTrue(geometry.Update(null, null) && geometry.FillStrips.Count == 0 && geometry.OutlineSegments.Count == 0,
                "Clearing retained brush selection clears projected inputs");

            draft.Start(new CoordXZ(-600f, -600f), BrushKind.Circle, 8);
            draft.Append(new CoordXZ(600f, 600f));
            geometry.Update(draft.Finish().Brush, null);
            const int fillAllowance = 800;
            int visibleCount = geometry.FillStrips.Count;
            AssertTrue(visibleCount > fillAllowance, "A 1,200 m diagonal puts the brush overlay over budget");
            int first = BrushOverlayGeometry.SelectDrawIndex(0, fillAllowance, visibleCount);
            int middle = BrushOverlayGeometry.SelectDrawIndex(fillAllowance / 2, fillAllowance, visibleCount);
            int last = BrushOverlayGeometry.SelectDrawIndex(fillAllowance - 1, fillAllowance, visibleCount);
            AssertTrue(geometry.FillStrips[first].Center.A.Z < -598f, "The capped fill keeps the start of the diagonal");
            AssertTrue(Math.Abs(geometry.FillStrips[middle].Center.A.Z) < 4f, "The capped fill samples the middle of the diagonal");
            AssertTrue(geometry.FillStrips[last].Center.A.Z > 598f, "The capped fill keeps the end of the diagonal");
            AssertEqual(4, BrushOverlayGeometry.SelectDrawIndex(0, 1, 9), "One remaining draw samples the middle");
            AssertEqual(3, BrushOverlayGeometry.SelectDrawIndex(3, 4, 4), "Sufficient budget draws every visible primitive");
        }

        private static int CountBrushFillAt(BrushOverlayGeometry geometry, CoordXZ point)
        {
            int count = 0;
            foreach (BrushOverlayStrip strip in geometry.FillStrips)
            {
                CoordXZ a = strip.Center.A;
                CoordXZ b = strip.Center.B;
                float dx = a.X == b.X ? strip.Width * 0.5f : 0f;
                float dz = a.Z == b.Z ? strip.Width * 0.5f : 0f;
                if (point.X >= Math.Min(a.X, b.X) - dx && point.X < Math.Max(a.X, b.X) + dx &&
                    point.Z >= Math.Min(a.Z, b.Z) - dz && point.Z < Math.Max(a.Z, b.Z) + dz)
                {
                    count++;
                }
            }
            return count;
        }

        private static bool HasBrushOutlineNear(BrushOverlayGeometry geometry, CoordXZ point)
        {
            foreach (SegmentXZ edge in geometry.OutlineSegments)
            {
                if (MarqueeShapeXZ.PointToSegmentDistSq(edge.A, edge.B, point) < 0.25f) return true;
            }
            return false;
        }

        private static void TestSelectionFillColor()
        {
            Rgb24 ground = ColorLibrary.ResolveRgb(null, ColorLibrary.DefaultMarqueeGroundFill);
            Rgb24 underground = ColorLibrary.ResolveRgb(null, ColorLibrary.DefaultMarqueeUndergroundFill);
            const float configuredAlpha = 0.12f;
            const double periodSeconds = 12;
            var first = ColorLibrary.SampleMarqueeFill(0, ground, configuredAlpha);
            var acrossWrap = ColorLibrary.SampleMarqueeFill(periodSeconds, ground, configuredAlpha);
            AssertEqual(first, acrossWrap, "The fill returns to the same color after a 12-second cycle");

            var previous = first;
            float maxFrameChange = 0f;
            double darkest = 1;
            double lightest = 0;
            bool staysTranslucent = true;
            for (int frame = 0; frame <= periodSeconds * 60; frame++)
            {
                var next = ColorLibrary.SampleMarqueeFill(frame / 60.0, ground, configuredAlpha);
                var alternateLayer = ColorLibrary.SampleMarqueeFill(frame / 60.0, underground, configuredAlpha);
                staysTranslucent &= next.Alpha == configuredAlpha && alternateLayer.Alpha == configuredAlpha;
                maxFrameChange = Math.Max(maxFrameChange, Math.Abs(next.Red - previous.Red));
                maxFrameChange = Math.Max(maxFrameChange, Math.Abs(next.Green - previous.Green));
                maxFrameChange = Math.Max(maxFrameChange, Math.Abs(next.Blue - previous.Blue));
                double luminance = 0.2126 * SrgbToLinear(next.Red) + 0.7152 * SrgbToLinear(next.Green)
                    + 0.0722 * SrgbToLinear(next.Blue);
                darkest = Math.Min(darkest, luminance);
                lightest = Math.Max(lightest, luminance);
                previous = next;
            }

            AssertTrue(staysTranslucent, "The fill keeps the configured alpha throughout the color cycle on both layers");
            AssertTrue(maxFrameChange < 0.005f, "The color moves smoothly from frame to frame including the cycle wrap");
            AssertTrue(lightest - darkest < 0.05, "The muted hues stay close in luminance");

            var green = ColorLibrary.SampleMarqueeFill(4, ground, configuredAlpha);
            var blue = ColorLibrary.SampleMarqueeFill(8, ground, configuredAlpha);
            AssertTrue(first.Red > first.Green && green.Green > green.Red && blue.Blue > blue.Red,
                "The fill moves through warm, green, and cool hues");
            AssertTrue(ColorLibrary.SampleMarqueeFill(8, underground, configuredAlpha).Blue > blue.Blue,
                "The configured layer tint is still visible in the color cycle");
            AssertEqual(0f, ColorLibrary.SampleMarqueeFill(2, ground, 0f).Alpha, "Zero alpha hides the fill");
            AssertEqual(0.28f, ColorLibrary.SampleMarqueeFill(2, ground, 1f).Alpha,
                "Even maximum opacity leaves the terrain visible");
            AssertEqual(ColorLibrary.DefaultAlphaMarqueeFill,
                ColorLibrary.SampleMarqueeFill(2, ground, float.NaN).Alpha, "Invalid alpha uses the existing default");
        }

        private static double SrgbToLinear(float channel) =>
            channel <= 0.04045f ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
    }
}
