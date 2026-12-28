using Colossal.Mathematics;
using Unity.Mathematics;

namespace ConditionalMedians2
{
    internal struct MedianGeometry
    {
        // A painted median (a center line or a painted strip between the two
        // directions): nothing is built; its paint is continued through the
        // junction and the turns across it are cut. Not saved: read from the
        // roads each time, so a closure keeps the same save format.
        internal bool Painted;
        internal float HalfWidth;
        internal const float HalfHeight = 2f;
        internal float3 Center;
        internal float2 Axis;
        internal float HalfLength;

        internal float3 Local(float3 point)
        {
            float3 relative = point - Center;
            return new float3(math.dot(relative.xz, Axis), relative.y,
                math.dot(relative.xz, new float2(-Axis.y, Axis.x)));
        }

        internal bool Near(float3 point, float margin)
        {
            return math.all(math.abs(Local(point)) <= new float3(
                HalfLength + margin, HalfHeight + margin, HalfWidth + margin));
        }

        internal bool Hits(float3 begin, float3 end)
        {
            return HitsLocal(Local(begin), Local(end));
        }

        private bool HitsLocal(float3 a, float3 b)
        {
            float start = 0f;
            float end = 1f;
            return Clip(a.x, b.x, HalfLength, ref start, ref end)
                && Clip(a.y, b.y, HalfHeight, ref start, ref end)
                && Clip(a.z, b.z, HalfWidth, ref start, ref end);
        }

        private static bool Clip(float a, float b, float extent, ref float start, ref float end)
        {
            float delta = b - a;
            if (math.abs(delta) < 0.00001f) return math.abs(a) <= extent;
            float enter = (-extent - a) / delta;
            float exit = (extent - a) / delta;
            start = math.max(start, math.min(enter, exit));
            end = math.min(end, math.max(enter, exit));
            return start <= end;
        }

        internal bool Hits(Bezier4x3 curve)
        {
            return HitsCurve(Local(curve.a), Local(curve.b), Local(curve.c), Local(curve.d),
                new float3(HalfLength, HalfHeight, HalfWidth), 0);
        }

        // Half width of the band around the line between the two median ends
        // that a lane must enter to count as crossing the closed median.
        internal const float GapHalfWidth = 0.1f;

        // Whether a lane crosses the closed median: it reaches the line between
        // the two median ends inside the gap. A lane that only comes within the
        // divider's width of that line, such as a through lane where the
        // approaches are offset, does not.
        internal bool CrossesGap(Bezier4x3 curve)
        {
            return HitsCurve(Local(curve.a), Local(curve.b), Local(curve.c), Local(curve.d),
                new float3(HalfLength, HalfHeight, GapHalfWidth), 0);
        }

        // Whether a lane runs over the closed median: over a built divider's
        // footprint, or across a painted median's line. A wide painted strip
        // stops only the lanes that cross its middle. The closure takes every
        // such lane but those between the divided road's two approaches out of
        // the route graph (MedianLaneBlock), and the divider is fitted as if
        // they were gone; the median tool counts the permitted ones as the
        // turns a closure removes.
        internal bool RunsOver(Bezier4x3 curve) => Painted ? CrossesGap(curve) : Hits(curve);

        // How far inside a built divider's edge a road marking must reach to
        // lie on it: a stop bar or a lane line drawn up to the edge does not.
        internal const float LineEdgeMargin = 0.25f;

        // A road marking runs across a painted median, not along it, when it
        // turns more than this off the median's axis (tan 15 degrees).
        private const float AcrossSlope = 0.268f;

        // Whether a road marking the junction draws lies over the closed
        // median, where a closure hides it with the turns (MedianLaneBlock),
        // unless it runs along a lane the closure keeps (AlongLane). Such lines
        // belong to the turns across the opening, like the game's merge line
        // between two of them, which the game cuts where other lanes overlap it
        // and so leaves only the pieces over the opening.
        // Over a built divider: a line that reaches into the divider's footprint
        // inside the opening, at least LineEdgeMargin past its edge, whatever
        // its course, so a piece that ends inside the divider and a turn's line
        // that leaves the mouth along the divider's edge go too, and a stop bar
        // or lane line drawn up to the edge stays.
        // Over a painted median: a line that crosses the paint from one side to
        // the other, its ends on opposite sides, each at least half the paint's
        // half width (and the gap band) from its middle, crossing the line
        // between the two median ends more than 15 degrees off it, so a center
        // line drawn along the paint stays.
        internal bool LineOver(Bezier4x3 curve)
        {
            float3 a = Local(curve.a);
            float3 d = Local(curve.d);
            if (!Painted)
                return HitsCurve(a, Local(curve.b), Local(curve.c), d,
                    new float3(HalfLength, HalfHeight, math.max(HalfWidth - LineEdgeMargin, GapHalfWidth)), 0);
            float side = math.max(HalfWidth * 0.5f, GapHalfWidth);
            return (a.z >= side && d.z <= -side || a.z <= -side && d.z >= side) &&
                math.abs(d.z - a.z) > math.abs(d.x - a.x) * AcrossSlope && CrossesGap(curve);
        }

        // A road marking the game draws beside a lane follows the lane's course
        // moved sideways by half the lane's width, which may change from the
        // lane's start to its end, and by the line's own offset
        // (SecondaryLaneSystem.CreateSecondaryLane): it keeps the same distance
        // from the lane's edge all along, give or take AlongLaneSpread, never
        // more than AlongLaneReach away, and runs the lane's way everywhere,
        // within AlongLaneTurn (sin 4 degrees) and the slant the lane's change
        // of width gives its edge. A piece of a turn's line that runs from the
        // curb into the divider moves away from the edge of the lane beside it
        // as it goes, by at least LineEdgeMargin, and a piece cut short on both
        // sides still turns away from the lane: a turn reaches 0.25 m into the
        // divider some 4 degrees off the road's way only on a radius over 100 m.
        private const float AlongLaneSpread = 0.2f;
        private const float AlongLaneReach = 1f;
        private const float AlongLaneTurn = 0.07f;
        private const int AlongLaneSamples = 8;

