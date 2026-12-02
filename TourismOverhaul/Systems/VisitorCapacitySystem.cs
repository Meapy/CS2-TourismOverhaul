using Game;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Scales the visitor capacity of parks, landmarks and other city-owned leisure buildings to
    /// the tourist volume this mod brings.
    ///
    /// WHY
    ///
    /// Game 1.7 gives every leisure building a capacity, VisitLocationData.m_Capacity on its
    /// prefab. A prefab that authors no VisitLocation falls back to
    /// LeisureConfigData.m_DefaultVisitorCapacity, 15 (Park.LateInitialize,
    /// LeisureProvider.LateInitialize). That is sized for base-game tourism. With this mod's
    /// arrivals a popular attraction was measured at 213 / 15: permanently "Too crowded"
    /// (VisitLocationNotificationSystem, shown at 1.5x, cleared below 1.2x).
    ///
    /// Occupancy is more than the icon. LeisureSystem scores each visit through
    /// LeisureConfigData.m_OccupancyValueCurve, which feeds reviews and leisure points, and the
    /// leisure search (CitizenPathfindSetup.SetupLeisureTargetJob) penalises occupancy and rejects a
    /// provider past m_CapacityHardCapMultiplier. Every reader of VisitLocationData is one of
    /// those, or statistics and UI, so scaling it changes nothing else.
    ///
    /// SCOPE
    ///
    /// Building and extension prefabs carrying VisitLocationData: parks, landmarks, city leisure
    /// buildings and their upgrades (UpgradeUtils combines an upgrade's capacity with its
    /// owner's, so both are scaled). Left alone:
    ///   - commercial leisure companies, which take their capacity from VisitLocationPerCellData
    ///     and whose price per visit is derived from it (LeisureUtils.TryGetServiceUsePerDay), so
    ///     scaling it would also cut what they charge;
    ///   - amusement rides, whose capacity stands for seats and queue space.
    ///
    /// The authored figure is held here and recognised by the value this system last wrote, so a
    /// reload or a setting change always writes authored x factor and never compounds. Prefab
    /// entities outlive a save (see LeisurePricingSystem), which is why the map is kept for the
    /// session.
    /// </summary>
    public partial class VisitorCapacitySystem : GameSystemBase
    {
        private EntityQuery m_PrefabQuery;

        /// <summary>Per prefab: authored capacity (x) and the capacity this system last wrote (y).</summary>
        private NativeHashMap<Entity, int2> m_Capacities;

        private int m_AppliedMultiplier;

        /// <summary>Prefabs adjusted on the last pass, for diagnostics.</summary>
        public int AdjustedPrefabs { get; private set; }

        // Prefab data: only needs to run when the setting changes.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Capacities = new NativeHashMap<Entity, int2>(128, Allocator.Persistent);

            m_PrefabQuery = GetEntityQuery(
                ComponentType.ReadWrite<VisitLocationData>(),
                ComponentType.ReadOnly<PrefabData>(),
                ComponentType.Exclude<AmusementRideData>());
        }

        protected override void OnDestroy()
        {
            if (m_Capacities.IsCreated)
            {
                m_Capacities.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Before the first simulation tick, so the first leisure searches and the crowding
            // icons already see the scaled capacity rather than up to 4096 frames of the default.
            m_AppliedMultiplier = 0;

            if (Mod.Settings != null && mode == GameMode.Game)
            {
                Apply(Mod.Settings.VisitorCapacityMultiplier);
            }
        }

        protected override void OnUpdate()
        {
            if (Mod.Settings != null)
            {
                Apply(Mod.Settings.VisitorCapacityMultiplier);
            }
        }

        private void Apply(int setting)
        {
            int multiplier = math.clamp(setting, 1, 30);

            if (multiplier == m_AppliedMultiplier || m_PrefabQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            int adjusted = 0;
            int atDefault = 0;
            int smallest = int.MaxValue;
            int largest = 0;

            NativeArray<Entity> prefabs = m_PrefabQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < prefabs.Length; i++)
                {
                    Entity prefab = prefabs[i];

                    VisitLocationData data = EntityManager.GetComponentData<VisitLocationData>(prefab);

                    // Ours only while the prefab still holds exactly what was last written.
                    int authored = data.m_Capacity;
                    if (m_Capacities.TryGetValue(prefab, out int2 record) && record.y == data.m_Capacity)
                    {
                        authored = record.x;
                    }

                    if (authored <= 0)
                    {
                        continue;
                    }

                    data.m_Capacity = (int)math.min((long)authored * multiplier, int.MaxValue);
                    EntityManager.SetComponentData(prefab, data);
                    m_Capacities[prefab] = new int2(authored, data.m_Capacity);

                    adjusted++;
                    atDefault += authored == 15 ? 1 : 0;
                    smallest = math.min(smallest, authored);
                    largest = math.max(largest, authored);
                }
            }
            finally
            {
                prefabs.Dispose();
            }

            m_AppliedMultiplier = multiplier;
            AdjustedPrefabs = adjusted;

            Mod.Log.Info(
                $"Visitor capacity x{multiplier} across {adjusted} park and leisure building prefab(s) " +
                (adjusted > 0
                    ? $"(authored {smallest}-{largest}, {atDefault} at the game's default of 15)."
                    : "."));
        }
    }
}
