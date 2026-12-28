using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Game;
using Game.Common;
using Game.Pathfind;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Tools;
using Game.Vehicles;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using CarLane = Game.Net.CarLane;
using ConnectedEdge = Game.Net.ConnectedEdge;
using Curve = Game.Net.Curve;
using Edge = Game.Net.Edge;
using Lane = Game.Net.Lane;
using MasterLane = Game.Net.MasterLane;
using SlaveLane = Game.Net.SlaveLane;
using SubLane = Game.Net.SubLane;

namespace ConditionalMedians2
{
    // A read-only check of the game's lane lists, written to the mod log while
    // diagnostics.txt holds the line lanes=on (the file alone does not start
    // it). It looks for master and slave lanes whose index
    // ranges do not fit the lane list of their owner, names them, and lists the
    // cars that are on one or whose route leads over one. It changes nothing:
    // it only reads components and buffers on the main thread and writes log
    // lines.
    //
    // Why: the game's car navigation reads a lane's owner and the owner's lane
    // list without any check, and trusts the lane's index range. A range that
    // runs past the list makes it read whatever lies behind the list and take
    // that for a lane, which ends the game.
    //
    // What the check mirrors, by the game's method names (game 1.7.0f1).
    //
    // A master lane, when a car's route reaches it
    // (CarNavigationSystem.GetSlaveLaneFromMasterLane and GetRandomLane): the
    // game takes the lane's Owner and then the owner's SubLane list, neither
    // with a check that it exists, and reads the list's entries m_MinIndex to
    // m_MaxIndex, both ends included, without comparing either with the list's
    // length. When no entry of the range allows the car's kind of traffic it
    // picks an index with Random.NextInt(min, max + 1) and reads that entry.
    // With nothing in the range (min = max + 1) the pick is min itself; with
    // min further above max the pick's unsigned width wraps, and the index is
    // anywhere. The second form of GetSlaveLaneFromMasterLane chooses with
    // NetUtils.ChooseClosestLane, which clamps the end of the range to the
    // list and reads the entry at min when it takes nothing, so it adds no
    // read that the check of the first form does not cover.
    //
    // The ranges are not saved. LaneReferencesSystem.UpdateLaneIndicesJob
    // writes them when it sorts an owner's list (the groups first, each master
    // before its slaves, then the single lanes, then the markings), for every
    // owner on its first update after a load and for updated owners after
    // that. A master gets min = its own place + 1 and max = the place of its
    // group's last slave. A slave gets the same two, its own place
    // (m_SubIndex) and the master's place (m_MasterIndex), which is its own
    // place again in a group without a master. So a master with no slave of
    // its group in the list has min = its own place + 1 and max = its own
    // place, and the game's pick reads the entry after it: a single lane or a
    // marking while one follows, and whatever lies behind the list once none
    // does. Markings are added and removed in a later pass
    // (SecondaryLaneReferencesSystem), which leaves the indices as they are.
    //
    // A slave lane: car navigation clamps the end of the range to the list
    // wherever it walks it (CarLaneSelectIterator.CalculateLaneCosts and
    // UpdateOptimalLane, CarNavigationSystem.GetNextLane,
    // NetUtils.ChooseClosestLane), so there an end past the list only shows
    // that the indices are stale. LaneOverlapSystem walks both kinds of range
    // without a clamp the next time the lane is updated. Every entry inside
    // the clamp is read as a lane without a check. Read without a clamp are:
    // - the start of the range, when no lane of the range is taken:
    //   CarLaneSelectIterator.UpdateOptimalLane(ref CarNavigationLane) starts
    //   from m_MinIndex and reads the list at the index it ends with, and
    //   NetUtils.ChooseClosestLane returns m_MinIndex for
    //   CarNavigationSystem.UpdateSlaveLane, which reads the list there;
    // - m_MasterIndex: CarNavigationSystem.IsContinuous and IsBlockedLane and
    //   PathUtils.GetMasterLane read the list at it.
    // (The lane selection also counts its cost entries by the clamped range,
    // which goes wrong once a range starts more than one past its end.)
    //
    // A component that the game reads without a check on an entity that lacks
    // it comes back as other memory of that entity's chunk, not as an error.
    public sealed partial class LaneListDiagnostics : GameSystemBase
    {
        // Seconds between the first update after a load and the first scan,
        // between scans during the first ten minutes, and between scans later
        // or after a scan that has taken long.
        private const float FirstDelay = 2f;
        private const float ShortInterval = 10f;
        private const float LongInterval = 60f;
        private const float ShortIntervalSeconds = 600f;
        private const double SlowMilliseconds = 250.0;
        // Detail lines per load. Every one is open to a FATAL lane; the other
        // bad lanes share the first MaximumPlainLines, so that a flood of them
        // cannot keep a lane that turns FATAL later from being named.
        private const int MaximumDetailLines = 60;
        private const int MaximumPlainLines = 40;
        // Lane lists written out in full, per load (shared the same way), and
        // entries of one list.
        private const int MaximumListLines = 8;
        private const int MaximumPlainListLines = 4;
        private const int MaximumListEntries = 80;
        private const int MaximumEntryNotes = 6;
        // New bad lanes named in the summary line, ahead of their detail lines.
        private const int MaximumNamedLanes = 12;
        private const int MaximumCarLines = 20;
        private const int MaximumCarLinesPerLoad = 200;
        private const int MaximumDescribeFailures = 3;
        private const int MaximumIndexWaits = 10;
        // The game's entity store holds 16384 blocks of 8192 entities. Its own
        // range check is left out of the release player, so an index outside
        // that range must never reach EntityManager.Exists.
        private const int EntityIndexLimit = 134217728;
        // A lane's indices are 16 bits wide, so the game can address no longer
        // list. A longer one is not believed and not read; neither is a path
        // of more elements than any route has.
        private const int MaximumListLength = 65536;
        private const int MaximumPathLength = 1000000;

        private const int OwnerUnread = 0;
        private const int OwnerMissing = 1;
        private const int OwnerWithoutList = 2;
        private const int OwnerWithList = 3;
        private const int OwnerListUnreadable = 4;
        // The lane has no Owner component at all.
        private const int OwnerNone = 5;

        // What is wrong with a lane, by kind, for the summary line's counts.
        private const int KindOwner = 1;
        private const int KindUnlisted = 2;
        private const int KindStale = 4;
        private const int KindEmpty = 8;
        private const int KindPastEnd = 16;
        private const int KindDeadEntry = 32;
        private const int KindOddEntry = 64;
        private const int KindIncomplete = 128;
        private static readonly string[] KindNames =
        {
            "owner or lane list missing", "not in its owner's list", "indices not for the list as it is",
            "empty range", "read past the end of the list", "entry that does not exist", "wrong entry",
            "lane without Lane or Curve"
        };

        // Components a master or slave lane lacks.
        private const int MissingOwner = 1;
        private const int MissingLane = 2;
        private const int MissingCurve = 4;

        // How a car comes to a bad lane, nearest first.
        private const int ViaNone = 0;
        private const int ViaCurrent = 1;
        private const int ViaChange = 2;
        private const int ViaNavigation = 3;
        private const int ViaPath = 4;
        private const int NearnessStep = 10000000;

        private static readonly CultureInfo Plain = CultureInfo.InvariantCulture;
        private static readonly Comparison<Finding> ByPriority = (a, b) =>
            a.Fatal != b.Fatal ? (a.Fatal ? -1 : 1) : a.Ordinal.CompareTo(b.Ordinal);
        private static readonly Comparison<CarHit> ByNearness = (a, b) =>
            a.Fatal != b.Fatal ? (a.Fatal ? -1 : 1) : a.Via != b.Via ? a.Via.CompareTo(b.Via) : a.Ahead.CompareTo(b.Ahead);

