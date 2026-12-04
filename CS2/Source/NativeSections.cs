using System;
using System.Collections.Generic;
using Game.Prefabs;
using Unity.Entities;

namespace ConditionalMedians2
{
    internal sealed class NativeSections
    {
        // The game carries the node upgrade mask through native composition selection.
        // Bit 31 is unused by the supported game build.
        internal const CompositionFlags.General Closed = (CompositionFlags.General)0x80000000u;
        // The closed bit sits on the junction, so the game gives it to every road
        // end there. A divided side street at a closed T-junction keeps its own
        // median end: StemCompositionSystem gives its end a composition whose mask
        // also carries this marker, on both sides because the game swaps the sides
        // of a start-node composition. Side bit 31 is unused by the game, which
        // strips it from road flags, so only masks the mod builds carry it.
        internal const CompositionFlags.Side Stem = (CompositionFlags.Side)0x80000000u;
        private const CompositionFlags.General JunctionFlags =
            CompositionFlags.General.Node | CompositionFlags.General.Intersection |
            CompositionFlags.General.DeadEnd | CompositionFlags.General.Crosswalk |
            CompositionFlags.General.MedianBreak | CompositionFlags.General.LevelCrossing;
        private const NetSectionFlags NonSurface =
            NetSectionFlags.Underground | NetSectionFlags.Overhead | NetSectionFlags.Hidden;
        private const NetPieceFlags Divider = NetPieceFlags.BlockTraffic | NetPieceFlags.Surface | NetPieceFlags.HasMesh;
        private const NetPieceFlags BlockerMask = Divider | NetPieceFlags.PreserveShape |
            NetPieceFlags.HasRoadLanes | NetPieceFlags.HasBicycleLanes;

        private readonly EntityManager manager;
        private readonly PrefabSystem prefabs;
        private readonly Dictionary<Entity, PreparedRoad> prepared = new Dictionary<Entity, PreparedRoad>();
        // Road types with no median section the mod can close, which Prepare
        // leaves as they are. Remembered so side streets cost one lookup a frame.
        private readonly HashSet<Entity> undivided = new HashSet<Entity>();

        internal NativeSections(EntityManager manager, PrefabSystem prefabs)
        {
            this.manager = manager;
            this.prefabs = prefabs;
        }

        // A road type's name, for the diagnostics.
        internal string Name(Entity prefab) =>
            prefabs.TryGetPrefab<PrefabBase>(prefab, out var known) ? known.name : "?";

        internal static bool IsPhysicalDivider(NetCompositionPiece piece) =>
            (piece.m_SectionFlags & NonSurface) == 0 &&
            (piece.m_PieceFlags & BlockerMask) == Divider && piece.m_Size.x > 0.1f;

        internal bool IsDivider(NetCompositionPiece piece) =>
            IsPhysicalDivider(piece) && ((piece.m_SectionFlags & NetSectionFlags.Median) != 0 ||
                (prefabs.TryGetPrefab<NetPiecePrefab>(piece.m_Piece, out var prefab) &&
                 (prefab.name == "RB Median Piece 5" || prefab.name == "RB Median Piece 5 - Grass")));

        // The Road Builder divider can be off-center, with a travel lane tagged
        // as Median. Recognize the divider even in the original compositions.
        private bool IsDividerSection(NetGeometrySection section) =>
            (section.m_Flags & NonSurface) == 0 && ((section.m_Flags & NetSectionFlags.Median) != 0 ||
                IsRoadBuilderDividerSection(section));

        private bool IsRoadBuilderDividerSection(NetGeometrySection section) =>
            prefabs.TryGetPrefab<NetSectionPrefab>(section.m_Section, out var prefab) &&
            prefab.name == "RB Median 5";

        // A section with no width: every piece it can place is zero wide, such
        // as the empty median Road Builder adds at the middle of its section list.
        private bool IsEmptySection(NetGeometrySection section)
        {
            if (!manager.HasBuffer<NetSectionPiece>(section.m_Section) ||
                (manager.HasBuffer<NetSubSection>(section.m_Section) &&
                 manager.GetBuffer<NetSubSection>(section.m_Section, true).Length != 0)) return false;
            var pieces = manager.GetBuffer<NetSectionPiece>(section.m_Section, true);
            if (pieces.Length == 0) return false;
            foreach (var piece in pieces)
                if (!manager.HasComponent<NetPieceData>(piece.m_Piece) ||
                    manager.GetComponentData<NetPieceData>(piece.m_Piece).m_Width > 0.01f) return false;
            return true;
        }

        // A raised piece on the road that stops traffic, closable or not: the
        // median of a road the mod can close, but also each of two medians
        // side by side, or a platform in the middle.
        internal static bool IsRaisedBlocker(NetCompositionPiece piece)
        {
            return (piece.m_PieceFlags & NetPieceFlags.BlockTraffic) != 0 && piece.m_Size.x > 0.1f &&
                (piece.m_SectionFlags & (NetSectionFlags.Underground | NetSectionFlags.Overhead | NetSectionFlags.Hidden)) == 0;
        }

