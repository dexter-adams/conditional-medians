using System.Collections.Generic;
using System.Text;
using Colossal.Entities;
using Colossal.Mathematics;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.SceneFlow;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Damaged = Game.Objects.Damaged;
using Decoration = Game.Objects.Decoration;
using Hidden = Game.Tools.Hidden;
using ObjectElevation = Game.Objects.Elevation;
using ObjectTransform = Game.Objects.Transform;
using OnFire = Game.Events.OnFire;
using Secondary = Game.Objects.Secondary;
using SubLane = Game.Net.SubLane;
using SubObject = Game.Objects.SubObject;
using Temp = Game.Tools.Temp;
using Tree = Game.Objects.Tree;

namespace ConditionalMedians2
{
    // Marks the trees this mod plants on the medians of closed junctions.
    // Each names its junction as its owner, which keeps the game from hiding
    // it as a tree that stands on a road, but is not listed among the
    // junction's own objects, so the game's object updates neither move nor
    // delete it. They are never saved.
    public struct MedianTree : IComponentData, IEmptySerializable
    {
    }

    // Continues the row of trees on a divided road's median through each
    // junction whose closed median is drawn. The game plants a row on every
    // segment and nothing inside a junction, so a closed junction leaves a
    // gap in the row. The trees that stand nearest the junction on its two
    // approaches are found, and the stretch between them is planted at the
    // road's spacing with trees like them.
    //
    // Runs in Modification5: after the game has laid the frame's own rows
    // through ModificationBarrier4B, and before the game collects the frame's
    // new and moved objects. A tree planted here is therefore indexed and
    // drawn in the same frame, and put through the game's check for objects
    // that stand in something else's way (an overpass above the junction
    // hides it, as it hides the road's own trees). The game lists a road's
    // new trees later in this phase, so a junction that changed is read one
    // frame later.
    public sealed partial class MedianTreeSystem : GameSystemBase
    {
        // How often a junction's planted trees are brought in step with the
        // trees they follow, and how often a junction nothing changed at is
        // read in full again (a multiple of the first).
        private const uint CheckInterval = 8;
        private const uint FullInterval = 256;
        // How much further than the divider's half width a tree may stand
        // from the divider's line and still be looked at.
        private const float SearchMargin = 0.5f;
        // How far the junction's center line may start from a median end, or
        // its two halves end from each other, and still be followed.
        private const float JoinSlack = 0.5f;
        // Kept clear on either side of a footpath across the median.
        private const float PathClearance = 0.75f;
        // Kept clear around a pole, sign or lamp of the junction or its roads
        // that stands on the median, where it rises more than ObstacleHeight
        // above a tree's foot.
        private const float ObstacleClearance = 1.25f;
        private const float ObstacleHeight = 0.5f;
        // The pieces of the course: the first approach's two halves, the
        // junction's two halves, the second approach's two halves.
        private const int FirstFrom = 0, FirstTo = 1, InsideFrom = 2, InsideTo = 3, SecondFrom = 4, SecondTo = 5;

        private MedianSystem medians;
        private MedianLineSystem lines;
        private AlignMedianSystem alignment;
        private PrefabSystem prefabs;
        private EntityQuery tagged;
        private EntityQuery disabled;
        private EntityQuery burning;
        private readonly Dictionary<Entity, Junction> rows = new Dictionary<Entity, Junction>();
        private readonly HashSet<Entity> tracked = new HashSet<Entity>();
        private readonly List<Entity> scratch = new List<Entity>();
        private readonly List<Entity> pending = new List<Entity>();
        private readonly MedianTreeRow.Course course = new MedianTreeRow.Course();
        private readonly List<float> anchors = new List<float>();
        private readonly List<float> slots = new List<float>();
        private readonly List<Planted> desired = new List<Planted>();
        private readonly List<Footpath> footpaths = new List<Footpath>();
        private readonly List<Obstacle> obstacles = new List<Obstacle>();
        private readonly Dictionary<Entity, bool> treePrefabs = new Dictionary<Entity, bool>();
        private readonly StringBuilder detail = new StringBuilder();
        private bool sweep = true;
        private bool warned;
        private uint frame;

        private sealed class Junction
        {
            internal readonly List<Planted> Trees = new List<Planted>();
            // The frame at which the row is read again after the junction or
            // one of its roads changed; 0 while none is due.
            internal uint Due;
            // The signature of the reading last written to the log.
            internal uint Reported;
            // What the last full reading saw: the two roads, how many objects
            // each of them and the junction listed, whether the junction's
            // center line was the fitted one, and each approach's nearest
            // tree with its place. While these hold, the row is not read again.
            internal Entity FirstRoad;
            internal Entity SecondRoad;
            internal int3 Objects;
            internal bool Fitted;
            internal Entity NearFirst;
            internal Entity NearSecond;
            internal float3 FirstAt;
            internal float3 SecondAt;
        }

        private struct Planted
        {
            internal Entity Entity;
            internal Entity Prefab;
            // The approach's tree it is planted like.
            internal Entity Like;
            internal ObjectTransform Transform;
        }

        // An approach: its divider's center line in two pieces that run away
        // from the junction (Near starts at the median's end), the center line
        // of its half of the junction, and the road's spacing for median trees.
        private struct Arm
        {
            internal Entity Edge;
            internal float HalfWidth;
            internal Bezier4x3 Near;
            internal Bezier4x3 Far;
            internal Bezier4x3 Inside;
            internal float Spacing;
        }

