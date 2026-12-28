using System.Collections.Generic;
using Colossal.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using CarLane = Game.Net.CarLane;
using SubLane = Game.Net.SubLane;

namespace ConditionalMedians2
{
    // Takes the car connectors that run over a closed median (across a
    // painted median's line, or over a built divider's footprint) out of the
    // game's route graph, whatever turn signs or lane connections allow them.
    // The game's turn signs only make such a turn more expensive
    // (PathUtils.GetCarDriveSpecification adds a finite m_ForbiddenCost, and
    // ambulances and hearses ignore costs on park paths), so a vehicle still
    // takes it now and then. TimeActions move the edge's connections in the
    // graph from the junction's nodes to two dead-end nodes of its own
    // (UnsafePathfindData.SetEdgeDirections), so no route search can use it
    // (see Cut).
    // The graph is runtime data: it is rebuilt from the lanes on every load and
    // nothing of this is saved, so the city routes normally without the mod.
    // A cut lane also stops drawing its tire marks (see HideMarks), and so do
    // the road markings the junction draws across the median (ClassifyLines);
    // both are left out of saves the same way (MedianMarkSaveHide).
    // The game sends a lane's normal specification again whenever the lane
    // carries Updated or PathfindUpdated (LanesModifiedSystem), which
    // reconnects it, so this system runs right after LanesModifiedSystem and
    // cuts such lanes again. Releasing a lane tags it PathfindUpdated in the
    // main loop, before LaneDataSystem and LanesModifiedSystem run.
    public sealed partial class MedianLaneBlockSystem : GameSystemBase
    {
        private const int ReassertFrames = 256;
        private const float CutTime = 100000f;
        private MedianSystem medians;
        private PathfindQueueSystem queue;
        private EntityQuery closures;
        private EntityQuery segments;
        private EntityQuery previews;
        // Per closed junction: the lanes that have an edge in the route graph
        // (single and master lanes), and those plus the slaves of the masters,
        // which vehicles hold as their current and navigation lanes.
        private readonly Dictionary<Entity, HashSet<Entity>> graphLanes = new Dictionary<Entity, HashSet<Entity>>();
        private readonly Dictionary<Entity, HashSet<Entity>> vehicleLanes = new Dictionary<Entity, HashSet<Entity>>();
        private readonly HashSet<Entity> allVehicleLanes = new HashSet<Entity>();
        // Per closed junction: the road markings it draws across the median,
        // which are hidden with the tire marks.
        private readonly Dictionary<Entity, HashSet<Entity>> lineLanes = new Dictionary<Entity, HashSet<Entity>>();
        private readonly HashSet<Entity> allLines = new HashSet<Entity>();
        // The median of each closed junction, for the lines of a tool's preview.
        private readonly Dictionary<Entity, MedianGeometry> closedGeometry = new Dictionary<Entity, MedianGeometry>();
        // Each preview copy of a closed junction, this frame.
        private readonly Dictionary<Entity, PreviewJunction> previewJunctions = new Dictionary<Entity, PreviewJunction>();
        // Every lane the mod has hidden (see Cover), with the cut ranges it
        // carried before (null for none), which go back when it is shown again.
        private readonly Dictionary<Entity, CutRange[]> covered = new Dictionary<Entity, CutRange[]>();
        private readonly List<Entity> uncover = new List<Entity>();
        private readonly List<Entity> forget = new List<Entity>();
        private readonly List<Entity> releases = new List<Entity>();
        private readonly List<Entity> toCut = new List<Entity>();
        private readonly List<Entity> gone = new List<Entity>();
        private readonly HashSet<Entity> closedNow = new HashSet<Entity>();
        private readonly HashSet<string> reportedExemptions = new HashSet<string>();
        private bool reapplyAll = true;
        private bool routesPending;
        private int framesToReassert = ReassertFrames;
        private int framesSinceLoad;

        // Bumped whenever the set of blocked vehicle lanes changes.
        internal int Version { get; private set; }
        internal HashSet<Entity> VehicleLanes => allVehicleLanes;
        // The cut lanes of one closed junction with their slaves, or null before
        // the junction has been classified.
        internal HashSet<Entity> VehicleLanesOf(Entity node) =>
            vehicleLanes.TryGetValue(node, out var lanes) ? lanes : null;
        internal IReadOnlyCollection<Entity> GraphLanes(Entity node) =>
            graphLanes.TryGetValue(node, out var lanes) ? (IReadOnlyCollection<Entity>)lanes : new Entity[0];
        // The road markings one closed junction draws across its median, or
        // null before the junction has been classified.
        internal HashSet<Entity> LinesOf(Entity node) =>
            lineLanes.TryGetValue(node, out var lines) ? lines : null;