        private struct Finding
        {
            internal Entity Lane;
            internal Entity Owner;
            internal bool Master;
            internal bool Ownerless;
            internal bool Fatal;
            // How many bad lanes of the same owner this scan found before it.
            internal int Ordinal;
        }

        // A car on a bad lane or bound for one: how it comes to the lane, how
        // far ahead the lane is (navigation lanes, or path elements after the
        // path's next one), and for a path the next element, the element that
        // names the lane and the path's length.
        private struct CarHit
        {
            internal Entity Car;
            internal Entity Lane;
            internal int Via;
            internal int Ahead;
            internal int Next;
            internal int Element;
            internal int Length;
            internal bool Fatal;
            internal PathFlags State;
        }

        // A car that has had a line, with the lane and how near it was.
        private struct CarSeen
        {
            internal Entity Lane;
            internal int Nearness;
        }

        private struct MasterSeen
        {
            internal MasterLane Range;
            internal Entity Owner;
        }

        private struct OwnerList
        {
            internal int State;
            internal int Length;
            internal DynamicBuffer<SubLane> List;
        }

        private MedianSystem medians;
        private MedianLaneBlockSystem blocks;
        private PrefabSystem prefabs;
        private EntityQuery masters;
        private EntityQuery slaves;
        private EntityQuery incompleteLanes;
        private EntityQuery cars;
        private readonly System.Diagnostics.Stopwatch watch = new System.Diagnostics.Stopwatch();

        // Everything below is reset when a city starts to load.
        private bool started;
        private bool stopped;
        private bool carsOff;
        private bool describeOff;
        private bool capNoted;
        private bool plainCapNoted;
        private bool carCapNoted;
        // Whether the check was already on when the city loaded, so that
        // "after the load" is true of the times in the log.
        private bool sinceLoad;
        private float startedAt;
        private float nextScan;
        private int scans;
        private int detailLines;
        private int plainLines;
        private int listLines;
        private int plainListLines;
        private int carLines;
        private int describeFailures;
        // The game's pass that computes the index ranges, and its version at
        // the first update after the load.
        private Game.Net.LaneReferencesSystem indexPass;
        private uint indexVersion;
        private int indexWaits;
        private readonly HashSet<Entity> reported = new HashSet<Entity>();
        private readonly HashSet<Entity> reportedFatal = new HashSet<Entity>();
        private readonly HashSet<Entity> listedOwners = new HashSet<Entity>();
        private readonly Dictionary<Entity, CarSeen> listedCars = new Dictionary<Entity, CarSeen>();
        // The bad lanes the cars were last checked against, when, and what
        // that found.
        private int walkedCount = -1;
        private int walkedFatal;
        private uint walkedSignature;
        private int walkedHeading;
        private float walkedAt;
        private float nextCarWalk;

        // One scan's master and slave lanes, so that a list entry that is one
        // of them is known without asking the game again; the owners' lane
        // lists as read; and the lanes that lack a component. All are emptied
        // when the scan ends. Nothing is created, removed or moved during a
        // scan, so a list read once stays where it is.
        private Dictionary<Entity, MasterSeen> masterSeen = new Dictionary<Entity, MasterSeen>();
        private Dictionary<Entity, uint> slaveGroups = new Dictionary<Entity, uint>();
        private Dictionary<Entity, OwnerList> owners = new Dictionary<Entity, OwnerList>();
        private int masterRoom;
        private int slaveRoom;
        private int ownerRoom;
        private readonly Dictionary<Entity, int> incomplete = new Dictionary<Entity, int>();

        // One scan's results.
        private readonly HashSet<Entity> bad = new HashSet<Entity>();
        private readonly HashSet<Entity> fatalLanes = new HashSet<Entity>();
        private readonly List<Finding> findings = new List<Finding>();
        private readonly List<CarHit> carHits = new List<CarHit>();
        private readonly Dictionary<Entity, int> ownerCounts = new Dictionary<Entity, int>();
        private readonly int[] kindCounts = new int[KindNames.Length];
        private uint badSignature;
        private int badSlaveLanes;
        private int carCount;
        private int unreadPaths;

        // The lane list read last, kept while the next lanes have the same
        // owner.
        private Entity cachedOwner;
        private OwnerList cached;

        // What the check of one lane found. The words are only written down
        // (describing) for the lanes that get a detail line.
        private bool describing;
        private bool isBad;
        private bool isFatal;
        private int kinds;
        private int seenOwner;
        private int seenLength;
        private int seenPosition;
        private readonly StringBuilder wrong = new StringBuilder();