        // The tree of an approach's row that stands nearest the junction.
        private struct Nearest
        {
            internal Entity Tree;
            internal float3 Position;
            internal int Count;
            internal float Station;
            internal float Lateral;
            // The distance to the row's next tree, 0 when it has none.
            internal float Step;
        }

        private struct Footpath
        {
            internal Bezier4x3 Curve;
            internal float Reach;
        }

        // One of the junction's own objects: where it stands and how high it reaches.
        private struct Obstacle
        {
            internal float3 Position;
            internal float Top;
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            medians = World.GetOrCreateSystemManaged<MedianSystem>();
            lines = World.GetOrCreateSystemManaged<MedianLineSystem>();
            alignment = World.GetOrCreateSystemManaged<AlignMedianSystem>();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            tagged = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<MedianTree>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            disabled = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<MedianTree>(), ComponentType.ReadOnly<Disabled>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            burning = GetEntityQuery(ComponentType.ReadOnly<OnFire>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            // The game clears every city entity on load except disabled ones.
            if (!disabled.IsEmptyIgnoreFilter) EntityManager.RemoveComponent<Disabled>(disabled);
            rows.Clear();
            tracked.Clear();
            treePrefabs.Clear();
            sweep = true;
        }

        protected override void OnUpdate()
        {
            var game = GameManager.instance;
            if (game == null || game.gameMode != GameMode.Game || game.isGameLoading) return;
            frame++;
            // A save hides the trees only while it writes the city.
            if (!disabled.IsEmptyIgnoreFilter) EntityManager.RemoveComponent<Disabled>(disabled);
            if (sweep || (frame & 255u) == 0) Sweep();
            bool allowed = lines.CanDraw;
            if (!allowed && !warned)
            {
                warned = true;
                Mod.Log.Warn("Median trees are not continued through closed junctions: this game version's save " +
                    "would keep them in the city.");
            }

            // A tree names its junction as its owner, and nothing in the game
            // removes it with the junction: it goes in the same frame here.
            scratch.Clear();
            foreach (var node in rows.Keys)
                if (!allowed || !MedianDiagnostics.Trees || !Alive(node) || !medians.DrawsMedian(node) ||
                    !medians.ActiveJunctions.TryGetValue(node, out var geometry) || geometry.Painted)
                    scratch.Add(node);
            foreach (var node in scratch) Remove(node);
            if (!allowed || !MedianDiagnostics.Trees) return;

            pending.Clear();
            foreach (var pair in medians.ActiveJunctions)
            {
                Entity node = pair.Key;
                if (pair.Value.Painted || !medians.DrawsMedian(node) || !Alive(node)) continue;
                if (!rows.TryGetValue(node, out var junction))
                {
                    junction = new Junction { Due = frame };
                    rows[node] = junction;
                }
                if (Touched(node)) junction.Due = frame + 1;
                else if ((junction.Due != 0 && junction.Due <= frame) || (frame + (uint)node.Index) % CheckInterval == 0)
                    pending.Add(node);
            }
            foreach (var node in pending) Build(node, rows[node]);
            foreach (var pair in rows) MirrorHidden(pair.Key, pair.Value);
        }

        private bool Alive(Entity entity) => EntityManager.Exists(entity) && !EntityManager.HasComponent<Deleted>(entity);

        // Whether the game is laying the junction or one of its two roads
        // again in this frame. Its lists of their objects are a frame behind.
        private bool Touched(Entity node)
        {
            if (EntityManager.HasComponent<Updated>(node)) return true;
            return EntityManager.TryGetComponent<ClosedMedian>(node, out var placement) &&
                (EntityManager.HasComponent<Updated>(placement.FirstRoad) || EntityManager.HasComponent<Updated>(placement.SecondRoad));
        }

        // Deletes trees this session does not hold, such as any that reached
        // a save another way. The game lists a loaded tree among its owner's
        // objects, and has already tidied this frame's deletions out of
        // those lists when this runs: the tree is taken off the list here,
        // or the list would keep naming an entity that no longer exists.
        private void Sweep()
        {
            sweep = false;
            int removed = 0;
            using (var entities = tagged.ToEntityArray(Allocator.Temp))
                foreach (var entity in entities)
                {
                    if (tracked.Contains(entity)) continue;
                    if (EntityManager.TryGetComponent<Owner>(entity, out var holder) && EntityManager.HasBuffer<SubObject>(holder.m_Owner))
                    {
                        var listed = EntityManager.GetBuffer<SubObject>(holder.m_Owner);
                        for (int i = listed.Length - 1; i >= 0; i--)
                            if (listed[i].m_SubObject == entity) listed.RemoveAt(i);
                    }
                    EntityManager.AddComponent<Deleted>(entity);
                    removed++;
                }
            if (removed > 0) Mod.Log.Warn($"Removed {removed} median tree(s) that were not planted this session, such as trees kept in a save.");
        }