        protected override void OnCreate()
        {
            base.OnCreate();
            medians = World.GetOrCreateSystemManaged<MedianSystem>();
            queue = World.GetOrCreateSystemManaged<PathfindQueueSystem>();
            closures = GetEntityQuery(ComponentType.ReadOnly<ClosedMedian>(), ComponentType.ReadOnly<SubLane>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            segments = GetEntityQuery(ComponentType.ReadOnly<Game.Routes.Segment>(), ComponentType.ReadWrite<PathTargets>(),
                ComponentType.ReadOnly<PathElement>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            // The drawn lanes of a tool's preview that the mod may hide: car
            // lanes, and the game's road markings between lanes (never the mod's
            // own median lines).
            previews = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<LaneGeometry>(), ComponentType.ReadOnly<Temp>() },
                Any = new[] { ComponentType.ReadOnly<CarLane>(), ComponentType.ReadOnly<Game.Net.SecondaryLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<MedianLineMarking>() }
            });
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            // Entities of the previous city are gone and the graph is rebuilt.
            graphLanes.Clear();
            vehicleLanes.Clear();
            allVehicleLanes.Clear();
            lineLanes.Clear();
            allLines.Clear();
            closedGeometry.Clear();
            covered.Clear();
            redrawAfterSave.Clear();
            releases.Clear();
            reportedExemptions.Clear();
            detoured.Clear();
            reapplyAll = true;
            routesPending = false;
            framesSinceLoad = 0;
            Version++;
        }

        protected override void OnUpdate()
        {
            framesSinceLoad++;
            if (redrawAfterSave.Count != 0) RedrawAfterSave();
            // The game rebuilds every edge in the first update after a load;
            // cut again a little later as well, in case that came after ours.
            if (framesSinceLoad == 60 || framesSinceLoad == 300) reapplyAll = true;
            if (--framesToReassert <= 0)
            {
                framesToReassert = ReassertFrames;
                reapplyAll = true;
            }

            bool changed = false;
            bool linesChanged = false;
            closedNow.Clear();
            toCut.Clear();
            using (var nodes = closures.ToEntityArray(Allocator.Temp))
            foreach (var node in nodes)
            {
                closedNow.Add(node);
                // The geometry is read from the roads as the game left them this
                // frame, so connectors rebuilt in this frame, and those of the
                // first frame after a load, are tested against their own layout.
                if (!EntityManager.TryGetComponent<ClosedMedian>(node, out var placement) ||
                    (!medians.TryGeometry(node, out var geometry) &&
                     !medians.ActiveJunctions.TryGetValue(node, out geometry))) continue;
                var graph = new HashSet<Entity>();
                var vehicle = new HashSet<Entity>();
                Classify(node, geometry, placement, graph, vehicle);
                graphLanes.TryGetValue(node, out var oldGraph);
                vehicleLanes.TryGetValue(node, out var oldVehicle);
                foreach (var lane in graph)
                    if (reapplyAll || oldGraph == null || !oldGraph.Contains(lane) || Touched(lane)) toCut.Add(lane);
                if (oldGraph != null)
                    foreach (var lane in oldGraph)
                        if (!graph.Contains(lane)) releases.Add(lane);
                if (oldVehicle == null || !oldVehicle.SetEquals(vehicle)) changed = true;
                graphLanes[node] = graph;
                vehicleLanes[node] = vehicle;
                var lines = new HashSet<Entity>();
                ClassifyLines(node, geometry, vehicle, lines);
                if (!lineLanes.TryGetValue(node, out var oldLines) || !oldLines.SetEquals(lines)) linesChanged = true;
                lineLanes[node] = lines;
                closedGeometry[node] = geometry;
            }

            // A junction that is no longer closed gives its lanes back.
            gone.Clear();
            foreach (var node in graphLanes.Keys) if (!closedNow.Contains(node)) gone.Add(node);
            foreach (var node in gone)
            {
                releases.AddRange(graphLanes[node]);
                graphLanes.Remove(node);
                vehicleLanes.Remove(node);
                if (lineLanes.Remove(node)) linesChanged = true;
                closedGeometry.Remove(node);
                changed = true;
            }

            if (changed)
            {
                allVehicleLanes.Clear();
                foreach (var lanes in vehicleLanes.Values) allVehicleLanes.UnionWith(lanes);
                Version++;
                routesPending = true;
            }
            if (linesChanged)
            {
                allLines.Clear();
                foreach (var lines in lineLanes.Values) allLines.UnionWith(lines);
            }
            bool marksChanged = changed || linesChanged || reapplyAll;
            if (marksChanged || toCut.Count != 0) HideMarks();
            if (marksChanged) ShowMarks();
            if ((closedGeometry.Count != 0 || covered.Count != 0) && !previews.IsEmptyIgnoreFilter) UpdatePreviewMarks();
            reapplyAll = false;
            if (toCut.Count != 0) Cut(toCut);
        }

