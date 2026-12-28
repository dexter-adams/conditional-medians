using System.Collections.Generic;
using Colossal.Mathematics;
using Unity.Mathematics;

namespace ConditionalMedians2
{
    internal readonly struct MedianMouth
    {
        internal readonly float3 Left;
        internal readonly float3 Right;
        internal readonly float3 Tangent;

        internal MedianMouth(float3 left, float3 right, float3 tangent)
        {
            Left = left;
            Right = right;
            Tangent = tangent;
        }

        internal float3 Center => (Left + Right) * 0.5f;
    }

    internal readonly struct MedianSection
    {
        internal readonly float Time;
        internal readonly float3 Center;
        internal readonly float3 Across;
        internal readonly float2 Direction;
        internal readonly float Curvature;

        internal MedianSection(float time, float3 center, float3 across, float2 direction, float curvature)
        {
            Time = time;
            Center = center;
            Across = across;
            Direction = direction;
            Curvature = curvature;
        }

        internal float3 Left => Center + Across;
        internal float3 Right => Center - Across;

        // Unit direction across the road toward the left curb. Across leans
        // along the road near a mouth that the game cut on a slant.
        internal float2 Normal => math.normalizesafe(Across.xz - Direction * math.dot(Across.xz, Direction));
    }

    internal readonly struct MedianRibbon
    {
        internal const float JoinTolerance = 0.06f;
        internal const float SeamSkewTolerance = 0.25f;
        internal const float SamplingError = 0.0125f;
        internal const float WidthTolerance = 0.12f;
        // The steepest slant a mouth may have, as the distance along the road
        // from its middle to either curb: up to this many times the divider's
        // half width (about 72 degrees). A one-lane ramp leaving a divided road
        // at a fraction of a degree has the game cut the road's end at 2.44
        // times the half width (68 degrees), its curbs 10.24 m apart along the
        // road on a 37.9 m ribbon.
        internal const float SteepestSlant = 3f;
        // And the lean's fade-out over its half may make neither curb run more
        // than this share faster or slower than the middle: a slant of at most
        // 30% of the half's length on a straight half with evenly spaced
        // handles, less where the handles crowd the half toward one end. A
        // bend's own difference between the curbs comes on top, as on any
        // divider.
        private const float CurbStretch = 0.45f;
        // A slanted mouth leans the curbs along the road's direction, which
        // turns on a bend; one cubic per half follows that only while the
        // slant times the half's turn (radians) stays under this many meters.
        private const float SlantBend = 0.06f;
        // And each curb leaves a slanted mouth within about a degree of the road.
        private const float SlantCurbAlignment = 0.99985f;
        internal readonly Bezier4x3 Center;
        internal readonly float HalfWidth;
        // Height of the left curb over the middle at each mouth, without the
        // road's rise along a slant.
        private readonly float2 crossfall;
        // How far each mouth's left curb lies ahead of its middle along the
        // road. The game cuts a road's end on a slant where another road merges
        // beside it at a shallow angle, and the divider ends on that slant.
        private readonly float2 slant;
        // The road's rise per meter along it at each mouth.
        private readonly float2 grade;
        private readonly float side;

        // How far the left curb of the first and of the second mouth lies ahead
        // of the mouth's middle along the road, in meters. Zero for a mouth
        // within the tolerance of a square cross-section.
        internal float2 Slant => slant;

        internal MedianRibbon(Bezier4x3 center, MedianMouth start, MedianMouth end, float halfWidth)
        {
            Center = center;
            HalfWidth = halfWidth;
            side = math.dot(MathUtils.Left(start.Tangent.xz), (start.Left - start.Right).xz) < 0f ? -1f : 1f;
            float3 startHalf = (start.Left - start.Right) * 0.5f;
            float3 endHalf = (end.Left - end.Right) * 0.5f;
            float3 startTangent = MathUtils.Tangent(center, 0f);
            float3 endTangent = MathUtils.Tangent(center, 1f);
            float2 measured = new float2(math.dot(startHalf.xz, math.normalizesafe(startTangent.xz)),
                math.dot(endHalf.xz, math.normalizesafe(endTangent.xz)));
            // A mouth the square cross-section always met stays square. The
            // millimeter covers rounding at world coordinates, where the square
            // section's own test (MatchesCurb) can pass a slant measured here
            // a hair over the tolerance.
            slant = math.select(measured, 0f, math.abs(measured) <= SeamSkewTolerance + 0.001f);
            grade = new float2(Grade(startTangent), Grade(endTangent));
            crossfall = new float2(startHalf.y, endHalf.y) - grade * slant;
        }

        private static float Grade(float3 tangent) => tangent.y / math.max(0.0001f, math.length(tangent.xz));

        internal static Bezier4x3 FitCenter(MedianMouth start, MedianMouth end, Bezier4x3 guide)
        {
            float3 a = start.Center;
            float3 d = end.Center;
            float length = math.distance(a.xz, d.xz);
            var forward = math.normalizesafe((d - a).xz);
            float3 from = AlongGrade(start.Tangent, forward);
            float3 to = AlongGrade(end.Tangent, forward);
            float3 startShift = a - guide.a;
            float3 endShift = d - guide.d;
            var fixedEnds = new Bezier4x3(a, a, d, d);
            float aa = 0f, ab = 0f, bb = 0f, ax = 0f, bx = 0f;
            for (int i = 1; i < 8; i++)
            {
                float t = i / 8f;
                float u = 1f - t;
                float2 first = from.xz * (3f * u * u * t);
                float2 second = -to.xz * (3f * u * t * t);
                float2 residual = MathUtils.Position(guide, t).xz + math.lerp(startShift.xz, endShift.xz, t) -
                    MathUtils.Position(fixedEnds, t).xz;
                aa += math.dot(first, first);
                ab += math.dot(first, second);
                bb += math.dot(second, second);
                ax += math.dot(first, residual);
                bx += math.dot(second, residual);
            }
            float determinant = aa * bb - ab * ab;
            float2 handles = determinant > 0.00001f
                ? new float2(bb * ax - ab * bx, aa * bx - ab * ax) / determinant : length / 3f;
            handles = math.clamp(handles, length * 0.18f, length * 0.48f);
            return new Bezier4x3(a, a + from * handles.x, d - to * handles.y, d);
        }

        private static float3 AlongGrade(float3 tangent, float2 fallback)
        {
            float length = math.length(tangent.xz);
            return length > 0.0001f ? tangent / length : new float3(fallback.x, 0f, fallback.y);
        }

        // Cross-section of the divider. Near a slanted mouth it leans along the
        // road as the mouth does, and it is square at the seam.
        internal MedianSection Section(float time)
        {
            float3 tangent = MathUtils.Tangent(Center, time);
            float2 velocity = tangent.xz;
            float speed = math.length(velocity);
            float2 acceleration = MathUtils.Acceleration(Center, time).xz;
            float curvature = speed > 0.0001f ? Cross(velocity, acceleration) / (speed * speed * speed) : float.NaN;
            Across(time, out float3 across, out _);
            return new MedianSection(time, MathUtils.Position(Center, time), across, math.normalizesafe(velocity), curvature);
        }

        // Share of the mouth's slant left at a time, fading out toward the seam
        // so that it leaves no kink there, and its rate along the ribbon.
        private void Shift(float time, out float shift, out float rate)
        {
            bool first = time <= 0.5f;
            float rest = math.saturate(first ? 1f - 2f * time : 2f * time - 1f);
            float amount = first ? slant.x : slant.y;
            shift = amount * rest * rest * (3f - 2f * rest);
            rate = amount * 6f * rest * (1f - rest) * (first ? -2f : 2f);
        }

        // From the center to the left curb, and its rate along the ribbon.
        private void Across(float time, out float3 across, out float3 rate)
        {
            float2 tangent = MathUtils.Tangent(Center, time).xz;
            float2 acceleration = MathUtils.Acceleration(Center, time).xz;
            float2 direction = math.normalizesafe(tangent);
            float2 turn = (acceleration - direction * math.dot(acceleration, direction)) /
                math.max(0.0001f, math.length(tangent));
            Shift(time, out float shift, out float shiftRate);
            float2 flat = MathUtils.Left(direction) * (side * HalfWidth) + direction * shift;
            float2 flatRate = MathUtils.Left(turn) * (side * HalfWidth) + turn * shift + direction * shiftRate;
            // A curb ahead along the road also lies higher by the road's grade.
            float rise = time <= 0.5f ? grade.x : grade.y;
            across = new float3(flat.x, math.lerp(crossfall.x, crossfall.y, time) + rise * shift, flat.y);
            rate = new float3(flatRate.x, crossfall.y - crossfall.x + rise * shiftRate, flatRate.y);
        }

        // Point at a signed distance across the ribbon, positive toward its left
        // curb, square to the road. The height follows the road's crossfall at
        // both mouths.
        internal float3 Offset(float time, float lateral)
        {
            float2 across = MathUtils.Left(math.normalizesafe(MathUtils.Tangent(Center, time).xz)) * (side * lateral);
            return MathUtils.Position(Center, time) +
                new float3(across.x, math.lerp(crossfall.x, crossfall.y, time) * (lateral / HalfWidth), across.y);
        }

        internal float3 OffsetTangent(float time, float lateral)
        {
            float3 tangent = MathUtils.Tangent(Center, time);
            float2 direction = math.normalizesafe(tangent.xz);
            float2 acceleration = MathUtils.Acceleration(Center, time).xz;
            float2 directionRate = (acceleration - direction * math.dot(acceleration, direction)) /
                math.max(0.0001f, math.length(tangent.xz));
            float2 acrossRate = MathUtils.Left(directionRate) * (side * lateral);
            return tangent + new float3(acrossRate.x, (crossfall.y - crossfall.x) * (lateral / HalfWidth), acrossRate.y);
        }

        // One curve along the whole ribbon at a signed distance across it.
        internal Bezier4x3 Rail(float lateral)
        {
            float3 a = Offset(0f, lateral);
            float3 d = Offset(1f, lateral);
            return new Bezier4x3(a, a + OffsetTangent(0f, lateral) / 3f, d - OffsetTangent(1f, lateral) / 3f, d);
        }

        // Ribbon coordinates of a point: the time of the nearest center point and
        // the signed distance across. False when the point lies past either mouth.
        internal bool Locate(float3 point, out float time, out float lateral)
        {
            float best = float.MaxValue;
            time = 0f;
            for (int i = 0; i <= 32; i++)
            {
                float sample = i / 32f;
                float distance = math.distancesq(MathUtils.Position(Center, sample).xz, point.xz);
                if (distance >= best) continue;
                best = distance;
                time = sample;
            }
            for (int i = 0; i < 4; i++)
            {
                float2 tangent = MathUtils.Tangent(Center, time).xz;
                float speed = math.lengthsq(tangent);
                if (speed < 0.000001f) break;
                time += math.dot(point.xz - MathUtils.Position(Center, time).xz, tangent) / speed;
            }
            bool inside = time >= 0f && time <= 1f;
            time = math.saturate(time);
            lateral = math.dot(point.xz - MathUtils.Position(Center, time).xz, Normal(time).xz);
            return inside;
        }

        // Unit direction across the ribbon toward its left curb.
        internal float3 Normal(float time)
        {
            float2 across = MathUtils.Left(math.normalizesafe(MathUtils.Tangent(Center, time).xz)) * side;
            return new float3(across.x, 0f, across.y);
        }

        // The rigid divider and the deformed pavement are cut into straight
        // segments at different stations. Along a curve their edges can differ
        // by the sagitta of a segment spanning this share of the ribbon.
        internal float ChordError(float share)
        {
            float curvature = 0f;
            for (int i = 0; i <= 8; i++)
            {
                float sample = math.abs(Section(i / 8f).Curvature);
                if (math.isfinite(sample)) curvature = math.max(curvature, sample);
            }
            float chord = MathUtils.Length(Center) * share;
            return curvature * chord * chord / 8f;
        }

        // Rate of a curb of the divider along the ribbon, slant included.
        internal float3 CurbTangent(float time, bool left)
        {
            float3 tangent = MathUtils.Tangent(Center, time);
            Across(time, out _, out float3 rate);
            return left ? tangent + rate : tangent - rate;
        }

        internal bool Sample(MedianMouth start, MedianMouth end, List<MedianSection> sections, out string reason)
        {
            sections.Clear();
            float limit = math.max(SeamSkewTolerance, HalfWidth * SteepestSlant);
            string apart = $"{2f * math.abs(slant.x):F2} m and {2f * math.abs(slant.y):F2} m between the curbs along the road";
            if (math.cmax(math.abs(slant)) > limit + 0.0001f)
            {
                reason = $"the road's end is cut too steeply across the median ({apart}, at most {2f * limit:F2} m)";
                return false;
            }
            float stretch = SlantStretch();
            if (stretch > CurbStretch + 0.0001f)
            {
                reason = stretch >= float.MaxValue
                    ? $"the road's end is cut too steeply across the median for its length ({apart}; the middle stalls on the slanted half)"
                    : $"the road's end is cut too steeply across the median for its length ({apart}; a curb would run up to " +
                      $"{stretch * 100f:F1}% faster or slower than the middle, at most {CurbStretch * 100f:F0}%)";
                return false;
            }
            if (!SlantFollowsBend(out float bend))
            {
                // Two tests can fail here, and the text gives the one that
                // did: the slant times the turn, or a curb's direction
                // leaving the road's end.
                reason = "the road's end is cut on a slant across the median where the road bends " +
                    (bend > SlantBend
                        ? $"(slant times turn in radians: {bend:F3} m, at most {SlantBend:F3} m)"
                        : "(a curb would leave the road's end more than about a degree off the road's direction)");
                return false;
            }
            var a = Section(0f);
            var b = Section(1f);
            if (!Matches(a, start) || !Matches(b, end))
            {
                reason = $"the offset curbs do not meet the native road ({JoinError(a, start)} at the first join, " +
                    $"{JoinError(b, end)} at the second)";
                return false;
            }
            sections.Add(a);
            if (!Subdivide(a, b, sections, 0) || !ValidStrip(sections))
            {
                reason = "the median cross-sections fold or intersect";
                return false;
            }
            reason = null;
            return true;
        }

        // How much faster or slower than the middle a curb runs, at most, as a
        // slanted mouth's lean fades out over its half: the lean's rate along
        // the road against the middle's own speed. Zero with square mouths.
        private float SlantStretch()
        {
            float stretch = 0f;
            for (int i = 1; i < 128; i++)
            {
                float time = i / 128f;
                Shift(time, out _, out float rate);
                if (rate == 0f) continue;
                float speed = math.length(MathUtils.Tangent(Center, time).xz);
                stretch = math.max(stretch, speed > 0.0001f ? math.abs(rate) / speed : float.MaxValue);
            }
            return stretch;
        }

        // Whether each slanted half runs straight enough for its lean: the
        // slant times the half's largest turn from its mouth, and each curb's
        // direction leaving the mouth against the road's.
        private bool SlantFollowsBend(out float bend)
        {
            bend = 0f;
            bool follows = true;
            for (int half = 0; half < 2; half++)
            {
                float amount = math.abs(half == 0 ? slant.x : slant.y);
                if (amount == 0f) continue;
                float mouthTime = half == 0 ? 0f : 1f;
                float2 mouth = math.normalizesafe(MathUtils.Tangent(Center, mouthTime).xz);
                float turn = 0f;
                for (int i = 1; i <= 8; i++)
                {
                    float time = half == 0 ? i / 16f : 1f - i / 16f;
                    float2 direction = math.normalizesafe(MathUtils.Tangent(Center, time).xz);
                    turn = math.max(turn, math.acos(math.clamp(math.dot(direction, mouth), -1f, 1f)));
                }
                for (int curb = 0; curb < 2; curb++)
                {
                    float alignment = math.dot(math.normalizesafe(CurbTangent(mouthTime, curb == 0).xz), mouth);
                    turn = math.max(turn, math.acos(math.clamp(alignment, -1f, 1f)));
                    follows &= alignment >= SlantCurbAlignment;
                }
                bend = math.max(bend, amount * turn);
            }
            return follows && bend <= SlantBend;
        }

        private static bool Matches(MedianSection section, MedianMouth mouth)
        {
            return MatchesCurb(section, section.Left - mouth.Left) && MatchesCurb(section, section.Right - mouth.Right) &&
                math.dot(section.Direction, math.normalizesafe(mouth.Tangent.xz)) >= 0.999f;
        }

        private static bool MatchesCurb(MedianSection section, float3 error)
        {
            // The section takes a mouth's slant beyond the tolerance, and stays
            // square within it. Measure the width across the road tangent.
            float2 normal = MathUtils.Left(section.Direction);
            return math.abs(math.dot(error.xz, normal)) <= JoinTolerance &&
                math.abs(error.y) <= JoinTolerance &&
                math.abs(math.dot(error.xz, section.Direction)) <= SeamSkewTolerance;
        }

        private static string JoinError(MedianSection section, MedianMouth mouth)
        {
            float2 offset = (section.Left - mouth.Left).xz;
            return $"{math.abs(Cross(section.Direction, offset)):F3} m lateral / " +
                $"{math.abs(math.dot(section.Direction, offset)):F3} m along the road";
        }

        private bool Subdivide(MedianSection a, MedianSection b, List<MedianSection> sections, int depth)
        {
            var middle = Section((a.Time + b.Time) * 0.5f);
            if (!ValidCurvature(a) || !ValidCurvature(middle) || !ValidCurvature(b)) return false;
            float error = math.max(math.distance(middle.Left.xz, (a.Left.xz + b.Left.xz) * 0.5f),
                math.distance(middle.Right.xz, (a.Right.xz + b.Right.xz) * 0.5f));
            if (error <= SamplingError && math.distancesq(a.Center.xz, b.Center.xz) <= 1f &&
                math.dot(a.Direction, b.Direction) >= 0.9986f)
            {
                sections.Add(b);
                return true;
            }
            return depth < 8 && Subdivide(a, middle, sections, depth + 1) && Subdivide(middle, b, sections, depth + 1);
        }

        private bool ValidCurvature(MedianSection section) =>
            math.isfinite(section.Curvature) && math.abs(section.Curvature) * HalfWidth < 0.9f;

        internal static bool ValidStrip(List<MedianSection> sections)
        {
            if (sections.Count < 2) return false;
            float winding = math.sign(Cross(sections[0].Direction, sections[0].Across.xz));
            if (winding == 0f) return false;
            for (int i = 1; i < sections.Count; i++)
            {
                var a = sections[i - 1];
                var b = sections[i];
                if (!math.all(math.isfinite(a.Left)) || !math.all(math.isfinite(a.Right)) ||
                    !math.all(math.isfinite(b.Left)) || !math.all(math.isfinite(b.Right))) return false;
                if (Cross(b.Left.xz - a.Left.xz, a.Right.xz - a.Left.xz) * winding >= -0.00001f ||
                    Cross(b.Right.xz - a.Right.xz, b.Left.xz - a.Right.xz) * winding <= 0.00001f) return false;
                for (int j = 1; j < i; j++)
                {
                    var c = sections[j - 1];
                    var d = sections[j];
                    if (Intersects(a.Left.xz, b.Left.xz, c.Right.xz, d.Right.xz) ||
                        Intersects(a.Right.xz, b.Right.xz, c.Left.xz, d.Left.xz)) return false;
                    if (j + 1 < i && (Intersects(a.Left.xz, b.Left.xz, c.Left.xz, d.Left.xz) ||
                        Intersects(a.Right.xz, b.Right.xz, c.Right.xz, d.Right.xz))) return false;
                }
                var start = sections[0];
                var end = sections[sections.Count - 1];
                if (i > 1 && (Intersects(start.Left.xz, start.Right.xz, a.Left.xz, b.Left.xz) ||
                    Intersects(start.Left.xz, start.Right.xz, a.Right.xz, b.Right.xz))) return false;
                if (i + 1 < sections.Count && (Intersects(end.Left.xz, end.Right.xz, a.Left.xz, b.Left.xz) ||
                    Intersects(end.Left.xz, end.Right.xz, a.Right.xz, b.Right.xz))) return false;
            }
            return true;
        }

        internal static bool ClearsLane(List<MedianSection> sections, Bezier4x3 lane, float halfLaneWidth) =>
            MinimumClearance(sections, lane) >= math.max(0f, halfLaneWidth - JoinTolerance);

        internal static float MinimumClearance(List<MedianSection> sections, Bezier4x3 lane)
        {
            if (Contains(sections, lane.a.xz)) return 0f;
            return math.sqrt(LaneDistanceSq(sections, lane.xz, 0));
        }

        private static float LaneDistanceSq(List<MedianSection> sections, Bezier4x2 lane, int depth)
        {
            // A Bezier lies in its control hull. Split whenever that hull is
            // farther from the chord than the sampling tolerance.
            const float laneError = SamplingError * 0.5f;
            if (math.max(PointDistanceSq(lane.b, lane.a, lane.d), PointDistanceSq(lane.c, lane.a, lane.d)) >
                laneError * laneError)
            {
                if (depth >= 9) return 0f;
                MathUtils.Divide(lane, out var a, out var b, 0.5f);
                return math.min(LaneDistanceSq(sections, a, depth + 1), LaneDistanceSq(sections, b, depth + 1));
            }

            var start = sections[0];
            var end = sections[sections.Count - 1];
            float clearance = math.min(SegmentDistanceSq(lane.a, lane.d, start.Left.xz, start.Right.xz),
                SegmentDistanceSq(lane.a, lane.d, end.Left.xz, end.Right.xz));
            for (int i = 1; i < sections.Count && clearance > 0f; i++)
            {
                var a = sections[i - 1];
                var b = sections[i];
                clearance = math.min(clearance, SegmentDistanceSq(lane.a, lane.d, a.Left.xz, b.Left.xz));
                clearance = math.min(clearance, SegmentDistanceSq(lane.a, lane.d, a.Right.xz, b.Right.xz));
            }
            return clearance;
        }

        private static bool Contains(List<MedianSection> sections, float2 point)
        {
            bool inside = false;
            int last = sections.Count - 1;
            inside ^= RayCrosses(point, sections[0].Left.xz, sections[0].Right.xz);
            inside ^= RayCrosses(point, sections[last].Left.xz, sections[last].Right.xz);
            for (int i = 1; i <= last; i++)
            {
                inside ^= RayCrosses(point, sections[i - 1].Left.xz, sections[i].Left.xz);
                inside ^= RayCrosses(point, sections[i - 1].Right.xz, sections[i].Right.xz);
            }
            return inside;
        }

        private static bool RayCrosses(float2 point, float2 a, float2 b)
        {
            return (a.y > point.y) != (b.y > point.y) &&
                point.x < math.lerp(a.x, b.x, (point.y - a.y) / (b.y - a.y));
        }

        private static float SegmentDistanceSq(float2 a, float2 b, float2 c, float2 d)
        {
            if (Intersects(a, b, c, d)) return 0f;
            return math.cmin(new float4(PointDistanceSq(a, c, d), PointDistanceSq(b, c, d),
                PointDistanceSq(c, a, b), PointDistanceSq(d, a, b)));
        }

        private static float PointDistanceSq(float2 point, float2 a, float2 b)
        {
            float2 delta = b - a;
            float fraction = math.saturate(math.dot(point - a, delta) / math.max(0.00000001f, math.lengthsq(delta)));
            return math.distancesq(point, a + delta * fraction);
        }

        private static bool Intersects(float2 a, float2 b, float2 c, float2 d)
        {
            if (math.any(math.max(a, b) < math.min(c, d)) || math.any(math.max(c, d) < math.min(a, b))) return false;
            float2 ab = b - a;
            float2 cd = d - c;
            return Cross(ab, c - a) * Cross(ab, d - a) <= 0f && Cross(cd, a - c) * Cross(cd, b - c) <= 0f;
        }

        private static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;
    }
}