        private void Build(Entity node, Junction junction)
        {
            bool due = junction.Due != 0;
            junction.Due = 0;
            // A junction whose roads list the objects they did, with the same
            // trees nearest it, keeps its row: only the trees' age is brought
            // in step. Whatever that misses, such as a tree further along
            // shown again after an overpass is removed, the full reading
            // every FullInterval frames picks up.
            if (!due && (frame + (uint)node.Index) % FullInterval != 0 && Settled(node, junction))
            {
                foreach (var tree in junction.Trees)
                    if (Match(tree.Entity, tree.Like, false)) EntityManager.AddComponent<BatchesUpdated>(tree.Entity);
                return;
            }
            desired.Clear();
            var outcome = Plan(node);
            Apply(node, junction);
            Remember(node, junction, outcome);
            uint signature = outcome.Signature(desired.Count);
            if (signature == junction.Reported) return;
            junction.Reported = signature;
            Report(node, outcome);
        }

        private void Remember(Entity node, Junction junction, Outcome outcome)
        {
            EntityManager.TryGetComponent<ClosedMedian>(node, out var placement);
            junction.FirstRoad = placement.FirstRoad;
            junction.SecondRoad = placement.SecondRoad;
            junction.Objects = new int3(Listed(placement.FirstRoad), Listed(placement.SecondRoad), Listed(node));
            junction.Fitted = alignment.HasFit(node);
            junction.NearFirst = outcome.First.Tree;
            junction.NearSecond = outcome.Second.Tree;
            junction.FirstAt = outcome.First.Position;
            junction.SecondAt = outcome.Second.Position;
        }

        // Whether everything the last full reading went by still holds.
        private bool Settled(Entity node, Junction junction)
        {
            if (!EntityManager.TryGetComponent<ClosedMedian>(node, out var placement) ||
                placement.FirstRoad != junction.FirstRoad || placement.SecondRoad != junction.SecondRoad ||
                alignment.HasFit(node) != junction.Fitted ||
                math.any(new int3(Listed(placement.FirstRoad), Listed(placement.SecondRoad), Listed(node)) != junction.Objects) ||
                !Stands(junction.NearFirst, placement.FirstRoad, junction.FirstAt) ||
                !Stands(junction.NearSecond, placement.SecondRoad, junction.SecondAt)) return false;
            foreach (var tree in junction.Trees)
                if (!Alive(tree.Entity)) return false;
            return true;
        }

        private int Listed(Entity owner) =>
            EntityManager.HasBuffer<SubObject>(owner) ? EntityManager.GetBuffer<SubObject>(owner, true).Length : -1;

        // Whether an approach's nearest tree is still the row tree it was, where it was.
        private bool Stands(Entity tree, Entity owner, float3 at) => tree == Entity.Null ||
            (IsRowTree(tree, owner) && math.distancesq(EntityManager.GetComponentData<ObjectTransform>(tree).m_Position, at) < 0.0001f);

        private void Report(Entity node, Outcome outcome)
        {
            switch (outcome.Kind)
            {
                case Outcome.OneRow:
                    Mod.Log.Info($"Median trees at junction {node.Index}: none added, only the " +
                        $"{(outcome.First.Count == 0 ? "second" : "first")} approach has a row of trees on its median.");
                    break;
                case Outcome.NoSpacing:
                    Mod.Log.Info($"Median trees at junction {node.Index}: none added, the spacing of the approaches' rows is not known.");
                    break;
                case Outcome.Planted:
                    Mod.Log.Info($"Median trees at junction {node.Index}: {desired.Count} added over the {outcome.Span:F1} m between the " +
                        $"approaches' nearest trees (road spacing {outcome.Step:F1} m; rows of {outcome.First.Count} and " +
                        $"{outcome.Second.Count} tree(s))" +
                        (outcome.Own > 0 ? $"; {outcome.Own} the game planted on the junction kept" : "") +
                        (outcome.Skipped > 0 ? $"; {outcome.Skipped} left out at a footpath across the median" : "") +
                        (outcome.Blocked > 0 ? $"; {outcome.Blocked} left out where a pole, sign or lamp stands on the median" : "") + ".");
                    break;
                default:
                    return;
            }
            if (!MedianDiagnostics.Enabled || !EntityManager.TryGetComponent<ClosedMedian>(node, out var placement)) return;
            Mod.Log.Info($"DIAG trees junction {node.Index}: course " +
                $"{(outcome.Fitted ? "follows the junction's center line" : "joins the median ends")}; first row nearest at " +
                $"{outcome.First.Station:F2} step {outcome.First.Step:F2} lateral {outcome.First.Lateral:F2}, second row nearest at " +
                $"{outcome.Second.Station:F2} step {outcome.Second.Step:F2} lateral {outcome.Second.Lateral:F2}; rise " +
                $"{outcome.Rise.x:F2}/{outcome.Rise.y:F2}; entries{Entries(placement.FirstRoad)} |{Entries(placement.SecondRoad)}");
        }

        // What a reading of a junction came to.
        private struct Outcome
        {
            internal const int NoRows = 0, OneRow = 1, NoSpacing = 2, Planted = 3;
            internal int Kind;
            internal bool Fitted;
            internal int Own;
            internal int Skipped;
            internal int Blocked;
            internal float Span;
            internal float Step;
            internal float2 Rise;
            internal Nearest First;
            internal Nearest Second;