        internal bool CanClose(Entity prefab, Entity composition)
        {
            if (!manager.HasBuffer<NetGeometrySection>(prefab) ||
                !manager.HasBuffer<NetCompositionPiece>(composition)) return false;
            var road = manager.GetBuffer<NetGeometrySection>(prefab, true);
            foreach (var piece in manager.GetBuffer<NetCompositionPiece>(composition, true))
            {
                if (!IsDivider(piece)) continue;
                foreach (var section in road)
                {
                    if (!IsDividerSection(section) ||
                        (section.m_CompositionAll.m_General & Closed) != 0 ||
                        !manager.HasBuffer<NetSectionPiece>(section.m_Section)) continue;
                    foreach (var candidate in manager.GetBuffer<NetSectionPiece>(section.m_Section, true))
                    {
                        if (candidate.m_Piece == piece.m_Piece && IsDividerRule(candidate)) return true;
                    }
                }
            }
            return false;
        }

        internal bool IsPrepared(Entity prefab) =>
            prepared.TryGetValue(prefab, out var known) && IsPrepared(prefab, known);

        // Whether a road type has a built divider the mod can close, read from
        // the prefab alone: on the frame a city loads, no road has selected its
        // compositions yet.
        internal bool HasDivider(Entity prefab)
        {
            if (prepared.ContainsKey(prefab)) return true;
            if (undivided.Contains(prefab) || !manager.HasBuffer<NetGeometrySection>(prefab)) return false;
            foreach (var section in manager.GetBuffer<NetGeometrySection>(prefab, true))
            {
                if (!IsDividerSection(section) ||
                    !manager.HasBuffer<NetSectionPiece>(section.m_Section)) continue;
                foreach (var piece in manager.GetBuffer<NetSectionPiece>(section.m_Section, true))
                    if (IsDividerRule(piece)) return true;
            }
            return false;
        }