        // A drawn car lane (a single lane or a master's slave; masters draw
        // nothing) lays tire marks along its curve, so a turn the closure removed
        // still looked driven across the median, and a line the junction draws
        // across the median lies on the divider once the median is closed. A
        // cut range over the whole lane leaves no tile to draw
        // (BatchInstanceSystem.UpdateLaneInstances). The game gives cut ranges
        // to crosswalks (LaneSystem.CreateNodePedestrianLane) and fences
        // (OverrideSystem), never to car lanes or to the lines between lanes
        // (SecondaryLaneSystem keeps its cuts of a line to itself), and keeps a
        // lane's range when it rebuilds the junction in place (a line of the
        // same key keeps its entity). Other mods may cut lines as well
        // (JunctionMarkings cuts the ends of a road's lines), so the mod records
        // every lane it covers with the ranges the lane carried before, and
        // only ever uncovers those, putting the old ranges back.
        private void HideMarks()
        {
            foreach (var lane in allVehicleLanes) Hide(lane);
            foreach (var lane in allLines) Hide(lane);
        }

        // A lane the mod covers keeps a record of the ranges it carries without
        // the mod. A lane found no longer whole was given other ranges since
        // (another mod cut it again, or took its cut away), and those become
        // the record; a whole range another mod sets looks like the mod's own.
        private void Hide(Entity lane)
        {
            if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                !EntityManager.HasComponent<LaneGeometry>(lane)) return;
            bool whole = IsWhole(lane);
            if (whole && covered.ContainsKey(lane)) return;
            covered[lane] = Current(lane);
            if (whole) return;
            SetWhole(lane);
            EntityManager.AddComponent<BatchesUpdated>(lane);
        }

        // Shows a lane again with the ranges it had without the mod. A lane no
        // longer whole was given its ranges since by another mod, which stay.
        private void Uncover(Entity lane)
        {
            if (!covered.TryGetValue(lane, out var before)) return;
            covered.Remove(lane);
            if (!IsWhole(lane)) return;
            PutBack(lane, before);
            EntityManager.AddComponent<BatchesUpdated>(lane);
        }

        private bool IsWhole(Entity lane) =>
            EntityManager.HasBuffer<CutRange>(lane) && Whole(EntityManager.GetBuffer<CutRange>(lane, true));

        private CutRange[] Current(Entity lane) =>
            EntityManager.HasBuffer<CutRange>(lane) ? EntityManager.GetBuffer<CutRange>(lane, true).AsNativeArray().ToArray() : null;

        private void SetWhole(Entity lane)
        {
            var ranges = EntityManager.HasBuffer<CutRange>(lane)
                ? EntityManager.GetBuffer<CutRange>(lane)
                : EntityManager.AddBuffer<CutRange>(lane);
            ranges.Clear();
            ranges.Add(new CutRange { m_CurveDelta = new Colossal.Mathematics.Bounds1(0f, 1f) });
        }

        // The ranges a lane carried before the mod covered it, or none.
        private void PutBack(Entity lane, CutRange[] before)
        {
            if (before == null)
            {
                EntityManager.RemoveComponent<CutRange>(lane);
                return;
            }
            var ranges = EntityManager.HasBuffer<CutRange>(lane)
                ? EntityManager.GetBuffer<CutRange>(lane)
                : EntityManager.AddBuffer<CutRange>(lane);
            ranges.Clear();
            foreach (var range in before) ranges.Add(range);
        }

        // Draws again the marks and lines no closure hides any more, and forgets
        // lanes that are gone. The copies a tool's preview draws are left to
        // UpdatePreviewMarks.
        private void ShowMarks()
        {
            uncover.Clear();
            forget.Clear();
            foreach (var lane in covered.Keys)
            {
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane)) forget.Add(lane);
                else if (!EntityManager.HasComponent<Temp>(lane) && !allVehicleLanes.Contains(lane) &&
                    !allLines.Contains(lane)) uncover.Add(lane);
            }
            foreach (var lane in forget) covered.Remove(lane);
            foreach (var lane in uncover) Uncover(lane);
        }

        // A tool previewing a change at a closed junction (an intersection
        // upgrade, or an upgrade, the road tool or the bulldozer on a road
        // there) hides the junction and draws a temporary copy, whose lanes
        // carry no cut range (LaneSystem.CreateNodeLane and
        // SecondaryLaneSystem.CreateSecondaryLane copy none). The copy is read
        // as the closure will read the junction once the preview is applied
        // (MedianSystem.TryPreviewGeometry): the turns it would remove and the
        // lines it would hide are hidden in the preview, worked out from the
        // copy's own lanes as for the junction itself (Classify, ClassifyLines),
        // and nothing is hidden where the preview leaves no median the closure
        // would keep. Temp.m_Original cannot tell: a lane's copy names the lane
        // of the same key, which a lane copied from a split road, or a
        // junction with lanes added, does not have, and a line's copy names the
        // n-th line the game made there. The game reuses the copies in place
        // while the preview lasts and never saves them; each is checked again
        // every frame and shown again once it no longer qualifies.
        private void UpdatePreviewMarks()
        {
            previewJunctions.Clear();
            using (var lanes = previews.ToEntityArray(Allocator.Temp))
            foreach (var lane in lanes)
            {
                if (PreviewHides(lane)) Hide(lane);
                else if (covered.ContainsKey(lane)) Uncover(lane);
            }
        }

        private bool PreviewHides(Entity lane)
        {
            if (!EntityManager.TryGetComponent<Owner>(lane, out var owner)) return false;
            var junction = PreviewJunctionOf(owner.m_Owner);
            if (!junction.Closed) return false;
            if (EntityManager.HasComponent<CarLane>(lane)) return junction.Cut.Contains(lane);
            if (!DrawnLine(lane)) return false;
            var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
            if (!junction.Geometry.LineOver(curve)) return false;
            if (!junction.Geometry.OffAxis(curve)) return true;
            if (junction.Kept == null)
            {
                junction.Kept = new List<MedianGeometry.KeptLane>();
                ReadKeptLanes(owner.m_Owner, junction.Cut, junction.Kept);
            }
            return !MedianGeometry.AlongKept(curve, junction.Kept);
        }

        // A preview's copy of a closed junction, read once a frame: whether the
        // closure would keep a median there, of the kind it has (a preview that
        // turns a built median into paint, or paint into a built one, releases
        // the closure, as MedianSystem.Refresh does), the turns it would remove
        // with their slaves, and the lanes it would keep, read once a line
        // needs them.
        private PreviewJunction PreviewJunctionOf(Entity copy)
        {
            if (previewJunctions.TryGetValue(copy, out var junction)) return junction;
            junction = new PreviewJunction();
            if (EntityManager.TryGetComponent<Temp>(copy, out var temp) &&
                closedGeometry.TryGetValue(temp.m_Original, out var closed) && EntityManager.HasBuffer<SubLane>(copy) &&
                medians.TryPreviewGeometry(copy, temp.m_Original, out var shown, out var layout) &&
                shown.Painted == closed.Painted)
            {
                junction.Closed = true;
                junction.Geometry = shown;
                Classify(copy, shown, layout, new HashSet<Entity>(), junction.Cut, false);
            }
            previewJunctions[copy] = junction;
            return junction;
        }

        private sealed class PreviewJunction
        {
            public bool Closed;
            public MedianGeometry Geometry;
            public readonly HashSet<Entity> Cut = new HashSet<Entity>();
            public List<MedianGeometry.KeptLane> Kept;
        }

        internal static bool Whole(DynamicBuffer<CutRange> ranges) =>
            ranges.Length == 1 && ranges[0].m_CurveDelta.min <= 0f && ranges[0].m_CurveDelta.max >= 1f;

        // A save leaves the mod's cut ranges out (each covered lane carries the
        // ranges it had before), so a city saved with a closed median draws
        // every lane's tire marks and line without the mod; they are covered
        // again once the city is written, before anything is drawn.
        private readonly List<Entity> savedMarks = new List<Entity>();

        internal void LeaveMarksOutOfSave()
        {
            savedMarks.Clear();
            int lines = 0;
            foreach (var pair in covered)
            {
                var lane = pair.Key;
                if (!EntityManager.Exists(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                    EntityManager.HasComponent<Temp>(lane)) continue;
                savedMarks.Add(lane);
                if (!EntityManager.HasComponent<CarLane>(lane)) lines++;
            }
            foreach (var lane in savedMarks)
            {
                // Ranges another mod gave the lane since it was covered are
                // saved as they are, and the lane is drawn by them until it is
                // covered again after the save.
                if (!IsWhole(lane))
                {
                    covered[lane] = Current(lane);
                    redrawAfterSave.Add(lane);
                }
                PutBack(lane, covered[lane]);
            }
            if (savedMarks.Count != 0)
                Mod.Log.Info($"Saving: the hidden tire marks of {savedMarks.Count - lines} removed turn lane(s) " +
                    $"and {lines} hidden line(s) across closed medians left out of the save.");
        }

        internal void RestoreMarksAfterSave()
        {
            foreach (var lane in savedMarks)
                if (EntityManager.Exists(lane) && !EntityManager.HasComponent<Deleted>(lane) && covered.ContainsKey(lane))
                    SetWhole(lane);
            savedMarks.Clear();
        }

        // Lanes drawn by another mod's ranges when the city was saved, covered
        // again after it. Their redraw is asked for in the next update: a save
        // runs after the frame's drawing is prepared, and the request made then
        // is cleared at the frame's end (PrepareCleanUpSystem) unseen.
        private readonly HashSet<Entity> redrawAfterSave = new HashSet<Entity>();

        private void RedrawAfterSave()
        {
            foreach (var lane in redrawAfterSave)
                if (EntityManager.Exists(lane) && !EntityManager.HasComponent<Deleted>(lane) && covered.ContainsKey(lane))
                    EntityManager.AddComponent<BatchesUpdated>(lane);
            redrawAfterSave.Clear();
        }

        // A lane whose graph edge the game sent again this frame.
        private bool Touched(Entity lane) =>
            EntityManager.HasComponent<Updated>(lane) || EntityManager.HasComponent<PathfindUpdated>(lane) ||
            EntityManager.HasComponent<Created>(lane);

        // A preview's copy of a junction is classified too (report false): its
        // lanes end on the copy's roads, and placement names the copy's roads.
        private void Classify(Entity node, MedianGeometry geometry, ClosedMedian placement,
            HashSet<Entity> graph, HashSet<Entity> vehicle, bool report = true)
        {
            var sublanes = EntityManager.GetBuffer<SubLane>(node, true);
            for (int i = 0; i < sublanes.Length; i++)
            {
                Entity lane = sublanes[i].m_SubLane;
                if (EntityManager.HasComponent<SlaveLane>(lane) || EntityManager.HasComponent<Deleted>(lane) ||
                    !EntityManager.HasComponent<CarLane>(lane) ||
                    !EntityManager.TryGetComponent<Curve>(lane, out var curve) ||
                    !EntityManager.TryGetComponent<Lane>(lane, out var ends)) continue;
                bool master = EntityManager.TryGetComponent<MasterLane>(lane, out var group);
                // The same rule as the median tool's count and the divider's fit
                // (MedianGeometry.RunsOver), so a closure removes every turn the
                // tool showed, and the fit clears every permitted lane left open.
                bool crosses = geometry.RunsOver(curve.m_Bezier);
                if (master)
                    for (int j = group.m_MinIndex; !crosses && j <= group.m_MaxIndex && j < sublanes.Length; j++)
                        crosses = EntityManager.TryGetComponent<Curve>(sublanes[j].m_SubLane, out var slave) &&
                            geometry.RunsOver(slave.m_Bezier);
                if (!crosses) continue;
                // A lane from one approach of the divided road to the other runs
                // beside the median, never across it, even where a bend makes it
                // touch the median.
                if (MedianGeometry.Between(ends.m_StartNode.GetOwnerIndex(), ends.m_EndNode.GetOwnerIndex(),
                    placement.FirstRoad.Index, placement.SecondRoad.Index))
                {
                    if (report && reportedExemptions.Add($"{node.Index}/{lane.Index}"))
                        Mod.Log.Info($"Lane {lane.Index} at closed junction {node.Index} runs between the divided road's " +
                            "two approaches and touches the median. It stays open.");
                    continue;
                }
                graph.Add(lane);
                vehicle.Add(lane);
                if (master)
                    for (int j = group.m_MinIndex; j <= group.m_MaxIndex && j < sublanes.Length; j++)
                        vehicle.Add(sublanes[j].m_SubLane);
            }
        }

        // The road markings a closed junction draws over its median
        // (MedianGeometry.LineOver): the game's lines between the junction's
        // lanes (SecondaryLaneSystem), such as the merge line of two turns
        // across the opening, drawn on the divider once the median is closed.
        // A line that runs along a lane the closure keeps (cut holds the lanes
        // it removes, with their slaves) is that lane's and stays. Lines another
        // mod hid count too, and the cut range added to them changes nothing
        // anyone sees. The mod's own median lines name no owner and are never
        // among them.
        private void ClassifyLines(Entity node, MedianGeometry geometry, HashSet<Entity> cut, HashSet<Entity> lines)
        {
            var sublanes = EntityManager.GetBuffer<SubLane>(node, true);
            bool keptRead = false;
            for (int i = 0; i < sublanes.Length; i++)
            {
                Entity lane = sublanes[i].m_SubLane;
                if (!DrawnLine(lane) || EntityManager.HasComponent<Temp>(lane)) continue;
                var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                if (!geometry.LineOver(curve)) continue;
                // The kept lanes are read only for a line that could be one of
                // theirs (MedianGeometry.KeptLine).
                if (geometry.OffAxis(curve))
                {
                    if (!keptRead)
                    {
                        ReadKeptLanes(node, cut, kept);
                        keptRead = true;
                    }
                    if (MedianGeometry.AlongKept(curve, kept)) continue;
                }
                lines.Add(lane);
            }
        }

        private readonly List<MedianGeometry.KeptLane> kept = new List<MedianGeometry.KeptLane>();

        // The drawn car lanes of a junction, or a preview's copy of one, that
        // are not in cut (the lanes the closure removes, with their slaves).
        private void ReadKeptLanes(Entity node, HashSet<Entity> cut, List<MedianGeometry.KeptLane> into)
        {
            into.Clear();
            var sublanes = EntityManager.GetBuffer<SubLane>(node, true);
            for (int i = 0; i < sublanes.Length; i++)
            {
                Entity lane = sublanes[i].m_SubLane;
                if (!EntityManager.HasComponent<CarLane>(lane) || EntityManager.HasComponent<MasterLane>(lane) ||
                    EntityManager.HasComponent<Deleted>(lane) ||
                    !EntityManager.TryGetComponent<Curve>(lane, out var curve) ||
                    !EntityManager.TryGetComponent<Game.Prefabs.PrefabRef>(lane, out var prefab) ||
                    !EntityManager.TryGetComponent<Game.Prefabs.NetLaneData>(prefab.m_Prefab, out var data)) continue;
                if (cut.Contains(lane)) continue;
                float2 width = data.m_Width;
                if (EntityManager.TryGetComponent<Game.Net.NodeLane>(lane, out var nodeLane)) width += nodeLane.m_WidthOffset;
                into.Add(new MedianGeometry.KeptLane { Curve = curve.m_Bezier, Width = width });
            }
        }

        // A road marking between lanes that the game draws (SecondaryLaneSystem
        // also makes wires between poles, which are utility lanes), and not
        // the mod's own median line.
        private bool DrawnLine(Entity lane) =>
            EntityManager.HasComponent<Game.Net.SecondaryLane>(lane) && EntityManager.HasComponent<LaneGeometry>(lane) &&
            EntityManager.HasComponent<Curve>(lane) && !EntityManager.HasComponent<Game.Net.UtilityLane>(lane) &&
            !EntityManager.HasComponent<MedianLineMarking>(lane) && !EntityManager.HasComponent<Deleted>(lane);

        // A lane's edge is first switched off, which drops its connections at the
        // real start and end nodes, and then switched on again between two nodes
        // of its own that no other edge uses. No search can reach the edge, and
        // one that starts on it, for a car still in the turn, ends at once. An
        // edge left with no direction would keep start and end node IDs of -1,
        // a state the game never creates for a lane: coverage and availability
        // searches that start on it (CoverageJobs.AddSources,
        // AvailabilityJobs.AddProviders) do not check those IDs. The private
        // nodes are created by the connection and removed by the game when its
        // normal update reconnects the lane (UnsafePathfindData.AddConnection,
        // RemoveConnection).
        private static PathNode DeadEnd(Entity lane, int which) => new PathNode(lane, (ushort)(0xFFF0 + which));

        private void Cut(List<Entity> lanes)
        {
            var action = new TimeAction(Allocator.Persistent);
            int count = 0;
            foreach (var lane in lanes)
            {
                if (!EntityManager.TryGetComponent<Lane>(lane, out var ends)) continue;
                action.m_TimeData.Enqueue(new TimeActionData
                {
                    m_Owner = lane,
                    m_StartNode = ends.m_StartNode,
                    m_EndNode = ends.m_EndNode,
                    m_SecondaryStartNode = ends.m_StartNode,
                    m_SecondaryEndNode = ends.m_EndNode,
                    m_Flags = TimeActionFlags.SetPrimary | TimeActionFlags.SetSecondary,
                    m_Time = CutTime
                });
                action.m_TimeData.Enqueue(new TimeActionData
                {
                    m_Owner = lane,
                    m_StartNode = DeadEnd(lane, 0),
                    m_EndNode = DeadEnd(lane, 1),
                    m_SecondaryStartNode = DeadEnd(lane, 2),
                    m_SecondaryEndNode = DeadEnd(lane, 3),
                    m_Flags = TimeActionFlags.SetPrimary | TimeActionFlags.SetSecondary | TimeActionFlags.EnableForward,
                    m_Time = CutTime
                });
                count++;
            }
            if (count == 0)
            {
                action.Dispose();
                return;
            }
            // Modification actions run in the order they are queued, after the
            // updates LanesModifiedSystem queued earlier this frame.
            queue.Enqueue(action, default(JobHandle));
        }

        // Runs in the main loop before the frame's modifications: gives lanes
        // back to the graph and makes bus lines plan their route segments again.
        internal void Flush()
        {
            bool released = releases.Count != 0;
            foreach (var lane in releases)
                if (EntityManager.Exists(lane) && !EntityManager.HasComponent<Deleted>(lane))
                    EntityManager.AddComponent<PathfindUpdated>(lane);
            releases.Clear();
            // Route segments that went around a closed median plan again once a
            // turn is given back, so a line uses the reopened turn and its length
            // and duration are no longer the detour's.
            if (released && detoured.Count != 0)
            {
                foreach (var segment in detoured) Replan(segment);
                detoured.Clear();
            }
            if (!routesPending) return;
            routesPending = false;
            if (allVehicleLanes.Count == 0) return;
            using (var entities = segments.ToEntityArray(Allocator.Temp))
            foreach (var segment in entities)
            {
                var path = EntityManager.GetBuffer<PathElement>(segment, true);
                bool crosses = false;
                for (int i = 0; i < path.Length && !crosses; i++) crosses = allVehicleLanes.Contains(path[i].m_Target);
                if (!crosses) continue;
                Replan(segment);
                detoured.Add(segment);
            }
        }

        // Route segments planned again around a closed median.
        private readonly HashSet<Entity> detoured = new HashSet<Entity>();

        // RoutePathSystem plans a segment again only when its targets differ from
        // the waypoints' lanes (RoutePathSystem.SetupPathfind).
        private void Replan(Entity segment)
        {
            if (!EntityManager.Exists(segment) || EntityManager.HasComponent<Deleted>(segment) ||
                !EntityManager.TryGetComponent<PathTargets>(segment, out var targets)) return;
            targets.m_StartLane = Entity.Null;
            EntityManager.SetComponentData(segment, targets);
            EntityManager.AddComponent<Updated>(segment);
        }
    }

    // Runs before the city is written (see MedianLaneBlockSystem.LeaveMarksOutOfSave).
    public sealed partial class MedianMarkSaveHide : GameSystemBase
    {
        private MedianLaneBlockSystem blocks;

        protected override void OnCreate()
        {
            base.OnCreate();
            blocks = World.GetOrCreateSystemManaged<MedianLaneBlockSystem>();
        }

        protected override void OnUpdate() => blocks.LeaveMarksOutOfSave();
    }

    // Runs once the city is written.
    public sealed partial class MedianMarkSaveRestore : GameSystemBase
    {
        private MedianLaneBlockSystem blocks;

        protected override void OnCreate()
        {
            base.OnCreate();
            blocks = World.GetOrCreateSystemManaged<MedianLaneBlockSystem>();
        }

        protected override void OnUpdate() => blocks.RestoreMarksAfterSave();
    }

    // Vehicles drive the path they were given and only check that its lanes
    // still exist, so a path planned before a crossing was cut keeps it. This
    // makes such vehicles plan again while they can still choose another turn.
    // A vehicle that already holds a crossing lane (its current lane, the lane
    // it is changing to, or a reserved navigation lane, which the game keeps
    // when it plans again) is left to finish the turn.
    public sealed partial class MedianPathScanSystem : GameSystemBase
    {
        // Farther than a heavy vehicle reserves lanes ahead of itself at highway
        // speed, plus the way from a median's center to the stop line.
        private const float NearDistance = 400f;
        private const int NearElements = 64;
        private const int FullElements = 1024;
        private const uint RetryFrames = 256;
        private const int MaximumAttempts = 3;
        private const uint AttemptWindow = 3600;
        private MedianLaneBlockSystem blocks;
        private MedianSystem medians;
        private SimulationSystem simulation;
        private EntityQuery cars;
        private int seenVersion = -1;
        private uint changedAt;
        // The frame of the last re-route, the first frame and count of re-routes
        // in the current window, and the cut set they were made under.
        private readonly Dictionary<Entity, (uint Frame, uint First, int Count, int Version)> attempts =
            new Dictionary<Entity, (uint, uint, int, int)>();
        private readonly List<Entity> expired = new List<Entity>();
        private readonly List<float3> centers = new List<float3>();
        internal int Rerouted { get; private set; }
        internal int Committed { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            blocks = World.GetOrCreateSystemManaged<MedianLaneBlockSystem>();
            medians = World.GetOrCreateSystemManaged<MedianSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            cars = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<Game.Objects.Transform>(),
                    ComponentType.ReadWrite<PathOwner>(), ComponentType.ReadOnly<PathElement>(),
                    ComponentType.ReadOnly<CarCurrentLane>(), ComponentType.ReadOnly<CarNavigationLane>(),
                    ComponentType.ReadOnly<UpdateFrame>() },
                // Not a car that has not left its building yet: the game's
                // navigation and car systems skip it as well. Nor one out of
                // control in an accident: the game's car systems skip it, and
                // its navigation empties its path, so it plans again when it
                // drives on.
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Game.Objects.TripSource>(), ComponentType.ReadOnly<Game.Vehicles.OutOfControl>() }
            });
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            attempts.Clear();
            seenVersion = -1;
        }

        protected override void OnUpdate()
        {
            var lanes = blocks.VehicleLanes;
            if (lanes.Count == 0) return;
            uint frame = simulation.frameIndex;
            if (blocks.Version != seenVersion)
            {
                seenVersion = blocks.Version;
                changedAt = frame;
            }
            // The cars of one update bucket per frame, as the game moves them, so
            // each car is checked once every 16 frames just before its navigation
            // update. All of them during the 16 frames after the cut lanes change
            // and again once searches that were already running have returned;
            // otherwise those near a closed junction.
            uint since = frame - changedAt;
            bool full = since < 16 || (since >= 64 && since < 80) || (since >= 512 && since < 528);
            centers.Clear();
            if (!full) foreach (var median in medians.Active) centers.Add(median.Center);
            cars.ResetFilter();
            cars.SetSharedComponentFilter(new UpdateFrame(frame & 15u));
            using (var entities = cars.ToEntityArray(Allocator.Temp))
            using (var positions = cars.ToComponentDataArray<Game.Objects.Transform>(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                {
                    if (!full && !Near(positions[i].m_Position)) continue;
                    Check(entities[i], lanes, frame, full ? FullElements : NearElements);
                }
            cars.ResetFilter();

            if ((frame & 4095) == 0)
            {
                expired.Clear();
                foreach (var pair in attempts) if (frame - pair.Value.First > AttemptWindow) expired.Add(pair.Key);
                foreach (var car in expired) attempts.Remove(car);
            }
        }

        private bool Near(float3 position)
        {
            foreach (var center in centers)
                if (math.distancesq(center.xz, position.xz) < NearDistance * NearDistance) return true;
            return false;
        }

        private const Game.Vehicles.CarLaneFlags Kept = Game.Vehicles.CarLaneFlags.Reserved |
            Game.Vehicles.CarLaneFlags.ClearedForPathfind;

        // Whether a car holds one of the lanes: its current lane, the lane it is
        // changing to, or one of the leading reserved navigation lanes, which the
        // game keeps when the car plans again (CarNavigationSystem.ClearNavigationLanes).
        internal static bool HoldsLane(EntityManager entities, Entity car, HashSet<Entity> lanes)
        {
            if (!entities.TryGetComponent<CarCurrentLane>(car, out var current)) return false;
            if (lanes.Contains(current.m_Lane) || lanes.Contains(current.m_ChangeLane)) return true;
            if (!entities.HasBuffer<CarNavigationLane>(car)) return false;
            var navigation = entities.GetBuffer<CarNavigationLane>(car, true);
            for (int i = 0; i < navigation.Length && (navigation[i].m_Flags & Kept) != 0; i++)
                if (lanes.Contains(navigation[i].m_Lane)) return true;
            return false;
        }

        private void Check(Entity car, HashSet<Entity> lanes, uint frame, int elements)
        {
            // A search in flight or a path just handed over is checked next time.
            var owner = EntityManager.GetComponentData<PathOwner>(car);
            const PathFlags busy = PathFlags.Pending | PathFlags.Obsolete | PathFlags.Updated | PathFlags.Failed |
                PathFlags.Stuck;
            if ((owner.m_State & busy) != 0) return;
            if (HoldsLane(EntityManager, car, lanes))
            {
                Committed++;
                return;
            }
            var navigation = EntityManager.GetBuffer<CarNavigationLane>(car, true);
            int reserved = 0;
            while (reserved < navigation.Length && (navigation[reserved].m_Flags & Kept) != 0) reserved++;
            bool uses = false;
            for (int i = reserved; i < navigation.Length && !uses; i++) uses = lanes.Contains(navigation[i].m_Lane);
            var path = EntityManager.GetBuffer<PathElement>(car, true);
            int start = math.max(0, owner.m_ElementIndex);
            int end = math.min(path.Length, start + elements);
            for (int i = start; i < end && !uses; i++) uses = lanes.Contains(path[i].m_Target);
            if (!uses) return;

            // A search on the cut graph cannot cross again, so a car that keeps
            // getting such a path under the same cut lanes means the cut did not
            // hold: stop asking. New cut lanes start the count again.
            attempts.TryGetValue(car, out var tries);
            bool newCuts = tries.Version != blocks.Version;
            if (!newCuts && tries.Count != 0 && frame - tries.Frame < RetryFrames) return;
            if (newCuts || frame - tries.First > AttemptWindow) tries = (frame, frame, 0, blocks.Version);
            if (tries.Count >= MaximumAttempts)
            {
                if (tries.Count == MaximumAttempts)
                {
                    Mod.Log.Warn($"Car {car.Index} was routed again {MaximumAttempts} times and still plans across a closed median. " +
                        "The mod leaves it alone.");
                    attempts[car] = (tries.Frame, tries.First, tries.Count + 1, tries.Version);
                }
                return;
            }
            attempts[car] = (frame, tries.First, tries.Count + 1, blocks.Version);
            // Obsolete does not clear the navigation lanes of a path that is being
            // appended to (CarNavigationSystem.UpdateNavigationLanes), so a bus
            // that skipped a stop drops Append too and plans its whole way again
            // from where it is (TransportCarAISystem.FindNewPath).
            owner.m_State = (owner.m_State & ~PathFlags.Append) | PathFlags.Obsolete;
            EntityManager.SetComponentData(car, owner);
            Rerouted++;
        }
    }
}