            // Changes when the report would read differently. 0 for a junction
            // whose roads have no trees on their median: nothing is reported.
            internal uint Signature(int count) => Kind == NoRows ? 0u : math.hash(new int4x2(
                new int4(Kind, count, Own, Skipped | (Blocked << 8)),
                new int4((int)math.round(Span * 10f), (int)math.round(Step * 10f), First.Count, Second.Count))) | 1u;
        }

        // Fills the list of trees the junction should have.
        private Outcome Plan(Entity node)
        {
            var outcome = default(Outcome);
            if (!EntityManager.TryGetComponent<ClosedMedian>(node, out var placement) ||
                !ReadArm(node, placement.FirstRoad, out var first) || !ReadArm(node, placement.SecondRoad, out var second))
                return outcome;

            // The course runs up the first approach to the junction, through
            // it, and down the second approach.
            course.Clear();
            course.Add(MathUtils.Invert(first.Far));
            course.Add(MathUtils.Invert(first.Near));
            float3 from = first.Near.a, to = second.Near.a;
            // Until the divider's fit is written, the junction's center line
            // is the game's own, which leaves the median at a T-junction.
            bool fitted = alignment.HasFit(node) && math.distance(first.Inside.a.xz, from.xz) <= JoinSlack &&
                math.distance(second.Inside.a.xz, to.xz) <= JoinSlack &&
                math.distance(first.Inside.d.xz, second.Inside.d.xz) <= JoinSlack;
            if (fitted)
            {
                course.Add(first.Inside);
                course.Add(MathUtils.Invert(second.Inside));
            }
            else
            {
                // The junction's own center line is not the divider's: join
                // the two median ends along the roads' directions instead.
                float3 leave = -math.normalizesafe(MathUtils.StartTangent(first.Near), new float3(0f, 0f, 1f));
                float3 arrive = math.normalizesafe(MathUtils.StartTangent(second.Near), leave);
                MathUtils.Divide(NetUtils.FitCurve(from, leave, arrive, to), out var near, out var far, 0.5f);
                course.Add(near);
                course.Add(far);
            }
            course.Add(second.Near);
            course.Add(second.Far);
            float half = math.max(first.HalfWidth, second.HalfWidth);

            var a = FindNearest(first.Edge, FirstFrom, FirstTo, half, true);
            var b = FindNearest(second.Edge, SecondFrom, SecondTo, half, false);
            outcome.Fitted = fitted;
            outcome.First = a;
            outcome.Second = b;
            if (a.Count == 0 && b.Count == 0) return outcome;
            outcome.Kind = Outcome.OneRow;
            if (a.Count == 0 || b.Count == 0) return outcome;
            float span = b.Station - a.Station;
            float step = MedianTreeRow.Step(new float2(first.Spacing, second.Spacing), new float2(a.Step, b.Step));
            outcome.Kind = Outcome.NoSpacing;
            if (step <= 0f || !(span > 0f)) return outcome;
            outcome.Kind = Outcome.Planted;
            outcome.Span = span;
            outcome.Step = step;

            // Trees the game itself planted on the junction's median stay and
            // take their place in the row.
            anchors.Clear();
            anchors.Add(a.Station);
            outcome.Own = ReadOwn(node, half, a.Station, b.Station);
            anchors.Add(b.Station);
            anchors.Sort();
            MedianTreeRow.Fill(anchors, step, slots);

            ReadFootpaths(node);
            ReadObstacles(node, first.Edge, second.Edge);
            var likeFirst = Template(a, out float2 firstHeading, out float firstRise);
            var likeSecond = Template(b, out float2 secondHeading, out float secondRise);
            outcome.Rise = new float2(firstRise, secondRise);
            foreach (float slot in slots)
            {
                float share = (slot - a.Station) / span;
                float3 position = course.Position(slot, out float2 heading);
                position.xz += new float2(heading.y, -heading.x) * math.lerp(a.Lateral, b.Lateral, share);
                if (OnFootpath(position))
                {
                    outcome.Skipped++;
                    continue;
                }
                position.y += math.lerp(firstRise, secondRise, share);
                if (Blocked(position))
                {
                    outcome.Blocked++;
                    continue;
                }
                bool nearFirst = share <= 0.5f;
                var like = nearFirst ? likeFirst : likeSecond;
                if (like.Prefab == Entity.Null) continue;
                float2 was = nearFirst ? firstHeading : secondHeading;
                float turn = math.atan2(heading.x, heading.y) - math.atan2(was.x, was.y);
                like.Transform = new ObjectTransform(position, math.normalize(math.mul(quaternion.RotateY(turn), like.Transform.m_Rotation)));
                desired.Add(like);
            }
            return outcome;
        }

