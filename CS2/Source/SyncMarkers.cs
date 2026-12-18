using Unity.Mathematics;

namespace ConditionalMedians2
{
    // A junction composition's sync markers and the targets the fit gives
    // them. The markers say where the pieces' pavement edges lie across each
    // side of the road: on the left as a fraction of that side from its outer
    // edge (0) to the middle (1), on the right from the middle (0) to its outer
    // edge (1). The game pairs them with the markers of the road across the
    // junction to lay the junction's pavement.
    internal struct SyncMarkers
    {
        // The game treats markers closer than this as one marker.
        internal const float Snap = 0.00001f;

        private float4 left;
        private float4 right;
        private readonly float middleOffset;
        private readonly float2 widths;

        // No markers yet, as the game starts a composition's
        // (NetCompositionHelpers.CalculateSyncVertexOffsets, game 1.7.0f1).
        internal SyncMarkers(float width, float middleOffset)
        {
            left = new float4(0f, 0f, 0f, 1f);
            right = new float4(0f, 1f, 1f, 1f);
            this.middleOffset = middleOffset;
            widths = width * 0.5f + new float2(middleOffset, -middleOffset);
        }

        // A piece's vertex-match offset, this far across the road, on the side
        // its section names. The game fills a side's markers in this order and
        // sorts them when it completes them.
        internal void Add(float across, bool rightSide)
        {
            if (rightSide)
            {
                float marker = (across - middleOffset) / widths.y;
                if (right.z != 1f) right.w = marker;
                else if (right.y != 1f) right.z = marker;
                else right.y = marker;
            }
            else
            {
                float marker = (across - middleOffset) / widths.x + 1f;
                if (left.y != 0f) left.x = marker;
                else if (left.z != 0f) left.y = marker;
                else left.z = marker;
            }
        }

        // The markers, completed as the game completes them.
        internal void Read(out float4 left, out float4 right)
        {
            left = this.left;
            right = this.right;
            Complete(ref left, ref right);
        }

        // The game's last step: each side's markers are sorted; a side with
        // none of its own gets markers at a third and two thirds of the way
        // from its outer edge to its inner end, and a side with one gets
        // another halfway between it and the side's outer edge; markers closer
        // than Snap become one. Left out, a side with no markers of its own
        // stays (0,0,0,1) on the left or (0,1,1,1) on the right. The game reads
        // that as an outer band of no width and collapses the matching band of
        // the road across the junction (GeometrySystem.CalculateVertexSyncTarget):
        // both roads' outer pavement edges leave the junction's outline, and a
        // gap opens between them.
        internal static void Complete(ref float4 left, ref float4 right)
        {
            if (left.x > left.y) left.xy = left.yx;
            if (right.z > right.w) right.zw = right.wz;
            if (left.y > left.z) left.yz = left.zy;
            if (right.y > right.z) right.yz = right.zy;
            if (left.x > left.y) left.xy = left.yx;
            if (right.z > right.w) right.zw = right.wz;
            if (left.z <= left.x) left.z = math.lerp(left.x, left.w, 2f / 3f);
            if (right.y >= right.w) right.y = math.lerp(right.w, right.x, 2f / 3f);
            if (left.y <= left.x) left.y = math.lerp(left.x, left.z, 0.5f);
            if (right.z >= right.w) right.z = math.lerp(right.w, right.y, 0.5f);
            if (left.y < left.x + Snap) left.y = left.x;
            if (left.w < left.z + Snap) left.z = left.w;
            if (right.y < right.x + Snap) right.y = right.x;
            if (right.w < right.z + Snap) right.z = right.w;
        }

        // Each marker kept in its place across the road, measured in the two
        // halves that meet at a divider this far from the middle instead of in
        // the halves that meet at the road's middle.
        internal static void AtDivider(ref float4 left, ref float4 right, float width, float middleOffset, float dividerOffset)
        {
            float2 own = width * 0.5f + new float2(middleOffset, -middleOffset);
            float2 halves = width * 0.5f + new float2(dividerOffset, -dividerOffset);
            float4 leftAt = (left - 1f) * own.x + middleOffset;
            float4 rightAt = right * own.y + middleOffset;
            left = math.saturate(1f + (leftAt - dividerOffset) / halves.x);
            right = math.saturate((rightAt - dividerOffset) / halves.y);
        }

        // The divider's markers, at these fractions of the halves from its
        // center: the edge where the lane pavement begins on each side. A lane
        // marker inside the divider moves out to it.
        internal static void Curb(float4 syncLeft, float4 syncRight, float2 fractions, out float4 left, out float4 right)
        {
            float leftMarker = 1f - fractions.x;
            float rightMarker = fractions.y;
            left = math.select(syncLeft, leftMarker, syncLeft > leftMarker - Snap);
            right = math.select(syncRight, rightMarker, syncRight < rightMarker + Snap);
            left.w = leftMarker;
            right.x = rightMarker;
        }

        // The game's targets on a new inner rail: each keeps its distance from
        // the outer corner.
        internal static float4 Project(float4 targets, float3 corner, float3 oldJoin, float3 newJoin)
        {
            float2 direction = (newJoin - corner).xz;
            float ratio = math.dot((oldJoin - corner).xz, direction) / math.max(0.0001f, math.lengthsq(direction));
            return math.saturate(targets * ratio);
        }

        // A left half's targets: the projected ones up to the divider marker's
        // seam target. A lane marker that shares the divider marker's offset
        // shares its target.
        internal static float4 LeftTargets(float4 projected, float marker, float4 offsets)
        {
            float4 targets = math.select(math.min(marker, projected), marker, offsets >= offsets.w);
            targets.w = marker;
            return targets;
        }

        // A right half's targets, its projected ones measured from its outer
        // edge as the left half's are.
        internal static float4 RightTargets(float4 projected, float marker, float4 offsets)
        {
            float4 targets = math.select(1f - math.min(marker, projected), 1f - marker, offsets <= offsets.x);
            targets.x = 1f - marker;
            return targets;
        }
    }
}