        protected override void OnCreate()
        {
            base.OnCreate();
            medians = World.GetOrCreateSystemManaged<MedianSystem>();
            blocks = World.GetOrCreateSystemManaged<MedianLaneBlockSystem>();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            // The game reads a master or slave lane's owner whether or not the
            // lane has the other parts of a lane, so only the owner is asked
            // for here; the lanes that lack a part come from the third query.
            masters = GetEntityQuery(ComponentType.ReadOnly<MasterLane>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            slaves = GetEntityQuery(ComponentType.ReadOnly<SlaveLane>(), ComponentType.ReadOnly<Owner>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            incompleteLanes = GetEntityQuery(Lacking<Owner>(), Lacking<Lane>(), Lacking<Curve>());
            cars = GetEntityQuery(ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<PathOwner>(),
                ComponentType.ReadOnly<PathElement>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
        }

        // Master and slave lanes without one component.
        private static EntityQueryDesc Lacking<T>() => new EntityQueryDesc
        {
            Any = new[] { ComponentType.ReadOnly<MasterLane>(), ComponentType.ReadOnly<SlaveLane>() },
            None = new[] { ComponentType.ReadOnly<T>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
        };

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            started = false;
            stopped = false;
            carsOff = false;
            describeOff = false;
            capNoted = false;
            plainCapNoted = false;
            carCapNoted = false;
            sinceLoad = MedianDiagnostics.Lanes;
            scans = 0;
            detailLines = 0;
            plainLines = 0;
            listLines = 0;
            plainListLines = 0;
            carLines = 0;
            describeFailures = 0;
            indexPass = null;
            indexVersion = 0;
            indexWaits = 0;
            reported.Clear();
            reportedFatal.Clear();
            listedOwners.Clear();
            listedCars.Clear();
            walkedCount = -1;
            walkedFatal = 0;
            walkedSignature = 0;
            walkedHeading = 0;
            walkedAt = 0f;
            nextCarWalk = 0f;
            ClearScan();
        }

        protected override void OnUpdate()
        {
            if (!MedianDiagnostics.Lanes || stopped) return;
            var game = GameManager.instance;
            if (game == null || game.gameMode != GameMode.Game || game.isGameLoading) return;
            float now = UnityEngine.Time.unscaledTime;
            try
            {
                Step(now);
            }
            catch (Exception exception)
            {
                // Reported once; the scan stays off until the next load.
                stopped = true;
                ClearScan();
                Mod.Log.Warn("DIAG lane lists: the scan failed and stays off until the next city is loaded: " + exception);
            }
        }

        private void Step(float now)
        {
            if (!started)
            {
                // The first update after the city has finished loading.
                started = true;
                startedAt = now;
                nextScan = now + FirstDelay;
                indexPass = World.GetExistingSystemManaged<Game.Net.LaneReferencesSystem>();
                indexVersion = indexPass != null ? indexPass.LastSystemVersion : 0u;
                return;
            }
            if (now < nextScan) return;
            // The game computes every index range on its first lane reference
            // update after a load. The first scan waits until that system has
            // run since the load finished, for some seconds at most.
            if (scans == 0 && indexPass != null && indexPass.LastSystemVersion == indexVersion &&
                indexWaits < MaximumIndexWaits)
            {
                indexWaits++;
                nextScan = now + 1f;
                return;
            }
            nextScan = now + Scan(now);
        }

        // One scan. Returns the seconds until the next.
        private float Scan(float now)
        {
            scans++;
            ClearScan();
            int masterCount, slaveCount, badMasters = 0, fatalMasters = 0, badSlaves = 0, fatalSlaves = 0;

            watch.Restart();
            using (var masterLanes = masters.ToEntityArray(Allocator.Temp))
            using (var masterRanges = masters.ToComponentDataArray<MasterLane>(Allocator.Temp))
            using (var masterOwners = masters.ToComponentDataArray<Owner>(Allocator.Temp))
            using (var slaveLanes = slaves.ToEntityArray(Allocator.Temp))
            using (var slaveRanges = slaves.ToComponentDataArray<SlaveLane>(Allocator.Temp))
            using (var slaveOwners = slaves.ToComponentDataArray<Owner>(Allocator.Temp))
            {
                masterCount = Math.Min(masterLanes.Length, Math.Min(masterRanges.Length, masterOwners.Length));
                slaveCount = Math.Min(slaveLanes.Length, Math.Min(slaveRanges.Length, slaveOwners.Length));
                MakeRoom(masterCount, slaveCount);
                for (int i = 0; i < masterCount; i++)
                    masterSeen[masterLanes[i]] = new MasterSeen { Range = masterRanges[i], Owner = masterOwners[i].m_Owner };
                for (int i = 0; i < slaveCount; i++) slaveGroups[slaveLanes[i]] = slaveRanges[i].m_Group;
                ReadIncomplete();
                for (int i = 0; i < masterCount; i++)
                {
                    BeginLane();
                    CheckMaster(masterLanes[i], masterRanges[i], masterOwners[i].m_Owner);
                    if (!isBad) continue;
                    badMasters++;
                    if (isFatal) fatalMasters++;
                    Collect(masterLanes[i], masterOwners[i].m_Owner, true, false);
                }
                for (int i = 0; i < slaveCount; i++)
                {
                    BeginLane();
                    CheckSlave(slaveLanes[i], slaveRanges[i], slaveOwners[i].m_Owner);
                    if (!isBad) continue;
                    badSlaves++;
                    if (isFatal) fatalSlaves++;
                    Collect(slaveLanes[i], slaveOwners[i].m_Owner, false, false);
                }
            }
            // The lanes without an owner, which the two queries leave out and
            // the game reads all the same.
            if (incomplete.Count != 0)
                foreach (var pair in incomplete)
                {
                    if ((pair.Value & MissingOwner) == 0) continue;
                    bool master = EntityManager.HasComponent<MasterLane>(pair.Key);
                    BeginLane();
                    CheckOwnerless(pair.Value);
                    if (master)
                    {
                        masterCount++;
                        badMasters++;
                        fatalMasters++;
                    }
                    else
                    {
                        slaveCount++;
                        badSlaves++;
                        fatalSlaves++;
                    }
                    Collect(pair.Key, Entity.Null, master, true);
                }
            watch.Stop();
            double milliseconds = watch.Elapsed.TotalMilliseconds;

            // Only the lanes' part decides the interval: it is the part every
            // scan has. The first scan also sets up its tables, so its time is
            // not counted. A later scan over the limit puts the next one off.
            bool slowScan = milliseconds > SlowMilliseconds;
            float interval = (slowScan && scans > 1) || now - startedAt >= ShortIntervalSeconds ? LongInterval : ShortInterval;
            bool walk = bad.Count != 0 && !carsOff && (bad.Count != walkedCount || fatalLanes.Count != walkedFatal ||
                badSignature != walkedSignature || now >= nextCarWalk);

            // The lanes are logged before anything else is read: the summary
            // with the new bad lanes by number, which needs no further read,
            // then each of them in full at once, and only then the cars. So
            // whatever happens later in the scan, the lanes are in the log.
            OrderFindings();
            var summary = new StringBuilder();
            summary.Append("DIAG lane lists: scan ").Append(scans).Append(", ").Append((now - startedAt).ToString("F0", Plain))
                .Append(" s after ").Append(sinceLoad ? "the load" : "the check was switched on").Append(": ")
                .Append(masterCount).Append(" master lanes (").Append(badMasters).Append(" bad");
            if (fatalMasters != 0) summary.Append(", ").Append(fatalMasters).Append(" of them FATAL");
            summary.Append("), ").Append(slaveCount).Append(" slave lanes (").Append(badSlaves).Append(" bad");
            if (fatalSlaves != 0) summary.Append(", ").Append(fatalSlaves).Append(" of them FATAL");
            summary.Append(')');
            if (bad.Count == 0)
                summary.Append(", 0 car(s) heading for a bad lane; ").Append(milliseconds.ToString("F0", Plain)).Append(" ms");
            else
            {
                summary.Append("; by kind:");
                bool first = true;
                for (int i = 0; i < kindCounts.Length; i++)
                {
                    if (kindCounts[i] == 0) continue;
                    summary.Append(first ? " " : ", ").Append(kindCounts[i]).Append(' ').Append(KindNames[i]);
                    first = false;
                }
                summary.Append("; ").Append(milliseconds.ToString("F0", Plain)).Append(" ms for the lanes; ");
                if (walk) summary.Append("the cars follow");
                else if (carsOff) summary.Append("the cars are no longer checked");
                else if (walkedCount < 0) summary.Append("the cars were not checked");
                else
                    summary.Append("the cars were checked ").Append((now - walkedAt).ToString("F0", Plain)).Append(" s ago (")
                        .Append(walkedHeading).Append(" on or heading for a bad lane)");
            }
            if (slowScan)
                summary.Append(scans > 1 ? "; that is over 250 ms, so the next scan comes in 60 s"
                    : "; that is over 250 ms, which is not counted for the first scan");
            if (scans == 1 && indexWaits >= MaximumIndexWaits)
                summary.Append("; the game's lane index pass was not seen to run since the load");
            if (findings.Count != 0)
            {
                summary.Append("; not described before, or not as FATAL:");
                int named = Math.Min(findings.Count, MaximumNamedLanes);
                for (int i = 0; i < named; i++)
                {
                    var finding = findings[i];
                    summary.Append(i == 0 ? " " : ", ").Append(finding.Master ? "master " : "slave ").Append(Id(finding.Lane));
                    if (finding.Fatal) summary.Append(" FATAL");
                    if (finding.Ownerless) summary.Append(" without owner");
                    else summary.Append(" of owner ").Append(Id(finding.Owner));
                }
                if (findings.Count > named) summary.Append(" and others");
            }
            Mod.Log.Info(summary.ToString());
            DescribeFindings();

            if (walk) WalkCars(now);
            ClearScan();
            return interval;
        }

        // Empties what one scan gathered.
        private void ClearScan()
        {
            masterSeen.Clear();
            slaveGroups.Clear();
            owners.Clear();
            incomplete.Clear();
            bad.Clear();
            fatalLanes.Clear();
            findings.Clear();
            carHits.Clear();
            ownerCounts.Clear();
            Array.Clear(kindCounts, 0, kindCounts.Length);
            badSignature = 0;
            badSlaveLanes = 0;
            carCount = 0;
            unreadPaths = 0;
            cachedOwner = Entity.Null;
            cached = default;
            describing = false;
            wrong.Clear();
        }

        // The scan's tables are made once for the city's size and then kept,
        // so that filling them does not grow them step by step.
        private void MakeRoom(int masterCount, int slaveCount)
        {
            if (masterCount > masterRoom)
            {
                masterRoom = masterCount + masterCount / 8 + 64;
                masterSeen = new Dictionary<Entity, MasterSeen>(masterRoom);
            }
            if (slaveCount > slaveRoom)
            {
                slaveRoom = slaveCount + slaveCount / 8 + 64;
                slaveGroups = new Dictionary<Entity, uint>(slaveRoom);
            }
            int ownerCount = (masterCount + slaveCount) / 2;
            if (ownerCount > ownerRoom)
            {
                ownerRoom = ownerCount + ownerCount / 8 + 64;
                owners = new Dictionary<Entity, OwnerList>(ownerRoom);
            }
        }

        // The master and slave lanes that lack an owner, a Lane or a Curve.
        // There are none in a sound city. They came out of a query just now,
        // so they exist.
        private void ReadIncomplete()
        {
            if (incompleteLanes.IsEmptyIgnoreFilter) return;
            using (var lanes = incompleteLanes.ToEntityArray(Allocator.Temp))
                for (int i = 0; i < lanes.Length; i++)
                {
                    Entity lane = lanes[i];
                    int missing = (EntityManager.HasComponent<Owner>(lane) ? 0 : MissingOwner) |
                        (EntityManager.HasComponent<Lane>(lane) ? 0 : MissingLane) |
                        (EntityManager.HasComponent<Curve>(lane) ? 0 : MissingCurve);
                    if (missing != 0) incomplete[lane] = missing;
                }
        }

        private void BeginLane()
        {
            isBad = false;
            isFatal = false;
            kinds = 0;
            seenOwner = OwnerUnread;
            seenLength = -1;
            seenPosition = -1;
        }

        // A bad lane goes into the scan's set and counts, and into the list of
        // lanes to describe when it has had no detail line yet (or had one
        // before it became fatal) and its share of the lines is not used up.
        private void Collect(Entity lane, Entity owner, bool master, bool ownerless)
        {
            if (isFatal) fatalLanes.Add(lane);
            if (!bad.Add(lane)) return;
            for (int i = 0; i < kindCounts.Length; i++)
                if ((kinds & (1 << i)) != 0) kindCounts[i]++;
            badSignature += (uint)lane.Index * 2654435761u + (uint)lane.Version;
            if (!master) badSlaveLanes++;
            if (reported.Contains(lane) && !(isFatal && !reportedFatal.Contains(lane))) return;
            if (describeOff || detailLines >= MaximumDetailLines || (!isFatal && plainLines >= MaximumPlainLines)) return;
            findings.Add(new Finding { Lane = lane, Owner = owner, Master = master, Ownerless = ownerless, Fatal = isFatal });
        }

        private void Flag(bool fatal, int kind, string what)
        {
            isBad = true;
            if (fatal) isFatal = true;
            kinds |= kind;
            if (what == null) return;
            if (wrong.Length != 0) wrong.Append("; ");
            wrong.Append(what);
        }

        private void FlagMissing(int missing)
        {
            if ((missing & MissingLane) != 0)
                Flag(false, KindIncomplete, describing ? "it has no Lane component, which the game reads without a check where it compares lanes' ends" : null);
            if ((missing & MissingCurve) != 0)
                Flag(false, KindIncomplete, describing ? "it has no Curve component, which the game reads without a check where it measures lanes" : null);
        }

        private void CheckOwnerless(int missing)
        {
            seenOwner = OwnerNone;
            Flag(true, KindOwner, describing ? "it has no Owner component, and the game reads a lane's owner without a check and " +
                "takes other memory for it: FATAL" : null);
            FlagMissing(missing);
        }

        // Flags an owner that has no lane list to read. True when it has one.
        private bool Usable(int state, int length)
        {
            if (state == OwnerMissing)
            {
                Flag(true, KindOwner, describing ? "its owner does not exist, and the game reads the owner's lane list without a check: FATAL" : null);
                return false;
            }
            if (state == OwnerWithoutList)
            {
                Flag(true, KindOwner, describing ? "its owner has no lane list, and the game reads that list without a check: FATAL" : null);
                return false;
            }
            seenLength = length;
            if (state != OwnerWithList)
            {
                Flag(true, KindOwner, describing ? $"its owner's lane list claims {length} entries, more than a lane's indices can " +
                    "address, so it is not believed and was not read: FATAL" : null);
                return false;
            }
            if (length == 0)
            {
                Flag(true, KindOwner, describing ? "its owner's lane list is empty, so any entry the game reads lies past its end: FATAL" : null);
                return false;
            }
            return true;
        }

        // Reads what the game would read for a master lane: its owner, the
        // owner's lane list, and the entries of the lane's range.
        private void CheckMaster(Entity lane, MasterLane master, Entity owner)
        {
            int min = master.m_MinIndex;
            int max = master.m_MaxIndex;
            if (incomplete.Count != 0 && incomplete.TryGetValue(lane, out int missing)) FlagMissing(missing);
            seenOwner = ReadList(owner, out var list, out int length);
            if (!Usable(seenOwner, length)) return;
            int position = Position(list, length, lane, min - 1);
            seenPosition = position;
            if (position < 0)
                Flag(false, KindUnlisted, describing ? "its owner's lane list does not name it" : null);
            else if (position != min - 1)
                Flag(false, KindStale, describing ? $"the list names it at {position}, but its range starts at {min} and not at {position + 1}: " +
                    "the indices were not computed for the list as it is now" : null);

            if (min > max)
            {
                // No slave in the range: the loop reads nothing and the
                // fallback picks from [min, max + 1).
                if (min != max + 1)
                    Flag(true, KindEmpty | KindPastEnd, describing ? $"no slave lane in its range (min {min} is above max {max}), and the game's fallback then " +
                        "picks an entry anywhere, far outside the list (its random pick wraps when min is above max + 1): FATAL" : null);
                else if (min >= length)
                    Flag(true, KindEmpty | KindPastEnd, describing ? $"no slave lane in its range (min {min} is above max {max}); the game's fallback reads " +
                        $"entry {min}, past the end of the list of {length}: FATAL" : null);
                else
                {
                    Entity taken = list[min].m_SubLane;
                    if (!Alive(taken))
                        Flag(true, KindEmpty | KindDeadEntry, describing ? $"no slave lane in its range (min {min} is above max {max}); the game's fallback reads " +
                            $"entry {min}, inside the list of {length}, which names {Id(taken)}, an entity that does not exist: FATAL" : null);
                    else
                        Flag(false, KindEmpty, describing ? $"no slave lane in its range (min {min} is above max {max}); the game's fallback reads " +
                            $"entry {min}, inside the list of {length}, and takes {What(taken)} for the lane to drive on. " +
                            $"{length - min} of the list's entries lie from there to its end, and the read turns FATAL once none does, for example when " +
                            "markings or single lanes at the end of the list are removed without the indices being computed again" : null);
                }
                return;
            }

            if (max >= length)
                Flag(true, KindPastEnd, describing ? $"its range {min} to {max} runs past the end of the list of {length}: the game reads " +
                    $"entries {Math.Max(min, length)} to {max} behind the list: FATAL" : null);
            WalkRange(list, length, min, max, master.m_Group);
        }

        // Reads a slave lane's owner and lane list, and compares the indices
        // the game reads without a clamp with the list's length.
        private void CheckSlave(Entity lane, SlaveLane slave, Entity owner)
        {
            int min = slave.m_MinIndex;
            int max = slave.m_MaxIndex;
            int own = slave.m_SubIndex;
            int masterIndex = slave.m_MasterIndex;
            if (incomplete.Count != 0 && incomplete.TryGetValue(lane, out int missing)) FlagMissing(missing);
            seenOwner = ReadList(owner, out var list, out int length);
            if (!Usable(seenOwner, length)) return;
            int position = Position(list, length, lane, own);
            seenPosition = position;
            bool stale = position != own;
            if (position < 0)
                Flag(false, KindUnlisted, describing ? "its owner's lane list does not name it" : null);
            else if (position != own)
                Flag(false, KindStale, describing ? $"the list names it at {position}, but its own index says {own}: " +
                    "the indices were not computed for the list as it is now" : null);
            else if (position < min || position > max)
                Flag(false, KindStale, describing ? $"its own place {position} lies outside its range {min} to {max}" : null);

            // The start of the range, read without a clamp when no lane of the
            // range is taken (UpdateOptimalLane, ChooseClosestLane).
            if (min >= length)
                Flag(true, KindPastEnd, describing ? $"its range starts at {min}, past the end of the list of {length}, and the game reads that " +
                    "entry without a clamp when it takes no lane of the range: FATAL" : null);
            else if (min > max)
                Flag(false, KindEmpty, describing ? $"its range is empty (min {min} is above max {max}); the game then takes entry {min} of the list as the lane" : null);
            // The end of the range is clamped where car navigation walks it.
            if (max >= length && min <= max)
                Flag(false, KindStale, describing ? $"its range ends at {max}, past the end of the list of {length}; car navigation clamps that end, " +
                    "but the indices were not computed for the list as it is now, and the game's lane overlap pass walks the range " +
                    "without a clamp the next time the lane is updated" : null);

            // The master index, read without a clamp (IsContinuous,
            // IsBlockedLane, GetMasterLane). It names the group's master, or
            // the slave itself in a group without one.
            bool walked = false;
            if (masterIndex >= length)
                Flag(true, KindPastEnd, describing ? $"its master index {masterIndex} lies past the end of the list of {length}, and the game " +
                    "reads that entry without a clamp: FATAL" : null);
            else
            {
                Entity named = list[masterIndex].m_SubLane;
                if (named == lane)
                {
                    // A group without a master.
                }
                else if (masterSeen.TryGetValue(named, out var seen))
                {
                    if (seen.Range.m_Group != slave.m_Group)
                        Flag(false, KindOddEntry, describing ? $"its master index {masterIndex} names the master lane of group {seen.Range.m_Group}, not of this lane's group {slave.m_Group}" : null);
                    else
                        // The master's check reads the entries of this very range.
                        walked = seen.Owner == owner && seen.Range.m_MinIndex == slave.m_MinIndex && seen.Range.m_MaxIndex == slave.m_MaxIndex;
                }
                else if (!Alive(named))
                    Flag(false, KindOddEntry, describing ? $"its master index {masterIndex} names {Id(named)}, an entity that does not exist" : null);
                else if (!EntityManager.HasComponent<MasterLane>(named))
                    Flag(false, KindOddEntry, describing ? $"its master index {masterIndex} names {What(named)}, which is neither a master lane nor the lane itself" : null);
                else
                {
                    uint group = EntityManager.GetComponentData<MasterLane>(named).m_Group;
                    if (group != slave.m_Group)
                        Flag(false, KindOddEntry, describing ? $"its master index {masterIndex} names the master lane of group {group}, not of this lane's group {slave.m_Group}" : null);
                }
            }

            // The entries of the range, which car navigation reads as lanes
            // without a check: once per group, by its first slave, where no
            // master's check has read the same range (a group without a
            // master, or indices that do not agree), and by every slave whose
            // indices are stale.
            if (!walked && (own == min || stale)) WalkRange(list, length, min, max, slave.m_Group);
        }

        // The entries of a range as far as the list goes. The game takes each
        // for a slave lane of the group.
        private void WalkRange(DynamicBuffer<SubLane> list, int length, int min, int max, uint group)
        {
            int last = Math.Min(max, length - 1);
            int notes = 0;
            for (int i = min; i <= last; i++)
            {
                Entity entry = list[i].m_SubLane;
                bool note = describing && notes < MaximumEntryNotes;
                if (slaveGroups.TryGetValue(entry, out uint known))
                {
                    if (known != group)
                        Flag(false, KindOddEntry, note ? $"entry {i} of its range, {Id(entry)}, is a slave lane of group {known}, not of this lane's group {group}" : null);
                    else if (incomplete.Count != 0 && incomplete.TryGetValue(entry, out int missing) && (missing & (MissingLane | MissingCurve)) != 0)
                        Flag(false, KindOddEntry, note ? $"entry {i} of its range, {What(entry)}, lacks a component the game reads without a check" : null);
                    else continue;
                }
                else if (!Alive(entry))
                    Flag(true, KindDeadEntry, note ? $"entry {i} of its range names {Id(entry)}, an entity that does not exist, and the game " +
                        "reads the entries of a range without a check: FATAL" : null);
                else if (!EntityManager.HasComponent<SlaveLane>(entry))
                    Flag(false, KindOddEntry, note ? $"entry {i} of its range, {What(entry)}, is not a slave lane" : null);
                else
                {
                    // A slave lane the scan's query left out: deleted this frame, or a tool's preview.
                    uint other = EntityManager.GetComponentData<SlaveLane>(entry).m_Group;
                    if (other == group) continue;
                    Flag(false, KindOddEntry, note ? $"entry {i} of its range, {Id(entry)}, is a slave lane of group {other}, not of this lane's group {group}" : null);
                }
                notes++;
            }
            if (describing && notes > MaximumEntryNotes)
                Flag(false, 0, $"{notes - MaximumEntryNotes} more entries of its range are wrong in the same ways");
        }

        // The owner's lane list, or why there is none to read. Each owner is
        // asked about once per scan.
        private int ReadList(Entity owner, out DynamicBuffer<SubLane> list, out int length)
        {
            if (cached.State == OwnerUnread || owner != cachedOwner)
            {
                if (!owners.TryGetValue(owner, out var read))
                {
                    read = default;
                    if (!Alive(owner)) read.State = OwnerMissing;
                    else if (!EntityManager.HasBuffer<SubLane>(owner)) read.State = OwnerWithoutList;
                    else
                    {
                        read.List = EntityManager.GetBuffer<SubLane>(owner, true);
                        read.Length = read.List.Length;
                        read.State = read.Length < 0 || read.Length > MaximumListLength ? OwnerListUnreadable : OwnerWithList;
                    }
                    owners[owner] = read;
                }
                cachedOwner = owner;
                cached = read;
            }
            list = cached.List;
            length = cached.Length;
            return cached.State;
        }

        // Where the list names the lane: first where its indices say, then
        // anywhere.
        private static int Position(DynamicBuffer<SubLane> list, int length, Entity lane, int expected)
        {
            if (expected >= 0 && expected < length && list[expected].m_SubLane == lane) return expected;
            for (int i = 0; i < length; i++)
                if (list[i].m_SubLane == lane) return i;
            return -1;
        }

        // Whether an entity read out of a component or a buffer exists. Every
        // such entity passes this before anything else is asked about it.
        private bool Alive(Entity entity) =>
            entity.Index >= 0 && entity.Index < EntityIndexLimit && entity.Version > 0 && EntityManager.Exists(entity);

        // The order in which this scan's new bad lanes get their detail lines:
        // fatal ones first, and the first lane of every owner before any
        // owner's second, so that one owner with many bad lanes does not use
        // up all the lines.
        private void OrderFindings()
        {
            if (findings.Count < 2) return;
            ownerCounts.Clear();
            for (int i = 0; i < findings.Count; i++)
            {
                var finding = findings[i];
                ownerCounts.TryGetValue(finding.Owner, out int before);
                ownerCounts[finding.Owner] = before + 1;
                finding.Ordinal = before;
                findings[i] = finding;
            }
            findings.Sort(ByPriority);
        }

        // The detail lines, as far as the load's share of them goes.
        private void DescribeFindings()
        {
            for (int i = 0; i < findings.Count; i++)
            {
                if (describeOff || detailLines >= MaximumDetailLines) break;
                // The fatal ones come first, so only others are left here.
                if (!findings[i].Fatal && plainLines >= MaximumPlainLines) break;
                Describe(findings[i]);
            }
            if (detailLines >= MaximumDetailLines)
            {
                if (!capNoted)
                    Mod.Log.Info($"DIAG lane lists: {MaximumDetailLines} bad lanes have been described since the load; more are only counted.");
                capNoted = true;
            }
            else if (plainLines >= MaximumPlainLines && !plainCapNoted)
            {
                plainCapNoted = true;
                Mod.Log.Info($"DIAG lane lists: {MaximumPlainLines} bad lanes that are not FATAL have been described since the load; more of " +
                    $"them are only counted. FATAL lanes are still described, up to {MaximumDetailLines} lines in all.");
            }
        }

        // One bad lane's line, logged at once. The lane came out of a query
        // in this scan, so it exists.
        private void Describe(Finding finding)
        {
            Entity lane = finding.Lane;
            bool again = !reported.Add(lane);
            if (finding.Fatal) reportedFatal.Add(lane);
            else plainLines++;
            detailLines++;
            var text = new StringBuilder();
            text.Append("DIAG lane lists: bad ").Append(finding.Master ? "master" : "slave").Append(" lane ").Append(Id(lane));
            if (finding.Fatal) text.Append(again ? " FATAL (described before, when it was not)" : " FATAL");
            bool wroteWrong = false;
            int ownerState = OwnerUnread;
            int focus = 0;
            wrong.Clear();
            try
            {
                // The check again, this time with what is wrong written down.
                // What it saw of the owner is taken from this run of it alone.
                MasterLane master = default;
                SlaveLane slave = default;
                BeginLane();
                describing = true;
                if (finding.Master && EntityManager.HasComponent<MasterLane>(lane))
                    master = EntityManager.GetComponentData<MasterLane>(lane);
                if (!finding.Master && EntityManager.HasComponent<SlaveLane>(lane))
                    slave = EntityManager.GetComponentData<SlaveLane>(lane);
                if (finding.Ownerless)
                {
                    incomplete.TryGetValue(lane, out int missing);
                    CheckOwnerless(missing);
                }
                else if (finding.Master)
                {
                    if (EntityManager.HasComponent<MasterLane>(lane)) CheckMaster(lane, master, finding.Owner);
                }
                else if (EntityManager.HasComponent<SlaveLane>(lane)) CheckSlave(lane, slave, finding.Owner);
                describing = false;
                if (seenOwner == OwnerUnread) seenOwner = ReadList(finding.Owner, out _, out seenLength);
                ownerState = seenOwner;
                int length = seenLength;
                int position = seenPosition;
                focus = position >= 0 ? position : finding.Master ? master.m_MinIndex : slave.m_SubIndex;

                text.Append(" (").Append(Name(lane)).Append(')');
                if (EntityManager.HasComponent<CarLane>(lane))
                {
                    var car = EntityManager.GetComponentData<CarLane>(lane);
                    text.Append(" car lane [").Append(car.m_Flags).Append("] speed limit ")
                        .Append(car.m_SpeedLimit.ToString("F2", Plain)).Append(" m/s");
                }
                if (EntityManager.HasComponent<Curve>(lane))
                {
                    var curve = EntityManager.GetComponentData<Curve>(lane).m_Bezier;
                    text.Append(" from ").Append(P(curve.a)).Append(" to ").Append(P(curve.d));
                }
                if (finding.Master)
                    text.Append(" | MasterLane group ").Append(master.m_Group).Append(" flags [").Append(master.m_Flags)
                        .Append("] min ").Append(master.m_MinIndex).Append(" max ").Append(master.m_MaxIndex);
                else
                    text.Append(" | SlaveLane group ").Append(slave.m_Group).Append(" flags [").Append(slave.m_Flags)
                        .Append("] min ").Append(slave.m_MinIndex).Append(" max ").Append(slave.m_MaxIndex)
                        .Append(" own index ").Append(slave.m_SubIndex).Append(" master index ").Append(slave.m_MasterIndex);
                text.Append(" | wrong: ").Append(wrong.Length != 0 ? wrong.ToString() : "nothing when it was read again");
                wroteWrong = true;
                AppendOwner(text, finding.Owner, ownerState, length, position);
                if (blocks.VehicleLanes.Contains(lane)) text.Append(" | one of the lanes this mod cut from the route graph");
                text.Append(" | lane types:");
                AppendTypes(text, lane);
                if (ownerState != OwnerMissing && ownerState != OwnerNone)
                {
                    text.Append(" | owner types:");
                    AppendTypes(text, finding.Owner);
                }
                Mod.Log.Info(text.ToString());
            }
            catch (Exception exception)
            {
                // What was found is logged, and the next lane is described.
                describing = false;
                ownerState = OwnerUnread;
                if (!wroteWrong && wrong.Length != 0) text.Append(" | wrong: ").Append(wrong);
                Mod.Log.Info(text.Append(" | the rest of this description failed").ToString());
                DescribeFailed(exception);
            }
            if (ownerState != OwnerWithList) return;
            try
            {
                DescribeList(finding.Owner, focus, finding.Fatal);
            }
            catch (Exception exception)
            {
                DescribeFailed(exception);
            }
        }

        // The first failure is logged in full. After a few the lanes are only
        // counted; the scan goes on.
        private void DescribeFailed(Exception exception)
        {
            describeFailures++;
            if (describeFailures == 1)
                Mod.Log.Warn("DIAG lane lists: a bad lane could not be described in full: " + exception);
            if (describeFailures < MaximumDescribeFailures || describeOff) return;
            describeOff = true;
            Mod.Log.Warn($"DIAG lane lists: {describeFailures} descriptions failed; bad lanes are only counted until the next city is loaded.");
        }

        // The owner: what it is, where, its lane list, and whether it is one of
        // this mod's closed junctions or directly joined to one. Unless the
        // state says it is missing, the owner has been found to exist.
        private void AppendOwner(StringBuilder text, Entity owner, int state, int length, int position)
        {
            if (state == OwnerNone)
            {
                text.Append(" | no owner");
                return;
            }
            text.Append(" | owner ").Append(Id(owner));
            if (state == OwnerMissing)
            {
                text.Append(" does not exist");
                return;
            }
            bool node = EntityManager.HasComponent<Game.Net.Node>(owner);
            bool edge = !node && EntityManager.HasComponent<Edge>(owner);
            text.Append(node ? " node (" : edge ? " edge (" : " other (").Append(Name(owner)).Append(')');
            if (node)
                text.Append(" at ").Append(P(EntityManager.GetComponentData<Game.Net.Node>(owner).m_Position));
            else if (!edge && EntityManager.HasComponent<Game.Objects.Transform>(owner))
                text.Append(" at ").Append(P(EntityManager.GetComponentData<Game.Objects.Transform>(owner).m_Position));
            if (state == OwnerWithoutList) text.Append(", no lane list");
            else if (state == OwnerListUnreadable) text.Append(", a lane list that claims ").Append(length).Append(" entries");
            else
            {
                text.Append(", lane list length ").Append(length);
                if (position >= 0) text.Append(", this lane at ").Append(position);
                else text.Append(", this lane not in it");
            }
            if (EntityManager.HasComponent<Owner>(owner))
            {
                Entity parent = EntityManager.GetComponentData<Owner>(owner).m_Owner;
                text.Append(", itself owned by ").Append(Id(parent));
                if (Alive(parent)) text.Append(" (").Append(Name(parent)).Append(')');
                else text.Append(", which does not exist");
            }

            var junctions = medians.ActiveJunctions;
            int found = 0;
            if (junctions.ContainsKey(owner))
            {
                text.Append(" | the owner is this mod's closed junction ").Append(owner.Index);
                found++;
            }
            if (edge)
            {
                var ends = EntityManager.GetComponentData<Edge>(owner);
                if (junctions.ContainsKey(ends.m_Start))
                {
                    text.Append(" | the owner is a road that starts at this mod's closed junction ").Append(ends.m_Start.Index);
                    found++;
                }
                if (junctions.ContainsKey(ends.m_End))
                {
                    text.Append(" | the owner is a road that ends at this mod's closed junction ").Append(ends.m_End.Index);
                    found++;
                }
            }
            else if (node && EntityManager.HasBuffer<ConnectedEdge>(owner))
            {
                var roads = EntityManager.GetBuffer<ConnectedEdge>(owner, true);
                int count = Math.Min(roads.Length, MaximumListEntries);
                for (int i = 0; i < count; i++)
                {
                    Entity road = roads[i].m_Edge;
                    if (!Alive(road) || !EntityManager.HasComponent<Edge>(road)) continue;
                    var ends = EntityManager.GetComponentData<Edge>(road);
                    Entity far = ends.m_Start == owner ? ends.m_End : ends.m_Start;
                    if (far == owner || !junctions.ContainsKey(far)) continue;
                    text.Append(" | the owner is a node one road (").Append(road.Index).Append(") from this mod's closed junction ").Append(far.Index);
                    found++;
                }
            }
            if (found == 0) text.Append(" | not at one of this mod's ").Append(junctions.Count).Append(" closed junction(s)");
        }

        // The owner's lane list around the lane, for the first few owners: each
        // entry's place, entity, kind and stored indices, and how it may be used.
        private void DescribeList(Entity owner, int focus, bool fatal)
        {
            if (listLines >= MaximumListLines || (!fatal && plainListLines >= MaximumPlainListLines)) return;
            if (listedOwners.Contains(owner)) return;
            if (ReadList(owner, out var list, out int length) != OwnerWithList || length == 0) return;
            listedOwners.Add(owner);
            listLines++;
            if (!fatal) plainListLines++;
            int from = 0;
            int to = length - 1;
            if (length > MaximumListEntries)
            {
                from = math.clamp(focus - MaximumListEntries / 2, 0, length - MaximumListEntries);
                to = from + MaximumListEntries - 1;
            }
            var text = new StringBuilder();
            text.Append("DIAG lane lists: lane list of owner ").Append(Id(owner)).Append(", entries ").Append(from)
                .Append(" to ").Append(to).Append(" of ").Append(length).Append(':');
            for (int i = from; i <= to; i++)
            {
                var item = list[i];
                Entity entry = item.m_SubLane;
                text.Append(" | ").Append(i).Append(": ").Append(Id(entry));
                if (!Alive(entry))
                {
                    text.Append(" does not exist");
                    continue;
                }
                if (EntityManager.HasComponent<MasterLane>(entry))
                {
                    var master = EntityManager.GetComponentData<MasterLane>(entry);
                    text.Append(" master group ").Append(master.m_Group).Append(" range ").Append(master.m_MinIndex)
                        .Append('-').Append(master.m_MaxIndex);
                }
                else if (EntityManager.HasComponent<SlaveLane>(entry))
                {
                    var slave = EntityManager.GetComponentData<SlaveLane>(entry);
                    text.Append(" slave group ").Append(slave.m_Group).Append(" range ").Append(slave.m_MinIndex)
                        .Append('-').Append(slave.m_MaxIndex).Append(" own ").Append(slave.m_SubIndex)
                        .Append(" master ").Append(slave.m_MasterIndex);
                }
                else text.Append(EntityManager.HasComponent<Game.Net.SecondaryLane>(entry) ? " marking" : " single");
                text.Append(" [").Append(item.m_PathMethods).Append(']');
            }
            Mod.Log.Info(text.ToString());
        }

        // The cars, after the lanes are in the log, with a line and a time of
        // their own. A failure here is reported once and switches off only
        // this part.
        private void WalkCars(float now)
        {
            try
            {
                watch.Restart();
                FindCars();
                watch.Stop();
                double milliseconds = watch.Elapsed.TotalMilliseconds;
                carHits.Sort(ByNearness);
                int fatal = 0;
                foreach (var hit in carHits)
                    if (hit.Fatal) fatal++;
                walkedCount = bad.Count;
                walkedFatal = fatalLanes.Count;
                walkedSignature = badSignature;
                walkedHeading = carHits.Count;
                walkedAt = now;
                // With a FATAL lane the cars are read at every scan while that
                // is quick; otherwise when the bad lanes change and once a
                // minute.
                bool often = fatalLanes.Count != 0 && milliseconds <= SlowMilliseconds;
                nextCarWalk = often ? now : now + LongInterval;
                var text = new StringBuilder();
                text.Append("DIAG lane lists: scan ").Append(scans).Append(": ").Append(carHits.Count).Append(" of ").Append(carCount)
                    .Append(" car(s) on or heading for a bad lane");
                if (fatal != 0) text.Append(" (").Append(fatal).Append(" for a FATAL one)");
                if (unreadPaths != 0) text.Append("; ").Append(unreadPaths).Append(" path(s) with an unbelievable length not read");
                text.Append("; ").Append(milliseconds.ToString("F0", Plain)).Append(" ms for the cars");
                if (!often)
                    text.Append(milliseconds > SlowMilliseconds ? "; that is over 250 ms, so the cars are read again in 60 s or when the bad lanes change"
                        : "; no lane is FATAL, so the cars are read again in 60 s or when the bad lanes change");
                Mod.Log.Info(text.ToString());
                DescribeCars();
            }
            catch (Exception exception)
            {
                carsOff = true;
                Mod.Log.Warn("DIAG lane lists: the check of the cars failed and stays off until the next city is loaded; " +
                    "the lanes are still checked: " + exception);
            }
        }

        // Every car's lanes ahead. A bad master lane is met as a path element:
        // the game turns it into a slave lane when it takes the element. A bad
        // slave lane is met as the lane the car is on or changes to, or as one
        // of its navigation lanes, so those are read while a slave lane is
        // bad. The cars came out of a query just now, so they exist.
        private void FindCars()
        {
            using (var entities = cars.ToEntityArray(Allocator.Temp))
            using (var paths = cars.ToComponentDataArray<PathOwner>(Allocator.Temp))
            {
                int count = Math.Min(entities.Length, paths.Length);
                carCount = count;
                bool slavesToo = badSlaveLanes != 0;
                for (int i = 0; i < count; i++)
                {
                    Entity car = entities[i];
                    var hit = new CarHit { Car = car, Via = ViaNone, State = paths[i].m_State };
                    if (slavesToo) LanesAhead(car, ref hit);
                    if (hit.Via == ViaNone && EntityManager.HasBuffer<PathElement>(car))
                    {
                        // The remaining path, from its next element to the end.
                        var path = EntityManager.GetBuffer<PathElement>(car, true);
                        int length = path.Length;
                        if (length < 0 || length > MaximumPathLength)
                        {
                            unreadPaths++;
                            continue;
                        }
                        int next = Math.Max(0, paths[i].m_ElementIndex);
                        for (int j = next; j < length; j++)
                        {
                            Entity target = path[j].m_Target;
                            if (!bad.Contains(target)) continue;
                            hit.Via = ViaPath;
                            hit.Lane = target;
                            hit.Ahead = j - next;
                            hit.Next = next;
                            hit.Element = j;
                            hit.Length = length;
                            break;
                        }
                    }
                    if (hit.Via == ViaNone) continue;
                    hit.Fatal = fatalLanes.Contains(hit.Lane);
                    carHits.Add(hit);
                }
            }
        }

        // The lane a car is on, the one it changes to, and its navigation lanes.
        private void LanesAhead(Entity car, ref CarHit hit)
        {
            if (EntityManager.HasComponent<CarCurrentLane>(car))
            {
                var current = EntityManager.GetComponentData<CarCurrentLane>(car);
                if (bad.Contains(current.m_Lane))
                {
                    hit.Via = ViaCurrent;
                    hit.Lane = current.m_Lane;
                    return;
                }
                if (current.m_ChangeLane != Entity.Null && bad.Contains(current.m_ChangeLane))
                {
                    hit.Via = ViaChange;
                    hit.Lane = current.m_ChangeLane;
                    return;
                }
            }
            if (!EntityManager.HasBuffer<CarNavigationLane>(car)) return;
            var lanes = EntityManager.GetBuffer<CarNavigationLane>(car, true);
            int length = lanes.Length;
            if (length < 0 || length > MaximumPathLength) return;
            for (int i = 0; i < length; i++)
            {
                Entity lane = lanes[i].m_Lane;
                if (!bad.Contains(lane)) continue;
                hit.Via = ViaNavigation;
                hit.Lane = lane;
                hit.Ahead = i;
                hit.Length = length;
                return;
            }
        }

        // The cars bound for a FATAL lane first, and of those the nearest
        // theirs: the next to reach one. A car has a line again only when it
        // is nearer its lane than the last time, or bound for another.
        private void DescribeCars()
        {
            int listed = 0, repeated = 0, left = 0;
            for (int i = 0; i < carHits.Count; i++)
            {
                var hit = carHits[i];
                int nearness = hit.Via * NearnessStep + Math.Min(hit.Ahead, NearnessStep - 1);
                if (listedCars.TryGetValue(hit.Car, out var before) && before.Lane == hit.Lane && before.Nearness <= nearness)
                {
                    repeated++;
                    continue;
                }
                if (listed >= MaximumCarLines || carLines >= MaximumCarLinesPerLoad)
                {
                    left++;
                    continue;
                }
                listedCars[hit.Car] = new CarSeen { Lane = hit.Lane, Nearness = nearness };
                listed++;
                carLines++;
                string kind = hit.Fatal ? "FATAL lane " : "bad lane ";
                var text = new StringBuilder();
                text.Append("DIAG lane lists: car ").Append(Id(hit.Car)).Append(" (").Append(Name(hit.Car)).Append(')');
                if (EntityManager.HasComponent<Game.Objects.Transform>(hit.Car))
                    text.Append(" at ").Append(P(EntityManager.GetComponentData<Game.Objects.Transform>(hit.Car).m_Position));
                if (hit.Via == ViaCurrent) text.Append(" is on ").Append(kind).Append(Id(hit.Lane));
                else if (hit.Via == ViaChange) text.Append(" is changing to ").Append(kind).Append(Id(hit.Lane));
                else if (hit.Via == ViaNavigation)
                    text.Append(" has ").Append(kind).Append(Id(hit.Lane)).Append(" as navigation lane ").Append(hit.Ahead)
                        .Append(" of ").Append(hit.Length);
                else
                    text.Append(" heads for ").Append(kind).Append(Id(hit.Lane)).Append(", ").Append(hit.Ahead)
                        .Append(" path element(s) ahead of its next one (element ").Append(hit.Element).Append(" of ")
                        .Append(hit.Length).Append(", next ").Append(hit.Next).Append(')');
                text.Append(", path state [").Append(hit.State).Append(']');
                if (EntityManager.HasComponent<CarCurrentLane>(hit.Car))
                {
                    var current = EntityManager.GetComponentData<CarCurrentLane>(hit.Car);
                    text.Append(" | current lane ").Append(LaneText(current.m_Lane));
                    if (current.m_ChangeLane != Entity.Null) text.Append(", changing to ").Append(LaneText(current.m_ChangeLane));
                }
                else text.Append(" | no current lane");
                Mod.Log.Info(text.ToString());
            }
            if (left != 0 || repeated != 0)
                Mod.Log.Info($"DIAG lane lists: {left} more car(s) are not listed; {repeated} had a line before and are no nearer their lane.");
            if (carLines >= MaximumCarLinesPerLoad && !carCapNoted)
            {
                carCapNoted = true;
                Mod.Log.Info($"DIAG lane lists: {MaximumCarLinesPerLoad} cars have been listed since the load; more are only counted.");
            }
        }

        // A lane a car names: the entity, its prefab and its owner.
        private string LaneText(Entity lane)
        {
            if (lane == Entity.Null) return "none";
            if (!Alive(lane)) return Id(lane) + ", which does not exist";
            var text = new StringBuilder();
            text.Append(Id(lane)).Append(" (").Append(Name(lane)).Append(')');
            if (EntityManager.HasComponent<Owner>(lane))
            {
                Entity owner = EntityManager.GetComponentData<Owner>(lane).m_Owner;
                if (!Alive(owner)) text.Append(" of ").Append(Id(owner)).Append(", which does not exist");
                else
                    text.Append(EntityManager.HasComponent<Game.Net.Node>(owner) ? " of node " :
                        EntityManager.HasComponent<Edge>(owner) ? " of edge " : " of other ").Append(Id(owner));
            }
            if (fatalLanes.Contains(lane)) text.Append(", itself a FATAL lane");
            else if (bad.Contains(lane)) text.Append(", itself a bad lane");
            return text.ToString();
        }

        // What an entity named by a lane list is, and whether it has what the
        // game reads of a lane it hands to a car. The entity exists.
        private string What(Entity entry)
        {
            var text = new StringBuilder();
            bool lane = EntityManager.HasComponent<Lane>(entry);
            if (EntityManager.HasComponent<MasterLane>(entry))
                text.Append("master lane ").Append(Id(entry)).Append(" of group ").Append(EntityManager.GetComponentData<MasterLane>(entry).m_Group);
            else if (EntityManager.HasComponent<SlaveLane>(entry))
                text.Append("slave lane ").Append(Id(entry)).Append(" of group ").Append(EntityManager.GetComponentData<SlaveLane>(entry).m_Group);
            else if (EntityManager.HasComponent<Game.Net.SecondaryLane>(entry)) text.Append("marking ").Append(Id(entry));
            else if (lane) text.Append("single lane ").Append(Id(entry));
            else text.Append(Id(entry)).Append(", which is not a lane,");
            text.Append(" (").Append(Name(entry)).Append(EntityManager.HasComponent<CarLane>(entry) ? ", a car lane" : ", not a car lane");
            if (!lane) text.Append(", no Lane");
            if (!EntityManager.HasComponent<Curve>(entry)) text.Append(", no Curve");
            return text.Append(')').ToString();
        }

        // The prefab's name. The entity exists.
        private string Name(Entity entity)
        {
            if (!EntityManager.HasComponent<PrefabRef>(entity)) return "no prefab";
            var prefab = EntityManager.GetComponentData<PrefabRef>(entity);
            if (!Alive(prefab.m_Prefab) || !EntityManager.HasComponent<PrefabData>(prefab.m_Prefab))
                return "prefab " + Id(prefab.m_Prefab) + " missing";
            try
            {
                return prefabs.TryGetPrefab(prefab, out PrefabBase asset) && asset != null ? asset.name : "?";
            }
            catch (Exception)
            {
                // A name is not worth losing the scan for.
                return "?";
            }
        }

        // The entity's component types by name. The game's own are named
        // shortly; another mod's with its namespace, and its assembly where
        // the namespace does not start with it, since mods tag their own
        // entities and the name alone does not say whose a tag is. The entity
        // exists.
        private void AppendTypes(StringBuilder text, Entity entity)
        {
            using (var types = EntityManager.GetComponentTypes(entity, Allocator.Temp))
                foreach (var type in types)
                {
                    text.Append(' ');
                    Type managed = type.GetManagedType();
                    if (managed == null)
                    {
                        text.Append(type.ToString());
                        continue;
                    }
                    string assembly = managed.Assembly.GetName().Name ?? "";
                    if (assembly == "Game" || assembly.StartsWith("Unity.", StringComparison.Ordinal) ||
                        assembly.StartsWith("Colossal.", StringComparison.Ordinal))
                    {
                        text.Append(managed.Name);
                        continue;
                    }
                    string full = managed.FullName ?? managed.Name;
                    text.Append(full);
                    if (assembly.Length != 0 && !full.StartsWith(assembly + ".", StringComparison.Ordinal))
                        text.Append('@').Append(assembly);
                }
        }

        private static string Id(Entity entity) => entity.Index.ToString(Plain) + ":" + entity.Version.ToString(Plain);

        private static string P(float3 point) =>
            "(" + point.x.ToString("F1", Plain) + ", " + point.y.ToString("F1", Plain) + ", " + point.z.ToString("F1", Plain) + ")";
    }
}
