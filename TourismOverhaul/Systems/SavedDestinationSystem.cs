using Game;
using Game.Citizens;
using Game.Common;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Random = Unity.Mathematics.Random;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Holds sightseeing trips that start with a destination to the same capacity as the ones that
    /// search for it.
    ///
    /// THE GAP
    ///
    /// AttractionCapacitySystem refuses a full place when a search answers with it. A tourist
    /// household without a hotel never searches: its hotel search settled on an attraction, which
    /// stays on the household as its Target for as long as the building stands and it has no room
    /// (TouristHouseholdBehaviorSystem:58-66), and AddMeetingSystem copies that Target into every
    /// sightseeing meeting it starts. The whole party goes back to the same place each time, however
    /// full it is. The search favours what is near, so where hotels are full a park beside a ship
    /// terminal collected everyone who came ashore.
    ///
    /// WHAT THIS DOES
    ///
    /// Checks each new sightseeing meeting that already has a target. One with room is kept and
    /// places are held for the party, so a shipload cannot all be let in on one count. One that is
    /// full, or where the party already is, is swapped for another attraction with room, picked by
    /// appeal and nearness to the refused one, or the meeting is ended if there is none.
    ///
    /// It is swapped rather than cleared for the party to search again, because these parties are
    /// often still at the map edge, where searches fail (docs/SESSION-NOTES.md). A swap that turns
    /// out to have no route is ended by AttractionCapacitySystem, like its own.
    ///
    /// The household keeps its Target, which is what stops the game looking for a hotel for it over
    /// and over, so households tied to a park in an existing city are covered too.
    /// </summary>
    public partial class SavedDestinationSystem : GameSystemBase
    {
        private EntityQuery m_NewMeetingQuery;
        private AttractionCapacitySystem m_Capacity;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Capacity = World.GetOrCreateSystemManaged<AttractionCapacitySystem>();

            // Every event the game creates carries Created for the frame it appears in
            // (EventPrefab.RefreshArchetype).
            m_NewMeetingQuery = GetEntityQuery(
                ComponentType.ReadWrite<CoordinatedMeeting>(),
                ComponentType.ReadOnly<CoordinatedMeetingAttendee>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Created>(),
                ComponentType.Exclude<Deleted>(),
                ComponentType.Exclude<Temp>());

            RequireForUpdate(m_NewMeetingQuery);
        }

        protected override void OnUpdate()
        {
            m_Capacity.GetAttractionsForWriting(
                out NativeList<AttractionCapacitySystem.Attraction> attractions,
                out NativeHashMap<Entity, int> index, out NativeArray<int> stats, out JobHandle counted);

            JobHandle job = JobChunkExtensions.Schedule(new CheckJob
            {
                m_MeetingType = GetComponentTypeHandle<CoordinatedMeeting>(),
                m_AttendeeType = GetBufferTypeHandle<CoordinatedMeetingAttendee>(isReadOnly: true),
                m_PrefabType = GetComponentTypeHandle<PrefabRef>(isReadOnly: true),
                m_MeetingDatas = GetBufferLookup<HaveCoordinatedMeetingData>(isReadOnly: true),
                m_CurrentBuildings = GetComponentLookup<CurrentBuilding>(isReadOnly: true),
                m_Transforms = GetComponentLookup<Transform>(isReadOnly: true),
                m_Attractions = attractions,
                m_Index = index,
                m_Stats = stats,
                m_RandomSeed = RandomSeed.Next()
            }, m_NewMeetingQuery, JobHandle.CombineDependencies(Dependency, counted));

            m_Capacity.AddWriter(job);
            Dependency = job;
        }

        /// <summary>Single-threaded, so no two parties are given the same place.</summary>
        [BurstCompile]
        private struct CheckJob : IJobChunk
        {
            public ComponentTypeHandle<CoordinatedMeeting> m_MeetingType;
            [ReadOnly] public BufferTypeHandle<CoordinatedMeetingAttendee> m_AttendeeType;
            [ReadOnly] public ComponentTypeHandle<PrefabRef> m_PrefabType;
            [ReadOnly] public BufferLookup<HaveCoordinatedMeetingData> m_MeetingDatas;
            [ReadOnly] public ComponentLookup<CurrentBuilding> m_CurrentBuildings;
            [ReadOnly] public ComponentLookup<Transform> m_Transforms;

            public NativeList<AttractionCapacitySystem.Attraction> m_Attractions;
            [ReadOnly] public NativeHashMap<Entity, int> m_Index;
            public NativeArray<int> m_Stats;
            public RandomSeed m_RandomSeed;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask,
                in v128 chunkEnabledMask)
            {
                NativeArray<CoordinatedMeeting> meetings = chunk.GetNativeArray(ref m_MeetingType);
                BufferAccessor<CoordinatedMeetingAttendee> attendees = chunk.GetBufferAccessor(ref m_AttendeeType);
                NativeArray<PrefabRef> prefabs = chunk.GetNativeArray(ref m_PrefabType);
                Random random = m_RandomSeed.GetRandom(unfilteredChunkIndex);

                for (int i = 0; i < meetings.Length; i++)
                {
                    CoordinatedMeeting meeting = meetings[i];
                    DynamicBuffer<CoordinatedMeetingAttendee> party = attendees[i];

                    // A target not in the list is no attraction, or was built since the last count.
                    if (meeting.m_Status != MeetingStatus.Waiting || party.Length == 0
                        || !m_Index.TryGetValue(meeting.m_Target, out int slot)
                        || !IsSightseeing(prefabs[i].m_Prefab, meeting.m_Phase))
                    {
                        continue;
                    }

                    Entity here = m_CurrentBuildings.TryGetComponent(party[0].m_Attendee, out CurrentBuilding current)
                        ? current.m_CurrentBuilding
                        : Entity.Null;

                    if (here != meeting.m_Target && m_Attractions[slot].HasRoom(party.Length))
                    {
                        m_Stats[AttractionCapacitySystem.kSavedKept]++;
                        AttractionCapacitySystem.Hold(m_Attractions, slot, party.Length);
                        continue;
                    }

                    m_Stats[AttractionCapacitySystem.kSavedMoved]++;

                    int other = AttractionCapacitySystem.PickOther(m_Attractions, ref m_Transforms,
                        meeting.m_Target, here, party.Length, ref random);

                    if (other >= 0)
                    {
                        AttractionCapacitySystem.Hold(m_Attractions, other, party.Length);
                        meeting.m_Target = m_Attractions[other].m_Building;
                    }
                    else
                    {
                        m_Stats[AttractionCapacitySystem.kNowhereElse]++;
                        meeting.m_Status = MeetingStatus.Done;
                    }

                    meetings[i] = meeting;
                }
            }

            private bool IsSightseeing(Entity prefab, int phase) =>
                m_MeetingDatas.TryGetBuffer(prefab, out DynamicBuffer<HaveCoordinatedMeetingData> phases)
                && phase < phases.Length
                && phases[phase].m_TravelPurpose.m_Purpose == Game.Citizens.Purpose.VisitAttractions;
        }
    }
}