        private bool ReadArm(Entity node, Entity edge, out Arm arm)
        {
            arm = default;
            if (!Alive(edge) || !EntityManager.TryGetComponent<Edge>(edge, out var ends) ||
                !EntityManager.TryGetComponent<Composition>(edge, out var composition) ||
                !EntityManager.TryGetComponent<EdgeGeometry>(edge, out var geometry) ||
                !EntityManager.TryGetComponent<NetCompositionData>(composition.m_Edge, out var data) ||
                !EntityManager.HasBuffer<NetCompositionPiece>(composition.m_Edge)) return false;
            bool starts = ends.m_Start == node;
            if (!starts && ends.m_End != node) return false;
            Bezier4x3 inside;
            if (starts)
            {
                if (!EntityManager.TryGetComponent<StartNodeGeometry>(edge, out var start)) return false;
                inside = start.m_Geometry.m_Middle;
            }
            else
            {
                if (!EntityManager.TryGetComponent<EndNodeGeometry>(edge, out var end)) return false;
                inside = end.m_Geometry.m_Middle;
            }
            foreach (var piece in EntityManager.GetBuffer<NetCompositionPiece>(composition.m_Edge, true))
            {
                if (!medians.IsDivider(piece)) continue;
                // Where the game puts an object of this piece across the road.
                float fraction = 0.5f + piece.m_Offset.x / math.max(1f, data.m_Width);
                var startLine = MathUtils.Lerp(geometry.m_Start.m_Left, geometry.m_Start.m_Right, fraction);
                var endLine = MathUtils.Lerp(geometry.m_End.m_Left, geometry.m_End.m_Right, fraction);
                arm = new Arm
                {
                    Edge = edge,
                    HalfWidth = piece.m_Size.x * 0.5f,
                    Near = starts ? startLine : MathUtils.Invert(endLine),
                    Far = starts ? endLine : MathUtils.Invert(startLine),
                    Inside = inside
                };
                if (EntityManager.HasBuffer<NetCompositionObject>(composition.m_Edge))
                    foreach (var entry in EntityManager.GetBuffer<NetCompositionObject>(composition.m_Edge, true))
                        if (entry.m_Spacing >= MedianTreeRow.MinimumStep && math.abs(entry.m_Position.x - piece.m_Offset.x) <= arm.HalfWidth &&
                            IsTree(entry.m_Prefab))
                        {
                            arm.Spacing = entry.m_Spacing;
                            break;
                        }
                return true;
            }
            return false;
        }

        // Whether a road places a tree with this prefab: a tree, or a
        // placeholder the game fills with one.
        private bool IsTree(Entity prefab)
        {
            if (treePrefabs.TryGetValue(prefab, out bool tree)) return tree;
            tree = EntityManager.HasComponent<TreeData>(prefab);
            if (!tree && EntityManager.HasBuffer<PlaceholderObjectElement>(prefab))
                foreach (var choice in EntityManager.GetBuffer<PlaceholderObjectElement>(prefab, true))
                    if (EntityManager.HasComponent<TreeData>(choice.m_Object))
                    {
                        tree = true;
                        break;
                    }
            treePrefabs[prefab] = tree;
            return tree;
        }

        // A tree the game planted for a road or junction and shows.
        private bool IsRowTree(Entity tree, Entity owner) =>
            EntityManager.HasComponent<Tree>(tree) && EntityManager.HasComponent<Secondary>(tree) &&
            EntityManager.HasComponent<ObjectTransform>(tree) && EntityManager.HasComponent<PrefabRef>(tree) &&
            !EntityManager.HasComponent<Deleted>(tree) && !EntityManager.HasComponent<Temp>(tree) &&
            !EntityManager.HasComponent<Overridden>(tree) && !EntityManager.HasComponent<MedianTree>(tree) &&
            EntityManager.TryGetComponent<Owner>(tree, out var holder) && holder.m_Owner == owner;

        // The tree on an approach's median that stands nearest the junction:
        // the last along the course on the first approach, the first on the second.
        private Nearest FindNearest(Entity edge, int from, int to, float half, bool last)
        {
            var nearest = default(Nearest);
            if (!EntityManager.HasBuffer<SubObject>(edge)) return nearest;
            float next = 0f;
            foreach (var item in EntityManager.GetBuffer<SubObject>(edge, true))
            {
                Entity tree = item.m_SubObject;
                // A road's sidewalk rows are among its objects too: only a
                // tree near the divider's line is located on it.
                if (!EntityManager.HasComponent<Tree>(tree) || !EntityManager.TryGetComponent<ObjectTransform>(tree, out var transform) ||
                    !course.Locate(transform.m_Position, from, to, half + SearchMargin, out float station, out float lateral) ||
                    math.abs(lateral) > half || !IsRowTree(tree, edge)) continue;
                nearest.Count++;
                if (nearest.Count == 1 || (last ? station > nearest.Station : station < nearest.Station))
                {
                    next = nearest.Station;
                    nearest.Tree = tree;
                    nearest.Position = transform.m_Position;
                    nearest.Station = station;
                    nearest.Lateral = lateral;
                }
                else if (nearest.Count == 2 || (last ? station > next : station < next)) next = station;
            }
            if (nearest.Count >= 2) nearest.Step = math.abs(nearest.Station - next);
            return nearest;
        }

        // Adds the trees the game planted on the junction's own median,
        // between the two approaches' nearest trees. Returns how many.
        private int ReadOwn(Entity node, float half, float after, float before)
        {
            if (!EntityManager.HasBuffer<SubObject>(node)) return 0;
            int count = 0;
            foreach (var item in EntityManager.GetBuffer<SubObject>(node, true))
            {
                Entity tree = item.m_SubObject;
                if (!EntityManager.HasComponent<Tree>(tree) || !EntityManager.TryGetComponent<ObjectTransform>(tree, out var transform) ||
                    !course.Locate(transform.m_Position, InsideFrom, InsideTo, half + SearchMargin, out float station, out float lateral) ||
                    math.abs(lateral) > half || station <= after + 0.1f || station >= before - 0.1f || !IsRowTree(tree, node)) continue;
                anchors.Add(station);
                count++;
            }
            return count;
        }

