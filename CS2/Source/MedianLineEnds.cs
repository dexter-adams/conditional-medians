using Unity.Mathematics;

namespace ConditionalMedians2
{
    // Where an edge line beside a median ends, against the road's end as the
    // game cut it. Stations run outward along the road from the median's end,
    // which lies on the road's end, negative inside the junction. Where a road
    // merges beside the approach at a shallow angle, the game cuts the
    // approach's end on a slant: a line on one side of the median ends further
    // into the junction, and the line on the other side ends as far before it.
    internal static class MedianLineEnds
    {
        // How far before the road's end a line may stop and still be the one
        // that reaches the junction.
        internal const float MaximumGap = 4.0f;

        // How far the road's end runs along the road (outward) per meter across
        // it, toward the left of outward: zero at a square end. Measured
        // between the ends of the road's two outer edges, which lie on the cut,
        // and kept within the steepest slant the median follows.
        internal static float Slope(float2 left, float2 right, float2 outward)
        {
            float2 cut = left - right;
            float across = math.dot(cut, new float2(-outward.y, outward.x));
            if (math.abs(across) < 1f) return 0f;
            return math.clamp(math.dot(cut, outward) / across, -MedianRibbon.SteepestSlant, MedianRibbon.SteepestSlant);
        }

        // The station where the road's end crosses a line this far across, in
        // the slope's own sense. An end that runs no more than MedianRibbon's
        // tolerance along the road over this width counts as square, so a line
        // is then measured from the median's end as it always was. For a
        // divider the width is its half width, as MedianRibbon reads the end;
        // a painted median has no ribbon, and its lines are judged by their
        // own distance from the middle.
        internal static float RoadEnd(float slope, float lateral, float width) =>
            math.abs(slope) * width <= MedianRibbon.SeamSkewTolerance ? 0f : slope * lateral;

        // The width RoadEnd judges a line's road end by.
        internal static float SquareWidth(bool painted, float halfWidth, float lateral) =>
            painted ? math.max(halfWidth, math.abs(lateral)) : halfWidth;

        // Whether a line that ends at this station ends at the road's end: up to
        // the gap before it, or up to a meter, and as much again as the line lies
        // off the middle, past it. The game ends the lane lines a little off the
        // cut at a slanted end (1.6 m further on each side, 3.5 m off the
        // middle, on one logged junction).
        internal static bool EndsAtRoadEnd(float reach, float lateral, float roadEnd)
        {
            float behind = reach - roadEnd;
            return behind >= -1f - math.abs(lateral) && behind <= MaximumGap;
        }

        // Whether a line ends at the road's end or before it, rather than
        // further in, which only stands in for one that does.
        internal static bool AtOrBefore(float reach, float roadEnd) => reach - roadEnd >= -1f;
    }
}
