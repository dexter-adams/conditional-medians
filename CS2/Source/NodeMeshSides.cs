using System.Collections.Generic;
using Colossal.Entities;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.SceneFlow;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ConditionalMedians2
{
    // The game builds a junction mesh in two halves that meet at the road's
    // middle: every piece goes to the half its section names (left, or right),
    // and any part of it beyond the middle is pressed flat onto the middle.
    // The game's own roads name each section's half by where it lies, so
    // nothing is lost. Road Builder names the halves by the order of the
    // sections, around an empty median it adds at the midpoint of the list.
    // On a road whose two sides differ in width (an added lane on one side, or
    // a divider that is wider than a lane) that midpoint is not the road's
    // middle, and the piece next to it lies on the half it is not named for,
    // wholly or in part. That part is then missing from every junction mesh
    // of the road: on a bridge a slit one piece wide beside the median, open
    // to the ground, wherever two segments meet.
    //
    // This draws such junctions with a repaired copy of their mesh, in which
    // a piece that lies on the other half is built there, and a piece that
    // lies across the middle is built like a median, half on each side. Only
    // the drawn mesh changes: the road's sections, lanes, geometry and
    // junction shapes stay the game's own.
    public sealed partial class NodeMeshSideSystem : GameSystemBase
    {
        private const NetSectionFlags Sides = NetSectionFlags.Left | NetSectionFlags.Right | NetSectionFlags.Median;
        private const NetSectionFlags Unsided = NetSectionFlags.Underground | NetSectionFlags.Overhead |
            NetSectionFlags.Hidden | NetSectionFlags.HalfLength;
        private const float Tolerance = 0.02f;
        private const float MinimumReach = 0.25f;
        private const int RescanFrames = 120;

        private EntityQuery compositions;
        private EntityQuery roads;
        // The game's mesh of a junction composition, and its repaired copy
        // (none yet while the game still builds it, or none to be had). The
        // game gives two compositions the same mesh when their pieces match,
        // and only a closed junction's through approach is built around a
        // divider beside the middle: each mesh is judged once for through
        // approaches and once for every other composition.
        private readonly Dictionary<(Entity Mesh, bool Closed), Entity> repaired = new Dictionary<(Entity, bool), Entity>();
        private readonly Dictionary<(Entity Mesh, bool Closed), Entity> templates = new Dictionary<(Entity, bool), Entity>();
        // A repaired copy, and the game's mesh it was made of.
        private readonly Dictionary<Entity, Entity> sources = new Dictionary<Entity, Entity>();
        // Meshes with every piece on its own half.
        private readonly HashSet<(Entity Mesh, bool Closed)> sound = new HashSet<(Entity, bool)>();
        private readonly HashSet<Entity> changed = new HashSet<Entity>();
        private readonly List<(Entity Mesh, bool Closed)> collected = new List<(Entity, bool)>();
        private int orderVersion = -1;
        private int frames;
        private bool applied = true;
        private static bool rescan = true;

        // A mesh reference changed outside this system.
        internal static void Touch() => rescan = true;

        protected override void OnCreate()
        {
            base.OnCreate();
            compositions = GetEntityQuery(ComponentType.ReadOnly<NetCompositionData>(),
                ComponentType.ReadOnly<NetCompositionPiece>(), ComponentType.ReadOnly<NetCompositionMeshRef>());
            roads = GetEntityQuery(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Composition>(),
                ComponentType.Exclude<Deleted>());
        }

        // Compositions and their meshes belong to the road types and outlive a
        // loaded city, so what is known about them stays; the next pass reads
        // every composition again.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            orderVersion = -1;
            rescan = true;
        }

        // The half a piece must be built on, when that is not the half its
        // section names: the other one, or both (as a median) when the piece
        // lies across the road's middle.
        internal static bool Misplaced(NetCompositionPiece piece, float middle, out NetSectionFlags side)
        {
            side = default;
            if ((piece.m_PieceFlags & NetPieceFlags.HasMesh) == 0 ||
                (piece.m_PieceFlags & NetPieceFlags.PreserveShape) != 0 ||
                (piece.m_SectionFlags & (Unsided | NetSectionFlags.Median)) != 0 ||
                (piece.m_SectionFlags & (NetSectionFlags.Left | NetSectionFlags.Right)) == 0 ||
                piece.m_Size.x < 0.1f) return false;
            float low = piece.m_Offset.x - piece.m_Size.x * 0.5f - middle;
            float high = piece.m_Offset.x + piece.m_Size.x * 0.5f - middle;
            bool right = (piece.m_SectionFlags & NetSectionFlags.Right) != 0;
            // How far the piece reaches into the half it is not named for. A
            // curb or a skirt that overlaps the middle by a few centimeters is
            // the game's own and stays as it is.
            if ((right ? -low : high) < MinimumReach) return false;
            side = low < -Tolerance && high > Tolerance ? NetSectionFlags.Median
                : right ? NetSectionFlags.Left : NetSectionFlags.Right;
            return true;
        }

        // Whether the game itself fills the strip a misplaced piece leaves
        // open: at a median break it builds an empty median's filler piece
        // from the left half to the right half, across the middle.
        private static bool HasFiller(DynamicBuffer<NetCompositionPiece> pieces)
        {
            foreach (var piece in pieces)
                if ((piece.m_SectionFlags & (Unsided | NetSectionFlags.Median)) == NetSectionFlags.Median &&
                    (piece.m_PieceFlags & (NetPieceFlags.Surface | NetPieceFlags.PreserveShape)) == NetPieceFlags.Surface &&
                    piece.m_Size.x == 0f) return true;
            return false;
        }

        // The middle a junction mesh is built around: the road's own, except on
        // a through approach of a closed junction whose divider lies beside it
        // (a Road Builder road with unequal sides). There the two halves of the
        // drawn junction meet at the divider, as the median's fit lays them
        // (AlignMedianSystem), so the mesh is built around the divider's center
        // line. Road Builder names that divider's section for a side, around an
        // empty median at the middle of its list, or, when the divider itself is
        // at the middle of the list, as the median; either way it can lie beside
        // the road's middle. A divider at the road's middle leaves the middle as
        // it is, and so does a side street's end (marked Stem), which the fit
        // does not lay at its divider.
        // A through approach's end at a closed junction: closed, and not a side
        // street's end, which carries the Stem marker as well.
        private static bool Through(NetCompositionData data) =>
            (data.m_Flags.m_General & NativeSections.Closed) != 0 && (data.m_Flags.m_Left & NativeSections.Stem) == 0;

        internal static float Middle(DynamicBuffer<NetCompositionPiece> pieces, NetCompositionData data)
        {
            if (!Through(data)) return data.m_MiddleOffset;
            float center = 0f;
            int found = 0;
            foreach (var piece in pieces)
            {
                if (!NativeSections.IsPhysicalDivider(piece) || (piece.m_SectionFlags & Unsided) != 0) continue;
                center = piece.m_Offset.x;
                found++;
            }
            return found == 1 && math.abs(center - data.m_MiddleOffset) > 0.1f ? center : data.m_MiddleOffset;
        }

        // Names the half of each misplaced piece of a junction mesh, in place,
        // and gives the mesh its middle. Returns how many things changed.
        internal static int Correct(DynamicBuffer<NetCompositionPiece> pieces, ref NetCompositionData data)
        {
            var general = data.m_Flags.m_General;
            if ((general & CompositionFlags.General.Node) == 0 || (general & CompositionFlags.General.Roundabout) != 0 ||
                HasFiller(pieces)) return 0;
            int count = 0;
            float middle = Middle(pieces, data);
            if (middle != data.m_MiddleOffset)
            {
                data.m_MiddleOffset = middle;
                count++;
                // The game's mesh factory gives a template any mesh it already
                // has whose pieces match (piece, offset, and the Median, Left,
                // Right, AlignCenter and HalfLength section flags), and it does
                // not compare the middle: a copy that differs from the game's
                // mesh only in its middle would get the game's mesh back. The
                // divider's AlignCenter flag takes part in that match but not in
                // building the mesh, so the copy flips it to get a mesh of its own.
                for (int i = 0; i < pieces.Length; i++)
                {
                    var piece = pieces[i];
                    if (!NativeSections.IsPhysicalDivider(piece) || (piece.m_SectionFlags & Unsided) != 0) continue;
                    piece.m_SectionFlags ^= NetSectionFlags.AlignCenter;
                    pieces[i] = piece;
                }
            }
            for (int i = 0; i < pieces.Length; i++)
            {
                var piece = pieces[i];
                if (!Misplaced(piece, middle, out var side)) continue;
                piece.m_SectionFlags = (piece.m_SectionFlags & ~Sides) | side;
                pieces[i] = piece;
                count++;
            }
            return count;
        }

        private bool NeedsRepair(Entity mesh, NetCompositionData data, out string what)
        {
            what = null;
            if (!EntityManager.HasBuffer<NetCompositionPiece>(mesh)) return false;
            var pieces = EntityManager.GetBuffer<NetCompositionPiece>(mesh, true);
            if (HasFiller(pieces)) return false;
            float middle = Middle(pieces, data);
            if (middle != data.m_MiddleOffset)
                what = $"its closed divider lies at {middle:F2} m, beside the road's middle, and the mesh is built around it";
            foreach (var piece in pieces)
            {
                if (!Misplaced(piece, middle, out var side)) continue;
                float low = piece.m_Offset.x - piece.m_Size.x * 0.5f;
                string part = $"piece {piece.m_Piece.Index} from {low:F2} to {low + piece.m_Size.x:F2} m " +
                    $"({(side == NetSectionFlags.Median ? "across the middle" : side == NetSectionFlags.Left ? "on the left half" : "on the right half")})";
                what = what == null ? part : what + ", " + part;
            }
            return what != null;
        }

        protected override void OnUpdate()
        {
            if (GameManager.instance == null || GameManager.instance.gameMode != GameMode.Game ||
                GameManager.instance.isGameLoading) return;
            bool enabled = MedianDiagnostics.Seams;
            Collect();
            int order = EntityManager.GetComponentOrderVersion<NetCompositionMeshRef>();
            if (++frames >= RescanFrames) rescan = true;
            if (!rescan && order == orderVersion && enabled == applied) return;
            // A composition made this frame gets its mesh at the end of the
            // frame: read the compositions once more shortly after.
            frames = order != orderVersion ? RescanFrames - 2 : 0;
            orderVersion = order;
            rescan = false;
            if (enabled != applied)
                Mod.Log.Info(enabled ? "Junction mesh repair on." : "Junction mesh repair off: junctions draw the game's own meshes.");
            applied = enabled;
            changed.Clear();
            using (var entities = compositions.ToEntityArray(Allocator.Temp))
            using (var datas = compositions.ToComponentDataArray<NetCompositionData>(Allocator.Temp))
            using (var references = compositions.ToComponentDataArray<NetCompositionMeshRef>(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                {
                    var general = datas[i].m_Flags.m_General;
                    if ((general & CompositionFlags.General.Node) == 0 ||
                        (general & CompositionFlags.General.Roundabout) != 0) continue;
                    Entity mesh = references[i].m_Mesh;
                    if (mesh == Entity.Null) continue;
                    if (!enabled)
                    {
                        if (sources.TryGetValue(mesh, out var original) && EntityManager.Exists(original))
                            Draw(entities[i], original);
                        continue;
                    }
                    // A side street's end is judged with the open compositions
                    // that may share its mesh, never with the through approaches.
                    var key = (mesh, Through(datas[i]));
                    if (sound.Contains(key) || sources.ContainsKey(mesh)) continue;
                    if (repaired.TryGetValue(key, out var known))
                    {
                        if (known == Entity.Null) continue;
                        if (EntityManager.Exists(known))
                        {
                            Draw(entities[i], known);
                            continue;
                        }
                        repaired.Remove(key);
                        sources.Remove(known);
                    }
                    // A mesh is read by the middle it was built around, which a
                    // copy made by this mod keeps from the mesh it was made of.
                    var built = datas[i];
                    if (EntityManager.TryGetComponent<NetCompositionMeshData>(mesh, out var meshData))
                        built.m_MiddleOffset = meshData.m_MiddleOffset;
                    if (!NeedsRepair(mesh, built, out string what))
                    {
                        sound.Add(key);
                        continue;
                    }
                    // A render-only template for the game's mesh factory, which
                    // runs after this system in the same frame and owns the mesh,
                    // its materials, batch groups and levels of detail.
                    Entity template = EntityManager.CreateEntity(typeof(NetCompositionData), typeof(NetCompositionPiece),
                        typeof(NetCompositionMeshRef), typeof(Created));
                    var pieces = EntityManager.GetBuffer<NetCompositionPiece>(template);
                    pieces.CopyFrom(EntityManager.GetBuffer<NetCompositionPiece>(mesh, true));
                    // The mesh factory reads the middle from the template.
                    Correct(pieces, ref built);
                    EntityManager.SetComponentData(template, built);
                    repaired[key] = Entity.Null;
                    templates[key] = template;
                    Mod.Log.Info($"Junction mesh {mesh.Index} (composition {entities[i].Index}, width {datas[i].m_Width:F2} m, " +
                        $"middle at {datas[i].m_MiddleOffset:F2} m) builds a piece on the wrong half: {what}. Repairing its copy.");
                }
            if (changed.Count != 0) Redraw();
        }

        // Takes the meshes the game made for the templates of the last frames.
        private void Collect()
        {
            if (templates.Count == 0) return;
            collected.Clear();
            foreach (var pair in templates)
            {
                if (!EntityManager.Exists(pair.Value))
                {
                    collected.Add(pair.Key);
                    repaired.Remove(pair.Key);
                    continue;
                }
                if (!EntityManager.TryGetComponent<NetCompositionMeshRef>(pair.Value, out var reference) ||
                    reference.m_Mesh == Entity.Null) continue;
                EntityManager.DestroyEntity(pair.Value);
                collected.Add(pair.Key);
                if (reference.m_Mesh == pair.Key.Mesh)
                {
                    // The factory matched the copy to the game's own mesh. It
                    // stays as it is, and is not tried again.
                    Mod.Log.Info($"Junction mesh {pair.Key.Mesh.Index}: the game gave its repaired copy the same mesh back; it is drawn as it is.");
                    continue;
                }
                repaired[pair.Key] = reference.m_Mesh;
                sources[reference.m_Mesh] = pair.Key.Mesh;
                Mod.Log.Info($"Junction mesh {pair.Key.Mesh.Index} is drawn as repaired mesh {reference.m_Mesh.Index}.");
            }
            foreach (var mesh in collected) templates.Remove(mesh);
            if (collected.Count != 0) rescan = true;
        }

        private void Draw(Entity composition, Entity mesh)
        {
            EntityManager.SetComponentData(composition, new NetCompositionMeshRef { m_Mesh = mesh });
            changed.Add(composition);
        }

        // The roads that end in a junction whose mesh changed draw it anew.
        private void Redraw()
        {
            int count = 0;
            using (var entities = roads.ToEntityArray(Allocator.Temp))
            using (var selected = roads.ToComponentDataArray<Composition>(Allocator.Temp))
                for (int i = 0; i < entities.Length; i++)
                {
                    if (!changed.Contains(selected[i].m_StartNode) && !changed.Contains(selected[i].m_EndNode)) continue;
                    if (!EntityManager.HasComponent<BatchesUpdated>(entities[i]))
                        EntityManager.AddComponent<BatchesUpdated>(entities[i]);
                    count++;
                }
            Mod.Log.Info($"Junction meshes: {changed.Count} composition(s) changed their mesh, {count} road(s) drawn anew.");
            changed.Clear();
        }
    }
}