        // What a new tree copies from an approach's nearest tree: its prefab
        // and turn, the direction of the course at it and its height above
        // the course.
        private Planted Template(Nearest nearest, out float2 heading, out float rise)
        {
            var transform = EntityManager.GetComponentData<ObjectTransform>(nearest.Tree);
            float3 foot = course.Position(nearest.Station, out heading);
            rise = transform.m_Position.y - foot.y;
            Entity prefab = EntityManager.GetComponentData<PrefabRef>(nearest.Tree).m_Prefab;
            bool creatable = EntityManager.TryGetComponent<ObjectData>(prefab, out var data) && data.m_Archetype.Valid;
            return new Planted { Prefab = creatable ? prefab : Entity.Null, Like = nearest.Tree, Transform = transform };
        }

        // The junction's footpaths: its crosswalks and the paths that join
        // them over the closed median.
        private void ReadFootpaths(Entity node)
        {
            footpaths.Clear();
            if (!EntityManager.HasBuffer<SubLane>(node)) return;
            foreach (var item in EntityManager.GetBuffer<SubLane>(node, true))
            {
                Entity lane = item.m_SubLane;
                if (!EntityManager.HasComponent<Game.Net.PedestrianLane>(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                    EntityManager.HasComponent<Temp>(lane) || !EntityManager.TryGetComponent<Curve>(lane, out var curve)) continue;
                float width = EntityManager.TryGetComponent<PrefabRef>(lane, out var prefab) &&
                    EntityManager.TryGetComponent<NetLaneData>(prefab.m_Prefab, out var data) ? data.m_Width : 2f;
                footpaths.Add(new Footpath { Curve = curve.m_Bezier, Reach = width * 0.5f + PathClearance });
            }
        }

        private bool OnFootpath(float3 position)
        {
            foreach (var path in footpaths)
                if (MathUtils.Distance(path.Curve.xz, position.xz, out _) < path.Reach) return true;
            return false;
        }

        // The objects of the junction and of its two closed roads other than
        // trees, such as a signal pole or a sign on the median's end, or a
        // lamp on an approach's median. The game never hides an object of a
        // junction or of its roads for standing in the place of another, so
        // a tree is not planted where one of them stands. What stays below
        // the median's surface, such as a pillar under an elevated junction,
        // is not in a tree's way.
        private void ReadObstacles(Entity node, Entity first, Entity second)
        {
            obstacles.Clear();
            AddObstacles(node);
            AddObstacles(first);
            AddObstacles(second);
        }

        private void AddObstacles(Entity owner)
        {
            if (!EntityManager.HasBuffer<SubObject>(owner)) return;
            foreach (var item in EntityManager.GetBuffer<SubObject>(owner, true))
            {
                Entity thing = item.m_SubObject;
                if (EntityManager.HasComponent<Tree>(thing) || EntityManager.HasComponent<Deleted>(thing) ||
                    EntityManager.HasComponent<Temp>(thing) || EntityManager.HasComponent<Overridden>(thing) ||
                    !EntityManager.TryGetComponent<ObjectTransform>(thing, out var transform) ||
                    !EntityManager.TryGetComponent<PrefabRef>(thing, out var prefab) ||
                    !EntityManager.TryGetComponent<ObjectGeometryData>(prefab.m_Prefab, out var shape)) continue;
                // Only what is solid: no marker, and nothing made of decals
                // alone. A pole of a power line or a catenary counts too;
                // buried pipes and cables stay below the height in Blocked.
                if ((shape.m_Flags & Game.Objects.GeometryFlags.Physical) == 0 ||
                    (shape.m_Flags & (Game.Objects.GeometryFlags.WalkThrough | Game.Objects.GeometryFlags.Marker)) != 0) continue;
                obstacles.Add(new Obstacle { Position = transform.m_Position, Top = transform.m_Position.y + shape.m_Bounds.max.y });
            }
        }

        private bool Blocked(float3 foot)
        {
            foreach (var thing in obstacles)
                if (thing.Top > foot.y + ObstacleHeight &&
                    math.distancesq(thing.Position.xz, foot.xz) < ObstacleClearance * ObstacleClearance) return true;
            return false;
        }

        // The road's own entries for objects on its divider, for the log.
        private string Entries(Entity edge)
        {
            detail.Clear();
            if (!EntityManager.TryGetComponent<Composition>(edge, out var composition) ||
                !EntityManager.HasBuffer<NetCompositionObject>(composition.m_Edge) ||
                !EntityManager.HasBuffer<NetCompositionPiece>(composition.m_Edge)) return " none";
            foreach (var piece in EntityManager.GetBuffer<NetCompositionPiece>(composition.m_Edge, true))
            {
                if (!medians.IsDivider(piece)) continue;
                foreach (var entry in EntityManager.GetBuffer<NetCompositionObject>(composition.m_Edge, true))
                {
                    if (math.abs(entry.m_Position.x - piece.m_Offset.x) > piece.m_Size.x * 0.5f) continue;
                    detail.Append($" [{Name(entry.m_Prefab)}{(IsTree(entry.m_Prefab) ? " (tree)" : "")} spacing {entry.m_Spacing:F2} " +
                        $"flags {entry.m_Flags} position {MedianDiagnostics.V(entry.m_Position)} offset {MedianDiagnostics.V(entry.m_Offset)} " +
                        $"curve offset {MedianDiagnostics.V(entry.m_CurveOffsetRange)} least length {entry.m_MinLength:F1} " +
                        $"chance {entry.m_Probability} ignores {entry.m_SpacingIgnore}]");
                }
                break;
            }
            return detail.Length == 0 ? " none" : detail.ToString();
        }

        private string Name(Entity prefab) =>
            prefabs.TryGetPrefab(new PrefabRef(prefab), out PrefabBase asset) ? asset.name : prefab.Index.ToString();

        // Makes the junction's planted trees match the desired ones, reusing
        // the entities where the prefabs match.
        private void Apply(Entity node, Junction junction)
        {
            var trees = junction.Trees;
            bool reuse = trees.Count == desired.Count;
            for (int i = 0; reuse && i < trees.Count; i++)
                reuse = trees[i].Prefab == desired[i].Prefab && Alive(trees[i].Entity);
            if (!reuse)
            {
                Delete(trees);
                bool hidden = EntityManager.HasComponent<Hidden>(node);
                foreach (var tree in desired)
                {
                    var planted = tree;
                    planted.Entity = Create(node, tree, hidden);
                    trees.Add(planted);
                }
                return;
            }
            for (int i = 0; i < trees.Count; i++)
            {
                var planted = trees[i];
                var wanted = desired[i];
                if (math.distancesq(planted.Transform.m_Position, wanted.Transform.m_Position) > 0.0001f ||
                    math.abs(math.dot(planted.Transform.m_Rotation.value, wanted.Transform.m_Rotation.value)) < 0.99999f)
                {
                    planted.Transform = wanted.Transform;
                    EntityManager.SetComponentData(planted.Entity, wanted.Transform);
                    EntityManager.AddComponent<Updated>(planted.Entity);
                }
                bool other = planted.Like != wanted.Like;
                planted.Like = wanted.Like;
                trees[i] = planted;
                if (Match(planted.Entity, planted.Like, other)) EntityManager.AddComponent<BatchesUpdated>(planted.Entity);
            }
        }

        // Keeps a planted tree at the age of the tree it is planted like, and
        // gives it that tree's look when it follows another one. Returns
        // whether it has to be drawn again.
        private bool Match(Entity tree, Entity like, bool all)
        {
            bool changed = false;
            if (EntityManager.TryGetComponent<Tree>(like, out var age) && EntityManager.TryGetComponent<Tree>(tree, out var own) &&
                (own.m_State != age.m_State || own.m_Growth != age.m_Growth))
            {
                EntityManager.SetComponentData(tree, age);
                // The game draws the growth within a stage from the value
                // itself; only another stage is another mesh.
                changed = all || own.m_State != age.m_State;
            }
            if (all && EntityManager.TryGetComponent<PseudoRandomSeed>(like, out var seed) &&
                EntityManager.TryGetComponent<PseudoRandomSeed>(tree, out var ownSeed) && ownSeed.m_Seed != seed.m_Seed)
            {
                EntityManager.SetComponentData(tree, seed);
                changed = true;
            }
            // A fire nearby can spread to a planted tree. The game restores
            // only the trees whose age runs, so the tree is restored here
            // the same way, unless the tree it follows is burnt itself. A
            // burnt tree cannot catch fire again and a restored one can, so
            // it waits until nothing in the city burns: no fire is left to
            // spread to it, and a road's tree never starts one.
            if ((EntityManager.HasComponent<Damaged>(tree) || EntityManager.HasComponent<Destroyed>(tree)) &&
                burning.IsEmptyIgnoreFilter &&
                !EntityManager.HasComponent<Damaged>(like) && !EntityManager.HasComponent<Destroyed>(like))
            {
                EntityManager.RemoveComponent<Damaged>(tree);
                EntityManager.RemoveComponent<Destroyed>(tree);
                changed = true;
            }
            return changed;
        }

        // A tree built the way the game builds a road's, owned by the junction.
        private Entity Create(Entity node, Planted tree, bool hidden)
        {
            Entity entity = EntityManager.CreateEntity(EntityManager.GetComponentData<ObjectData>(tree.Prefab).m_Archetype);
            EntityManager.SetComponentData(entity, new PrefabRef(tree.Prefab));
            EntityManager.SetComponentData(entity, tree.Transform);
            EntityManager.AddComponentData(entity, new Owner(node));
            Match(entity, tree.Like, true);
            // Its age follows the approach's tree and never runs on its own.
            if (EntityManager.HasComponent<Decoration>(entity)) EntityManager.SetComponentEnabled<Decoration>(entity, true);
            // Without it the game seats the tree on the terrain.
            if (EntityManager.TryGetComponent<ObjectElevation>(tree.Like, out var elevation)) EntityManager.AddComponentData(entity, elevation);
            if (EntityManager.HasComponent<Game.Common.Native>(node)) EntityManager.AddComponent<Game.Common.Native>(entity);
            EntityManager.AddComponent<MedianTree>(entity);
            if (!EntityManager.HasComponent<Created>(entity)) EntityManager.AddComponent<Created>(entity);
            if (!EntityManager.HasComponent<Updated>(entity)) EntityManager.AddComponent<Updated>(entity);
            if (hidden) EntityManager.AddComponent<Hidden>(entity);
            tracked.Add(entity);
            return entity;
        }

        private void Delete(List<Planted> trees)
        {
            foreach (var tree in trees)
            {
                tracked.Remove(tree.Entity);
                if (Alive(tree.Entity)) EntityManager.AddComponent<Deleted>(tree.Entity);
            }
            trees.Clear();
        }

        // The game hides a junction's own objects while a tool previews a
        // change to it, and shows any object again whose owner is not hidden;
        // it does not know these trees, so they follow the junction here.
        private void MirrorHidden(Entity node, Junction junction)
        {
            bool hidden = EntityManager.HasComponent<Hidden>(node);
            foreach (var tree in junction.Trees)
            {
                if (!EntityManager.Exists(tree.Entity) || EntityManager.HasComponent<Hidden>(tree.Entity) == hidden) continue;
                if (hidden) EntityManager.AddComponent<Hidden>(tree.Entity);
                else EntityManager.RemoveComponent<Hidden>(tree.Entity);
                EntityManager.AddComponent<BatchesUpdated>(tree.Entity);
            }
        }

        private void Remove(Entity node)
        {
            if (!rows.TryGetValue(node, out var junction)) return;
            int count = junction.Trees.Count;
            Delete(junction.Trees);
            rows.Remove(node);
            if (count > 0) Mod.Log.Info($"Median trees at junction {node.Index} removed.");
        }
    }

