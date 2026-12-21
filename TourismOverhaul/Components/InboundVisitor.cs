using Unity.Entities;

namespace TourismOverhaul.Components
{
    /// <summary>
    /// On each citizen of a party set down at a rail, air or sea connection, until they are in the
    /// city. Followed by ArrivalJourneySystem, which plans their way in and counts how they came.
    ///
    /// Not saved. A visitor still on the way in when the city is saved finishes the journey as
    /// before, but is not counted, and one still waiting for a route gets the game's.
    /// </summary>
    public struct InboundVisitor : IComponentData
    {
        /// <summary>Not yet given a route.</summary>
        public const byte Waiting = 0;

        /// <summary>A route along the line has been asked for.</summary>
        public const byte Asked = 1;

        /// <summary>On a route along the line, not yet aboard.</summary>
        public const byte Routed = 2;

        /// <summary>No route along the line, so the game's own choice stands.</summary>
        public const byte NoRoute = 3;

        /// <summary>Aboard a plane, ship or train; <see cref="m_Mode"/> says which.</summary>
        public const byte Aboard = 4;

        /// <summary>1 train, 2 air, 3 ship, as in ArrivalMode: assigned at first, then what they boarded.</summary>
        public byte m_Mode;

        public byte m_Stage;

        /// <summary>Frame they were given their route along the line.</summary>
        public uint m_Since;
    }
}