        internal void Prepare(Entity prefab)
        {
            if (undivided.Contains(prefab)) return;
            if (prepared.TryGetValue(prefab, out var known) && IsPrepared(prefab, known)) return;
            var original = manager.GetBuffer<NetGeometrySection>(prefab).ToNativeArray(Unity.Collections.Allocator.Temp);
            var added = new List<Entity>();
            var result = new List<NetGeometrySection>(original.Length + 4);
            try
            {
                bool hasOffsetDivider = false;
                foreach (var section in original)
                    if ((section.m_Flags & (NonSurface | NetSectionFlags.Median)) == 0 &&
                        IsRoadBuilderDividerSection(section))
                    {
                        hasOffsetDivider = true;
                        break;
                    }
                for (int index = 0; index < original.Length; index++)
                {
                    var section = original[index];
                    if (hasOffsetDivider && (section.m_Flags & (NonSurface | NetSectionFlags.Median)) == NetSectionFlags.Median &&
                        IsEmptySection(section) &&
                        (section.m_CompositionAll.m_General & Closed) == 0)
                    {
                        // Road Builder added a second median at the list
                        // midpoint: an empty one, whose name follows the road
                        // it was built from (Highway Median 0 on a highway, Road
                        // Median 0 on a city road, and others). Its mesh would
                        // supply the closed node's vertex matches at a different
                        // lateral position, and its zero-width filler would keep
                        // the junction mesh from being built around the divider
                        // (NodeMeshSideSystem leaves a mesh with a filler alone).
                        var stemOnly = section;
                        stemOnly.m_CompositionAll.m_General |= Closed;
                        stemOnly.m_CompositionAll.m_Left |= Stem;
                        stemOnly.m_CompositionAll.m_Right |= Stem;
                        section.m_CompositionNone.m_General |= Closed;
                        result.Add(section);
                        result.Add(stemOnly);
                        continue;
                    }
                    if (!IsDividerSection(section) ||
                        (section.m_CompositionAll.m_General & Closed) != 0 ||
                        !manager.HasBuffer<NetSectionPiece>(section.m_Section) ||
                        (manager.HasBuffer<NetSubSection>(section.m_Section) &&
                         manager.GetBuffer<NetSubSection>(section.m_Section, true).Length != 0))
                    {
                        result.Add(section);
                        continue;
                    }
                    var rules = new List<NetSectionPiece>();
                    bool hasDivider = false;
                    foreach (var source in manager.GetBuffer<NetSectionPiece>(section.m_Section, true))
                    {
                        var rule = source;
                        if (IsDividerRule(rule))
                        {
                            rule.m_CompositionNone.m_General &= ~JunctionFlags;
                            // The road's divider blocks crosswalks. Where the junction
                            // has crosswalks, the closed divider lets them through,
                            // one on each carriageway, and pedestrians cross over the
                            // closed median, as at the open junction. Where it has
                            // none (removed with the Crosswalk tool, or a plain road
                            // node) the divider still blocks them, as the road's
                            // divider does there, so no unmarked crossing appears.
                            var crossed = rule;
                            crossed.m_CompositionAll.m_General |= CompositionFlags.General.Crosswalk;
                            crossed.m_Flags &= ~NetPieceFlags.BlockCrosswalk;
                            rules.Add(crossed);
                            rule.m_CompositionNone.m_General |= CompositionFlags.General.Crosswalk;
                            hasDivider = true;
                        }
                        else if ((rule.m_Flags & NetPieceFlags.Surface) != 0)
                        {
                            continue;
                        }
                        rules.Add(rule);
                    }
                    if (!hasDivider)
                    {
                        result.Add(section);
                        continue;
                    }

                    Entity variant = manager.CreateEntity(typeof(NetSectionPiece), typeof(NetSubSection));
                    var nativeRules = manager.GetBuffer<NetSectionPiece>(variant);
                    foreach (var rule in rules) nativeRules.Add(rule);
                    added.Add(variant);

                    // Three copies take the original section's position across the
                    // road, and any mask selects exactly one of them: the road's own
                    // section at an open junction and along the road, the closed
                    // variant on a closed junction's two through approaches, and the
                    // road's own section again on a side street end marked as a stem.
                    var open = section;
                    open.m_CompositionNone.m_General |= Closed;
                    var closed = section;
                    closed.m_Section = variant;
                    // A Road Builder divider beside the road's middle keeps its
                    // own side here. Naming it the median would move the closed
                    // junction's middle to the divider, and the game lays a
                    // junction's middle on the middle of its road: the whole
                    // junction would shift sideways by the divider's offset.
                    // The junction's drawn mesh is built around the divider
                    // instead (NodeMeshSides), and the median's fit starts from
                    // the divider (AlignMedianSystem.ReadRoad).
                    closed.m_CompositionAll.m_General |= Closed;
                    closed.m_CompositionNone.m_Left |= Stem;
                    closed.m_CompositionNone.m_Right |= Stem;
                    var stem = section;
                    stem.m_CompositionAll.m_General |= Closed;
                    stem.m_CompositionAll.m_Left |= Stem;
                    stem.m_CompositionAll.m_Right |= Stem;
                    result.Add(open);
                    result.Add(closed);
                    result.Add(stem);
                }
                if (added.Count == 0)
                {
                    undivided.Add(prefab);
                    return;
                }
                // Creating the variants moved the prefab's buffers, so fetch it now.
                var buffer = manager.GetBuffer<NetGeometrySection>(prefab);
                buffer.Clear();
                foreach (var section in result) buffer.Add(section);
                // The game keeps every composition it builds, under its mask, and
                // builds a mask only once, from the sections as they were then. A
                // closed-junction mask built before this road type was prepared (a
                // side street on the frame a city loads, or a tool preview) would
                // keep a composition without the closed variant for the rest of the
                // session. Drop those, so the game builds them again from these
                // sections; a road that still uses one keeps it until it is
                // reselected.
                int dropped = 0;
                var built = manager.HasBuffer<NetGeometryComposition>(prefab)
                    ? manager.GetBuffer<NetGeometryComposition>(prefab) : default;
                for (int i = built.IsCreated ? built.Length - 1 : -1; i >= 0; i--)
                {
                    if ((built[i].m_Mask.m_General & Closed) == 0) continue;
                    built.RemoveAt(i);
                    dropped++;
                }
                if (dropped != 0)
                    Mod.Log.Info($"Road type {prefab.Index}: {dropped} closed-junction composition(s) built before the closed median was prepared will be built again.");
                prepared[prefab] = new PreparedRoad(added);
            }
            finally
            {
                original.Dispose();
            }
        }

        private bool IsPrepared(Entity prefab, PreparedRoad road)
        {
            if (road.Variants.Count == 0) return false;
            foreach (var section in manager.GetBuffer<NetGeometrySection>(prefab, true))
                if (section.m_Section == road.Variants[0]) return true;
            return false;
        }

        private bool IsDividerRule(NetSectionPiece piece)
        {
            if ((piece.m_Flags & BlockerMask) != Divider ||
                (piece.m_CompositionAll.m_General & JunctionFlags) != 0 ||
                (piece.m_CompositionAny.m_General & JunctionFlags) != 0 ||
                !manager.HasComponent<NetPieceData>(piece.m_Piece)) return false;
            return manager.GetComponentData<NetPieceData>(piece.m_Piece).m_Width > 0.1f;
        }

        private sealed class PreparedRoad
        {
            internal readonly List<Entity> Variants;
            internal PreparedRoad(List<Entity> variants) { Variants = variants; }
        }
    }
}