    // A planted tree names its junction as its owner, so a tool's ray that
    // meets the tree reports the junction itself, and the bulldozer takes a
    // junction reported that way as every road that meets there. A ray that
    // meets the junction's surface reports the junction together with the
    // road whose surface it met, and the bulldozer then takes that one road,
    // as it does under a road's own trees. Before the tools read the ray's
    // result, a hit on a planted tree is made to read the same way: the
    // junction, with the closed road the tree stands nearer to.
    public sealed partial class MedianTreeRaycastSystem : GameSystemBase
    {
        private RaycastSystem raycasts;
        private Game.Tools.ToolRaycastSystem toolRaycast;

        protected override void OnCreate()
        {
            base.OnCreate();
            raycasts = World.GetOrCreateSystemManaged<RaycastSystem>();
            toolRaycast = World.GetOrCreateSystemManaged<Game.Tools.ToolRaycastSystem>();
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<MedianTree>()));
        }

        protected override void OnUpdate()
        {
            var results = raycasts.GetResult(toolRaycast);
            if (!results.IsCreated || results.Length == 0) return;
            var result = results[0];
            Entity tree = result.m_Hit.m_HitEntity;
            if (result.m_Owner == Entity.Null || !EntityManager.HasComponent<MedianTree>(tree) ||
                !EntityManager.TryGetComponent<ClosedMedian>(result.m_Owner, out var placement) ||
                !EntityManager.TryGetComponent<ObjectTransform>(tree, out var transform)) return;
            var hit = result.m_Hit;
            float away = float.MaxValue;
            bool found = Nearer(placement.FirstRoad, transform.m_Position, ref away, ref hit);
            found |= Nearer(placement.SecondRoad, transform.m_Position, ref away, ref hit);
            if (!found) return;
            result.m_Hit = hit;
            results[0] = result;
        }

