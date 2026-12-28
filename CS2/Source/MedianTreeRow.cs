using System.Collections.Generic;
using Colossal.Mathematics;
using Unity.Mathematics;

namespace ConditionalMedians2
{
    // The row of trees on a divided road's median, where it meets a closed
    // junction. The game lays each segment's row on its own: it divides the
    // segment's length evenly, near the road's spacing, and plants nothing
    // inside a junction. The gap between the two approaches' rows is divided
    // here the same way.
    internal static class MedianTreeRow
    {
        // No row is continued at a closer spacing, and no junction gets more trees.
        internal const float MinimumStep = 2f;
        internal const int MaximumTrees = 48;

        // The spacing the gap is divided near: the road's own where its tree
        // entry is known (x for the first approach, y for the second), else
        // the spacing measured between each approach's two trees nearest the
        // junction. 0 when neither is known.
        internal static float Step(float2 nominal, float2 measured)
        {
            float step = Mean(nominal);
            return step > 0f ? step : Mean(measured);
        }

        private static float Mean(float2 values)
        {
            bool first = values.x >= MinimumStep, second = values.y >= MinimumStep;
            if (first && second) return (values.x + values.y) * 0.5f;
            return first ? values.x : second ? values.y : 0f;
        }

        // The distances along the row at which trees are added. The anchors
        // are the trees that stand already, in order along the row. Each gap
        // between two of them gets as many trees as divide it nearest the
        // spacing, evenly spaced: the game's rule for a row between the two
        // ends of a segment.
        internal static void Fill(List<float> anchors, float step, List<float> slots)
        {
            slots.Clear();
            if (!(step >= MinimumStep)) return;
            for (int i = 1; i < anchors.Count; i++)
            {
                float from = anchors[i - 1];
                float gap = anchors[i] - from;
                if (!(gap > 0f)) continue;
                int count = (int)math.floor(gap / step + 0.5f) - 1;
                for (int j = 1; j <= count; j++)
                {
                    if (slots.Count >= MaximumTrees) return;
                    slots.Add(from + gap * j / (count + 1));
                }
            }
        }

        // The line the row follows: curve pieces laid end to end, each running
        // the way the course does. Distances are measured over the ground.
        internal sealed class Course
        {
            private readonly List<Bezier4x3> pieces = new List<Bezier4x3>();
            private readonly List<float> starts = new List<float>();
            // How far each piece's controls lie from its chord. No point of
            // the piece lies further from the chord than that.
            private readonly List<float> sags = new List<float>();

            internal float Length { get; private set; }

            internal void Clear()
            {
                pieces.Clear();
                starts.Clear();
                sags.Clear();
                Length = 0f;
            }

            internal void Add(Bezier4x3 piece)
            {
                pieces.Add(piece);
                starts.Add(Length);
                Length += MathUtils.Length(piece.xz);
                var chord = new Line2.Segment(piece.a.xz, piece.d.xz);
                sags.Add(math.max(MathUtils.Distance(chord, piece.b.xz, out _), MathUtils.Distance(chord, piece.c.xz, out _)));
            }

            // The point at a distance along the course, and the level
            // direction the course runs in there.
            internal float3 Position(float distance, out float2 heading)
            {
                int index = 0;
                for (int i = pieces.Count - 1; i > 0; i--)
                    if (distance >= starts[i])
                    {
                        index = i;
                        break;
                    }
                var piece = pieces[index];
                float t = Parameter(piece, distance - starts[index]);
                heading = Heading(piece, t);
                return MathUtils.Position(piece, t);
            }

            // The curve parameter at a distance along a piece, measured the
            // way Locate measures it.
            private static float Parameter(Bezier4x3 piece, float distance)
            {
                if (distance <= 0f) return 0f;
                float low = 0f, high = 1f;
                if (MathUtils.Length(piece.xz) <= distance) return 1f;
                for (int i = 0; i < 24; i++)
                {
                    float middle = (low + high) * 0.5f;
                    if (MathUtils.Length(piece.xz, new Bounds1(0f, middle)) < distance) low = middle;
                    else high = middle;
                }
                return (low + high) * 0.5f;
            }

            private static float2 Heading(Bezier4x3 piece, float t)
            {
                float2 heading = math.normalizesafe(MathUtils.Tangent(piece, t).xz);
                // A curve whose controls coincide at an end has no tangent there.
                if (math.lengthsq(heading) < 0.5f)
                    heading = math.normalizesafe(MathUtils.Position(piece, math.min(1f, t + 0.02f)).xz -
                        MathUtils.Position(piece, math.max(0f, t - 0.02f)).xz, new float2(0f, 1f));
                return heading;
            }

            // Where a point lies beside the pieces first to last: the distance
            // along the course of the nearest point on them, and how far the
            // point lies to the right of the course there.
            internal bool Locate(float3 point, int first, int last, out float distance, out float lateral) =>
                Locate(point, first, last, float.MaxValue, out distance, out lateral);

            // The same for a point within reach of the pieces; false for one
            // further away. A piece whose chord already lies too far from the
            // point is not searched.
            internal bool Locate(float3 point, int first, int last, float reach, out float distance, out float lateral)
            {
                distance = 0f;
                lateral = 0f;
                float best = float.MaxValue;
                for (int i = math.max(first, 0); i <= last && i < pieces.Count; i++)
                {
                    var piece = pieces[i];
                    if (reach < float.MaxValue &&
                        MathUtils.Distance(new Line2.Segment(piece.a.xz, piece.d.xz), point.xz, out _) - sags[i] > reach) continue;
                    float away = MathUtils.Distance(piece.xz, point.xz, out float t);
                    if (away >= best || away > reach) continue;
                    best = away;
                    distance = starts[i] + MathUtils.Length(piece.xz, new Bounds1(0f, t));
                    float2 heading = Heading(piece, t);
                    float2 offset = point.xz - MathUtils.Position(piece, t).xz;
                    lateral = offset.x * heading.y - offset.y * heading.x;
                }
                return best < float.MaxValue;
            }
        }
    }
}
