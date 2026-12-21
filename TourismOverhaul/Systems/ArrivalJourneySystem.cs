using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Creatures;
using Game.Pathfind;
using Game.Prefabs;
using Game.Routes;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using TourismOverhaul.Components;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Sends visitors set down at a rail, air or sea connection in along the line that serves it,
    /// and counts how each of them really came.
    ///
    /// THE DEFECT
    ///
    /// A visitor set down at an air connection was never tied to a plane. Their first trip, to
    /// their hotel, takes the cheapest route on foot, by taxi or by public transport
    /// (TripNeededSystem:1123-1131), and the game joins every outside connection to its neighbours
    /// off the map (OutsideConnectionSystem), so they can go round to a road and take a taxi. A
    /// route from an outside connection that uses only walking and taxis is not travelled at all:
    /// the visitor is put straight into the destination (TripNeededSystem:1590). Households moving
    /// in do fly, because the game weighs money at a tenth for them, and leaves tourists out of
    /// that (CitizenUtils.GetPathfindWeights). So planes carried new residents and no tourists,
    /// while the panel counted every visitor assigned to air as having come by plane.
    ///
    /// THE ROUTE
    ///
    /// The first trip's route is asked for here instead, just before TripNeededSystem would: the
    /// same request without taxis, and with money weighed as it is for a household moving in.
    /// TripNeededSystem waits while a request is out and then uses the answer as its own. If there
    /// is no such route, the answer is dropped before it is read and TripNeededSystem asks again
    /// its own way, so nobody is left at the map edge by this. Nor by a line that never comes:
    /// someone who waits too long at a stop gives up on it by themselves (ResidentAISystem:1633).
    ///
    /// THE COUNT
    ///
    /// Each visitor is followed until they step off a train, plane or ship, or turn up in the city
    /// some other way. Riding lasts far longer than the interval here, so nobody boards and leaves
    /// between two looks.
    /// </summary>
    public partial class ArrivalJourneySystem : GameSystemBase
    {
        /// <summary>
        /// Wait for a line after which a visitor counts as held up: three in-game hours.
        /// Waiting for the next departure is normal, so only a longer wait means a busy line.
        /// </summary>
        private const uint kHeldUpFrames = 32768;

        /// <summary>What a household moving in pays attention to of a fare (CitizenUtils:87).</summary>
        private const float kMoneyWeight = 0.1f;

        // Four slots each, in ArrivalMode's order: road, train, air, ship.
        private const int kAssigned = 0;
        private const int kBoarded = 4;
        private const int kLanded = 8;

        /// <summary>In the city without a train, plane or ship, by the mode they were assigned.</summary>
        private const int kOtherWay = 12;
        private const int kNoRoute = 16;

        /// <summary>Sent home, or gone, without ever coming in.</summary>
        private const int kNeverCame = 20;
        private const int kCountLength = 24;

        private EntityQuery m_TripQuery;
        private EntityQuery m_InboundQuery;
        private EntityQuery m_PriorityQuery;

        private SimulationSystem m_SimulationSystem;
        private TimeSystem m_TimeSystem;
        private PathfindSetupSystem m_PathfindSetupSystem;
        private EndFrameBarrier m_EndFrameBarrier;
        private ComponentTypeSet m_PathfindTypes;

        private NativeArray<int> m_Counts;
        private NativeArray<int4> m_HeldUp;
        private JobHandle m_LastJob;

        /// <summary>The counts since the last diagnostics snapshot.</summary>
        private readonly int[] m_Totals = new int[kCountLength];

        private int4 m_Arrivals;

        /// <summary>
        /// Visitors who have a route along a line and have waited too long to board, by the mode
        /// they were assigned.
        /// </summary>
        public int4 HeldUp { get; private set; }

        /// <summary>
        /// TripNeededSystem's interval, and registered before it, so both run in one frame. No offset
        /// on purpose: UpdateSystem then gives this TripNeededSystem's own (AddSystemUpdate), and moves
        /// no other system's.
        /// </summary>
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_SimulationSystem = World.GetOrCreateSystemManaged<SimulationSystem>();
            m_TimeSystem = World.GetOrCreateSystemManaged<TimeSystem>();
            m_PathfindSetupSystem = World.GetOrCreateSystemManaged<PathfindSetupSystem>();
            m_EndFrameBarrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();

            m_PathfindTypes = new ComponentTypeSet(
                ComponentType.ReadWrite<PathInformation>(), ComponentType.ReadWrite<PathElement>());
            m_Counts = new NativeArray<int>(kCountLength, Allocator.Persistent);
            m_HeldUp = new NativeArray<int4>(1, Allocator.Persistent);

            // TripNeededSystem's own citizens, less those whose trip it may drop or replace before
            // looking at a route: the sick, and anyone in a meeting.
            m_TripQuery = GetEntityQuery(
                ComponentType.ReadWrite<InboundVisitor>(),
                ComponentType.ReadOnly<Citizen>(),
                ComponentType.ReadOnly<HouseholdMember>(),
                ComponentType.ReadOnly<TripNeeded>(),
                ComponentType.ReadOnly<CurrentBuilding>(),
                ComponentType.Exclude<HealthProblem>(),
                ComponentType.Exclude<AttendingMeeting>(),
                ComponentType.Exclude<TravelPurpose>(),
                ComponentType.Exclude<EngagedInActivity>(),
                ComponentType.Exclude<Game.Companies.ResourceBuyer>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_InboundQuery = GetEntityQuery(
                ComponentType.ReadWrite<InboundVisitor>(),
                ComponentType.ReadOnly<HouseholdMember>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            m_PriorityQuery = GetEntityQuery(ComponentType.ReadOnly<TripPriorityParametersData>());
        }

        protected override void OnDestroy()
        {
            m_LastJob.Complete();
            m_Counts.Dispose();
            m_HeldUp.Dispose();
            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Counts from the last world mean nothing in this one.
            TakeCounts();
            System.Array.Clear(m_Totals, 0, m_Totals.Length);
            m_Arrivals = default;
            HeldUp = default;
        }

        /// <summary>
        /// Visitors who came into the city since the last call, by how they came. Anyone who did
        /// not ride a train, plane or ship is under road, whichever connection they were set down at.
        /// </summary>
        public int4 TakeArrivals()
        {
            int4 arrivals = m_Arrivals;
            m_Arrivals = default;
            return arrivals;
        }

        /// <summary>The journeys since the last call, for the diagnostics log.</summary>
        public string DescribeJourneys()
        {
            string text = "  arrivals along a line, in cims (train/air/ship): "
                + $"assigned {Totals(kAssigned)}, boarded {Totals(kBoarded)}, got off in the city {Totals(kLanded)}, "
                + $"came in another way {Totals(kOtherWay)}, no route by the line {Totals(kNoRoute)}, "
                + $"left without coming in {Totals(kNeverCame)}; held up now "
                + $"{HeldUp.y}/{HeldUp.z}/{HeldUp.w}";

            System.Array.Clear(m_Totals, 0, m_Totals.Length);
            return text;
        }

        private string Totals(int first) => $"{m_Totals[first + 1]}/{m_Totals[first + 2]}/{m_Totals[first + 3]}";

        /// <summary>Takes up what the last update's jobs counted; they finished frames ago.</summary>
        private void TakeCounts()
        {
            m_LastJob.Complete();
            HeldUp = m_HeldUp[0];

            for (int i = 0; i < kCountLength; i++)
            {
                m_Totals[i] += m_Counts[i];
            }

            for (int mode = 1; mode < 4; mode++)
            {
                m_Arrivals[mode] += m_Counts[kLanded + mode];
                m_Arrivals.x += m_Counts[kOtherWay + mode];
            }

            for (int i = 0; i < kCountLength; i++)
            {
                m_Counts[i] = 0;
            }

            m_HeldUp[0] = default;
        }

        /// <summary>Notes citizens given <see cref="InboundVisitor"/>, for the diagnostics log only.</summary>
        internal void AddAssigned(int4 assigned)
        {
            for (int mode = 1; mode < 4; mode++)
            {
                m_Totals[kAssigned + mode] += assigned[mode];
            }
        }

        protected override void OnUpdate()
        {
            TakeCounts();

            if (m_InboundQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            EntityCommandBuffer commandBuffer = m_EndFrameBarrier.CreateCommandBuffer();
            ComponentLookup<Game.Objects.OutsideConnection> outsideConnections =
                GetComponentLookup<Game.Objects.OutsideConnection>(isReadOnly: true);
            JobHandle job = Dependency;

            // Followed first: a visitor given a route below is still in the connection until
            // TripNeededSystem's commands run.
            job = new FollowJob
            {
                m_EntityType = GetEntityTypeHandle(),
                m_MemberType = GetComponentTypeHandle<HouseholdMember>(isReadOnly: true),
                m_BuildingType = GetComponentTypeHandle<CurrentBuilding>(isReadOnly: true),
                m_TransportType = GetComponentTypeHandle<CurrentTransport>(isReadOnly: true),
                m_InboundType = GetComponentTypeHandle<InboundVisitor>(),
                m_OutsideConnections = outsideConnections,
                m_TouristHouseholds = GetComponentLookup<TouristHousehold>(isReadOnly: true),
                m_MovingAway = GetComponentLookup<MovingAway>(isReadOnly: true),
                m_CurrentVehicles = GetComponentLookup<CurrentVehicle>(isReadOnly: true),
                m_Controllers = GetComponentLookup<Controller>(isReadOnly: true),
                m_PrefabRefs = GetComponentLookup<PrefabRef>(isReadOnly: true),
                m_PublicTransportVehicles = GetComponentLookup<PublicTransportVehicleData>(isReadOnly: true),
                m_Frame = m_SimulationSystem.frameIndex,
                m_Counts = m_Counts,
                m_HeldUp = m_HeldUp,
                m_CommandBuffer = commandBuffer
            }.Schedule(m_InboundQuery, job);

            TourismOverhaulSetting settings = Mod.Settings;

            if (settings != null && settings.FixArrivalRouting
                && !m_TripQuery.IsEmptyIgnoreFilter && !m_PriorityQuery.IsEmptyIgnoreFilter)
            {
                TripPriorityParametersData priorities = m_PriorityQuery.GetSingleton<TripPriorityParametersData>();

                job = new RouteJob
                {
                    m_EntityType = GetEntityTypeHandle(),
                    m_CitizenType = GetComponentTypeHandle<Citizen>(isReadOnly: true),
                    m_MemberType = GetComponentTypeHandle<HouseholdMember>(isReadOnly: true),
                    m_BuildingType = GetComponentTypeHandle<CurrentBuilding>(isReadOnly: true),
                    m_TripType = GetBufferTypeHandle<TripNeeded>(isReadOnly: true),
                    m_InboundType = GetComponentTypeHandle<InboundVisitor>(),
                    m_PathInformation = GetComponentLookup<PathInformation>(),
                    m_Targets = GetComponentLookup<Target>(isReadOnly: true),
                    m_OutsideConnections = outsideConnections,
                    m_Transforms = GetComponentLookup<Game.Objects.Transform>(isReadOnly: true),
                    m_PropertyRenters = GetComponentLookup<PropertyRenter>(isReadOnly: true),
                    m_Households = GetComponentLookup<Household>(isReadOnly: true),
                    m_HouseholdCitizens = GetBufferLookup<HouseholdCitizen>(isReadOnly: true),
                    m_PathfindTypes = m_PathfindTypes,
                    m_LineMethods = RouteUtils.GetPublicTransportMethods(m_TimeSystem.normalizedTime),

                    // The limit of a trip home, which nearly every first trip is.
                    m_MaxCost = priorities.GetMaxCost(priorities.m_PriorityGoingHome),
                    m_Frame = m_SimulationSystem.frameIndex,
                    m_Counts = m_Counts,
                    m_PathQueue = m_PathfindSetupSystem.GetQueue(this, 80, 16),
                    m_CommandBuffer = commandBuffer
                }.Schedule(m_TripQuery, job);

                m_PathfindSetupSystem.AddQueueWriter(job);
            }

            m_EndFrameBarrier.AddJobHandleForProducer(job);
            m_LastJob = job;
            Dependency = job;
        }

        /// <summary>
        /// Asks for each new arrival's route along the line, and drops an answer that does not use
        /// one. Single-threaded, as arrivals waiting for a route are few.
        /// </summary>
        [BurstCompile]
        private struct RouteJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<Citizen> m_CitizenType;
            [ReadOnly] public ComponentTypeHandle<HouseholdMember> m_MemberType;
            [ReadOnly] public ComponentTypeHandle<CurrentBuilding> m_BuildingType;
            [ReadOnly] public BufferTypeHandle<TripNeeded> m_TripType;
            public ComponentTypeHandle<InboundVisitor> m_InboundType;

            public ComponentLookup<PathInformation> m_PathInformation;
            [ReadOnly] public ComponentLookup<Target> m_Targets;
            [ReadOnly] public ComponentLookup<Game.Objects.OutsideConnection> m_OutsideConnections;
            [ReadOnly] public ComponentLookup<Game.Objects.Transform> m_Transforms;
            [ReadOnly] public ComponentLookup<PropertyRenter> m_PropertyRenters;
            [ReadOnly] public ComponentLookup<Household> m_Households;
            [ReadOnly] public BufferLookup<HouseholdCitizen> m_HouseholdCitizens;

            public ComponentTypeSet m_PathfindTypes;
            public PathMethod m_LineMethods;
            public float m_MaxCost;
            public uint m_Frame;

            public NativeArray<int> m_Counts;
            public NativeQueue<SetupQueueItem> m_PathQueue;
            public EntityCommandBuffer m_CommandBuffer;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<Citizen> citizens = chunk.GetNativeArray(ref m_CitizenType);
                NativeArray<HouseholdMember> members = chunk.GetNativeArray(ref m_MemberType);
                NativeArray<CurrentBuilding> buildings = chunk.GetNativeArray(ref m_BuildingType);
                BufferAccessor<TripNeeded> trips = chunk.GetBufferAccessor(ref m_TripType);
                NativeArray<InboundVisitor> inbound = chunk.GetNativeArray(ref m_InboundType);

                for (int i = 0; i < entities.Length; i++)
                {
                    InboundVisitor visitor = inbound[i];

                    if (visitor.m_Stage == InboundVisitor.Asked)
                    {
                        if (ReadAnswer(entities[i], ref visitor))
                        {
                            inbound[i] = visitor;
                        }
                    }
                    else if (visitor.m_Stage == InboundVisitor.Waiting
                        && IsFirstTrip(entities[i], buildings[i].m_CurrentBuilding, trips[i], out Entity target)
                        && Ask(entities[i], citizens[i], members[i].m_Household, target))
                    {
                        visitor.m_Stage = InboundVisitor.Asked;
                        inbound[i] = visitor;
                    }
                }
            }

            /// <summary>Whether the visitor's stage changed.</summary>
            private bool ReadAnswer(Entity citizen, ref InboundVisitor visitor)
            {
                // Dropped by something else, with the trip it was for. The next trip starts over.
                if (!m_PathInformation.TryGetComponent(citizen, out PathInformation path))
                {
                    visitor.m_Stage = InboundVisitor.Waiting;
                    return true;
                }

                if ((path.m_State & PathFlags.Pending) != 0)
                {
                    return false;
                }

                if (path.m_Destination != Entity.Null
                    && (path.m_Methods & (PathMethod.PublicTransportDay | PathMethod.PublicTransportNight)) != 0)
                {
                    visitor.m_Stage = InboundVisitor.Routed;
                    visitor.m_Since = m_Frame;
                    return true;
                }

                // Marked pending so that TripNeededSystem leaves it alone this frame. With the
                // answer gone and the target still set, it asks for a route of its own next time.
                path.m_State |= PathFlags.Pending;
                m_PathInformation[citizen] = path;
                m_CommandBuffer.RemoveComponent(citizen, m_PathfindTypes);

                visitor.m_Stage = InboundVisitor.NoRoute;
                m_Counts[kNoRoute + visitor.m_Mode]++;
                return true;
            }

            /// <summary>
            /// Whether TripNeededSystem is about to take up a trip into the city from the connection:
            /// it names a destination, and no Target has been set for it yet (:1398).
            /// </summary>
            private bool IsFirstTrip(Entity citizen, Entity building, DynamicBuffer<TripNeeded> trips, out Entity target)
            {
                target = trips.Length > 0 ? trips[0].m_TargetAgent : Entity.Null;

                if (target == Entity.Null
                    || (trips[0].m_Purpose != Game.Citizens.Purpose.GoingHome
                        && trips[0].m_Purpose != Game.Citizens.Purpose.Leisure)
                    || m_Targets.HasComponent(citizen) || m_PathInformation.HasComponent(citizen)
                    || !m_OutsideConnections.HasComponent(building) || !m_Transforms.HasComponent(building))
                {
                    return false;
                }

                Entity property = m_PropertyRenters.TryGetComponent(target, out PropertyRenter renter)
                    ? renter.m_Property
                    : target;

                return m_Transforms.HasComponent(property) && !m_OutsideConnections.HasComponent(property);
            }

            /// <summary>TripNeededSystem's own request (:1123-1146), without taxis and with fares weighed less.</summary>
            private bool Ask(Entity citizen, Citizen data, Entity household, Entity target)
            {
                if (!m_Households.TryGetComponent(household, out Household householdData)
                    || !m_HouseholdCitizens.TryGetBuffer(household, out DynamicBuffer<HouseholdCitizen> party))
                {
                    return false;
                }

                PathfindWeights weights = CitizenUtils.GetPathfindWeights(data, householdData, party.Length);
                weights.m_Value.z *= kMoneyWeight;

                PathfindParameters parameters = new PathfindParameters
                {
                    m_MaxSpeed = 277.77777f,
                    m_WalkSpeed = 1.6666667f,
                    m_Weights = weights,
                    m_Methods = PathMethod.Pedestrian | m_LineMethods,
                    m_MaxCost = m_MaxCost
                };

                SetupQueueTarget origin = new SetupQueueTarget
                {
                    m_Type = SetupTargetType.CurrentLocation,
                    m_Methods = PathMethod.Pedestrian,
                    m_RandomCost = 30f
                };

                SetupQueueTarget destination = new SetupQueueTarget
                {
                    m_Type = SetupTargetType.CurrentLocation,
                    m_Methods = PathMethod.Pedestrian,
                    m_Entity = target,
                    m_RandomCost = 30f
                };

                // TripNeededSystem sets the same Target in this frame, and from the next one finds a
                // request already out.
                m_CommandBuffer.AddComponent(citizen, new Target { m_Target = target });
                m_CommandBuffer.AddComponent(citizen, m_PathfindTypes);
                m_CommandBuffer.SetComponent(citizen, new PathInformation { m_State = PathFlags.Pending });
                m_PathQueue.Enqueue(new SetupQueueItem(citizen, parameters, origin, destination));
                return true;
            }
        }

        /// <summary>Follows each visitor on the way in, and counts how they came once they are there.</summary>
        [BurstCompile]
        private struct FollowJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle m_EntityType;
            [ReadOnly] public ComponentTypeHandle<HouseholdMember> m_MemberType;
            [ReadOnly] public ComponentTypeHandle<CurrentBuilding> m_BuildingType;
            [ReadOnly] public ComponentTypeHandle<CurrentTransport> m_TransportType;
            public ComponentTypeHandle<InboundVisitor> m_InboundType;

            [ReadOnly] public ComponentLookup<Game.Objects.OutsideConnection> m_OutsideConnections;
            [ReadOnly] public ComponentLookup<TouristHousehold> m_TouristHouseholds;
            [ReadOnly] public ComponentLookup<MovingAway> m_MovingAway;
            [ReadOnly] public ComponentLookup<CurrentVehicle> m_CurrentVehicles;
            [ReadOnly] public ComponentLookup<Controller> m_Controllers;
            [ReadOnly] public ComponentLookup<PrefabRef> m_PrefabRefs;
            [ReadOnly] public ComponentLookup<PublicTransportVehicleData> m_PublicTransportVehicles;

            public uint m_Frame;
            public NativeArray<int> m_Counts;
            public NativeArray<int4> m_HeldUp;
            public EntityCommandBuffer m_CommandBuffer;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(m_EntityType);
                NativeArray<HouseholdMember> members = chunk.GetNativeArray(ref m_MemberType);
                NativeArray<InboundVisitor> inbound = chunk.GetNativeArray(ref m_InboundType);

                // Empty where the chunk's citizens have none.
                NativeArray<CurrentBuilding> buildings = chunk.GetNativeArray(ref m_BuildingType);
                NativeArray<CurrentTransport> transports = chunk.GetNativeArray(ref m_TransportType);
                int4 heldUp = m_HeldUp[0];

                for (int i = 0; i < entities.Length; i++)
                {
                    InboundVisitor visitor = inbound[i];
                    int count = -1;

                    CurrentVehicle ride = default;
                    bool riding = transports.Length != 0
                        && m_CurrentVehicles.TryGetComponent(transports[i].m_CurrentTransport, out ride);

                    if (visitor.m_Stage == InboundVisitor.Aboard)
                    {
                        count = riding ? -1 : kLanded;
                    }
                    else if (riding)
                    {
                        // Not aboard until they are seated: boarding can still be called off.
                        if ((ride.m_Flags & CreatureVehicleFlags.Ready) == 0)
                        {
                            continue;
                        }

                        int mode = LineMode(ride.m_Vehicle);

                        if (mode > 0)
                        {
                            visitor.m_Mode = (byte)mode;
                            visitor.m_Stage = InboundVisitor.Aboard;
                            inbound[i] = visitor;
                            m_Counts[kBoarded + mode]++;
                        }
                        else
                        {
                            // Their own car, a taxi or a city bus.
                            count = kOtherWay;
                        }
                    }
                    else if (buildings.Length != 0 && buildings[i].m_CurrentBuilding != Entity.Null
                        && !m_OutsideConnections.HasComponent(buildings[i].m_CurrentBuilding))
                    {
                        count = kOtherWay;
                    }
                    else if (!m_TouristHouseholds.HasComponent(members[i].m_Household)
                        || m_MovingAway.HasComponent(members[i].m_Household))
                    {
                        count = kNeverCame;
                    }
                    else if (visitor.m_Stage == InboundVisitor.Routed && m_Frame - visitor.m_Since > kHeldUpFrames)
                    {
                        heldUp[visitor.m_Mode]++;
                    }

                    if (count >= 0)
                    {
                        m_Counts[count + visitor.m_Mode]++;
                        m_CommandBuffer.RemoveComponent<InboundVisitor>(entities[i]);
                    }
                }

                m_HeldUp[0] = heldUp;
            }

            /// <summary>1 train, 2 air, 3 ship, or 0 for anything else.</summary>
            private int LineMode(Entity vehicle)
            {
                if (!TryGetType(vehicle, out TransportType type)
                    && !(m_Controllers.TryGetComponent(vehicle, out Controller controller)
                        && TryGetType(controller.m_Controller, out type)))
                {
                    return 0;
                }

                switch (type)
                {
                    case TransportType.Train:
                        return 1;
                    case TransportType.Airplane:
                        return 2;
                    case TransportType.Ship:
                    case TransportType.Ferry:
                        return 3;
                    default:
                        return 0;
                }
            }

            private bool TryGetType(Entity vehicle, out TransportType type)
            {
                type = TransportType.None;

                if (!m_PrefabRefs.TryGetComponent(vehicle, out PrefabRef prefab)
                    || !m_PublicTransportVehicles.TryGetComponent(prefab.m_Prefab, out PublicTransportVehicleData data))
                {
                    return false;
                }

                type = data.m_TransportType;
                return true;
            }
        }
    }
}