        // Makes the hit one on this road, where the road is nearer the tree
        // than the best so far: the road, and the place on its course, as
        // the game records them for a hit on a road's surface. The road tool
        // goes by that place when it tells which way a replacement is dragged.
        private bool Nearer(Entity road, float3 position, ref float best, ref RaycastHit hit)
        {
            if (!EntityManager.HasComponent<Edge>(road) || EntityManager.HasComponent<Deleted>(road) ||
                !EntityManager.TryGetComponent<Curve>(road, out var curve)) return false;
            float away = MathUtils.Distance(curve.m_Bezier.xz, position.xz, out float t);
            if (away >= best) return false;
            best = away;
            hit.m_HitEntity = road;
            hit.m_CurvePosition = t;
            hit.m_Position = MathUtils.Position(curve.m_Bezier, t);
            return true;
        }
    }

    // Keeps the planted trees out of every save, as the continued edge lines
    // are: disabled while the game writes the city, enabled again right after.
    public sealed partial class MedianTreeSaveHide : GameSystemBase
    {
        private EntityQuery trees;

        protected override void OnCreate()
        {
            base.OnCreate();
            trees = GetEntityQuery(ComponentType.ReadOnly<MedianTree>());
        }

        protected override void OnUpdate()
        {
            if (trees.IsEmptyIgnoreFilter) return;
            Mod.Log.Info($"Saving: {trees.CalculateEntityCount()} median tree(s) left out of the save.");
            EntityManager.AddComponent<Disabled>(trees);
        }
    }

    public sealed partial class MedianTreeSaveRestore : GameSystemBase
    {
        private EntityQuery trees;

        protected override void OnCreate()
        {
            base.OnCreate();
            trees = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<MedianTree>(), ComponentType.ReadOnly<Disabled>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
        }

        protected override void OnUpdate()
        {
            if (!trees.IsEmptyIgnoreFilter) EntityManager.RemoveComponent<Disabled>(trees);
        }
    }
}