        // Whether a road marking runs along an edge of a lane of the given
        // width at its start and end (see AlongLaneSpread). The line beside a
        // lane the closure keeps (a through lane, or one from one approach to
        // the other) is left drawn, also where a bend in the road, or a narrower
        // divider on one approach, brings it over the footprint, which runs
        // straight between the median ends at the wider divider's width.
        internal static bool AlongLane(Bezier4x3 line, Bezier4x3 lane, float2 width) =>
            AlongLane(line, lane, width, out _);

        // Reversed tells whether the lane runs the other way than the line is
        // drawn.
        internal static bool AlongLane(Bezier4x3 line, Bezier4x3 lane, float2 width, out bool reversed)
        {
            reversed = false;
            float low = float.MaxValue, high = float.MinValue;
            float slant = AlongLaneTurn + math.abs(width.y - width.x) * 0.5f / math.max(math.distance(lane.a.xz, lane.d.xz), 1f);
            for (int i = 0; i <= AlongLaneSamples; i++)
            {
                float s = i / (float)AlongLaneSamples;
                float3 point = MathUtils.Position(line, s);
                float distance = MathUtils.Distance(lane.xz, point.xz, out float t);
                if (math.abs(MathUtils.Position(lane, t).y - point.y) > HalfHeight) return false;
                float off = distance - math.lerp(width.x, width.y, t) * 0.5f;
                low = math.min(low, off);
                high = math.max(high, off);
                if (high - low > AlongLaneSpread || math.abs(off) > AlongLaneReach) return false;
                float2 course = math.normalizesafe(MathUtils.Tangent(line, s).xz);
                float2 way = math.normalizesafe(MathUtils.Tangent(lane, t).xz);
                float along = math.dot(course, way);
                if (math.abs(course.x * way.y - course.y * way.x) > slant || along == 0f) return false;
                if (i == 0) reversed = along < 0f;
            }
            return true;
        }

        // A drawn car lane at a junction that a closure keeps, with its width at
        // its start and end as the game measures it for the lines beside it
        // (SecondaryLaneSystem: the prefab's width and the node lane's offset).
        internal struct KeptLane
        {
            public Bezier4x3 Curve;
            public float2 Width;
        }

        // Whether a line over the median is the line of a lane the closure
        // keeps, and stays drawn: it runs on one side of the median's middle
        // (OffAxis) along kept lanes of one direction (AlongKept).
        internal bool KeptLine(Bezier4x3 line, System.Collections.Generic.List<KeptLane> lanes) =>
            OffAxis(line) && AlongKept(line, lanes);

        // Whether a line runs along a kept lane, and not along kept lanes of
        // both directions: the game draws a line between two opposite lanes up
        // to half a lane apart (SecondaryLaneSystem pairs lane edges within a
        // quarter of the two widths), so between the two directions of a road
        // whose divider is up to 1.5 m wide, and that line lies on the divider,
        // off its middle where the road bends.
        internal static bool AlongKept(Bezier4x3 line, System.Collections.Generic.List<KeptLane> lanes)
        {
            bool with = false, against = false;
            foreach (var lane in lanes)
            {
                if (!AlongLane(line, lane.Curve, lane.Width, out bool reversed)) continue;
                if (reversed) against = true;
                else with = true;
            }
            return with != against;
        }

        // Whether a road marking stays on one side of the median's middle,
        // clear of the gap band around the line between the median ends.
        internal bool OffAxis(Bezier4x3 curve)
        {
            float side = 0f;
            for (int i = 0; i <= AlongLaneSamples; i++)
            {
                float z = Local(MathUtils.Position(curve, i / (float)AlongLaneSamples)).z;
                if (math.abs(z) <= GapHalfWidth || side != 0f && math.sign(z) != side) return false;
                side = math.sign(z);
            }
            return true;
        }

        // Whether a lane runs from one approach of the divided road to the
        // other, given the indexes of the roads its ends belong to. Such a lane
        // runs beside the median, never across it, even where a bend makes it
        // touch the median; a closure never cuts it.
        internal static bool Between(int from, int to, int first, int second) =>
            from != to && (from == first || from == second) && (to == first || to == second);

        private static bool HitsCurve(float3 a, float3 b, float3 c, float3 d, float3 extent, int depth)
        {
            // Convex hull rejection ensures a tight turn cannot slip between samples.
            float3 low = math.min(math.min(a, b), math.min(c, d));
            float3 high = math.max(math.max(a, b), math.max(c, d));
            if (math.any(low > extent) || math.any(high < -extent)) return false;
            if (depth == 8 || math.all(math.abs(a) <= extent) || math.all(math.abs(d) <= extent)) return true;

            float3 ab = (a + b) * 0.5f;
            float3 bc = (b + c) * 0.5f;
            float3 cd = (c + d) * 0.5f;
            float3 abc = (ab + bc) * 0.5f;
            float3 bcd = (bc + cd) * 0.5f;
            float3 middle = (abc + bcd) * 0.5f;
            return HitsCurve(a, ab, abc, middle, extent, depth + 1) ||
                HitsCurve(middle, bcd, cd, d, extent, depth + 1);
        }
    }
}
