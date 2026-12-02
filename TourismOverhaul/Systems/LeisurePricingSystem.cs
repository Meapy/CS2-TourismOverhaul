using Game;
using Game.Economy;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Makes leisure venues affordable, by scaling what a visit consumes.
    ///
    /// GAME 1.7
    ///
    /// 1.7 rewrote how a visit is charged, and the history below describes the 1.6 formula. A visit
    /// now takes production per day / (visitor capacity x LeisureConfigData.m_BreakEvenOccupancy),
    /// spread over the day (LeisureUtils.TryGetServiceUsePerDay), and m_ServiceConsuming is unused.
    /// The cost setting therefore scales m_BreakEvenOccupancy (ApplyVisitCost). Tourists still skip
    /// the leisure cooldown (CitizenBehaviorSystem.DoLeisure), so the overspend it answers remains.
    /// Use is rounded randomly rather than floored at one unit, so the low-end floor described
    /// under "Note the floor" no longer applies.
    ///
    /// WHY LEISURE DOMINATES TOURIST SPENDING
    ///
    /// LeisureSystem:102 and :125 charge a visit as
    ///
    ///     num2 = max((int)(m_ServiceConsuming / kUpdateInterval), 1);   // units taken per visit
    ///     cost = num2 x marketPrice x GetServicePriceMultiplier(available, m_MaxService);
    ///
    /// Tourists are the ideal customer for driving that: CitizenBehaviorSystem:446-452 skips the
    /// cooldown and leisure-counter checks for them entirely, so a visitor is always willing to go
    /// out. Measured in a live city, non-lodging spending ran at roughly 24,000 per household per
    /// in-game day against a budget that allowed 1,050 — wallets emptied in under a day and the
    /// visitors were evicted as TouristNoMoney long before their stay was up. Leisure was ~71% of
    /// it.
    ///
    /// THE SURGE TERM IS NOT THE LEVER, AND IT POINTS THE OTHER WAY
    ///
    /// An earlier version of this system scaled m_MaxService, on the reasoning that more capacity
    /// means a lower surge multiplier. That is backwards. EconomyUtils:548-551 is
    ///
    ///     lerp(0.7f, 1.3f, saturate(1f - serviceAvailable / (float)maxServiceAvailable))
    ///
    /// so for a given stock, *raising* the maximum shrinks available/max and moves the multiplier
    /// toward 1.3 — dearer, not cheaper. Raising it does also lift the production ceiling, so stock
    /// can grow to meet it, which pulls the other way; the net effect is genuinely ambiguous. What
    /// is not ambiguous is the size: the whole term is clamped to [0.7, 1.3], so it can move a
    /// price by at most ±30% in either direction and could never account for a 23x overspend. The
    /// city in question already had capacity scaled x4 and leisure still dominated.
    ///
    /// WHAT THIS CHANGES
    ///
    /// m_ServiceConsuming is the input the charge is actually derived from, so scaling it scales
    /// the price directly and without a ceiling. This is the same relationship the notes record for
    /// rooms — LodgingProvider.m_Price is derived output, and the way to reprice a room is to scale
    /// consumption rather than fight the market price, which belongs to the resource economy.
    ///
    /// It helps twice over: a visit that draws less stock also leaves availability higher, which
    /// moves the surge term toward 0.7 on its own.
    ///
    /// Note the floor. num2 is max(..., 1), so once m_ServiceConsuming falls below kUpdateInterval
    /// (5) every visit takes one unit regardless and lowering the setting further does nothing.
    /// That is what bounds the useful range of LeisureCostPercent at the low end.
    ///
    /// Capacity scaling is kept, unchanged in effect, because it raises the production ceiling and
    /// so keeps venues from stalling — the same reason HotelCapacitySystem scales it for hotels.
    /// It is simply not the thing that makes leisure cheap.
    ///
    /// SCOPE: leisure venues only, the companies whose prefab carries LeisureProviderData, which is
    /// where LeisureSystem charges a visit (:98-108). Up to 2.0.1 the query took every prefab with
    /// ServiceCompanyData, which is every commercial company, so ordinary shops were rescaled too.
    ///
    /// It affects every customer at these venues, not only tourists. Residents get cheaper
    /// leisure too. That is unavoidable — the price is a property of the venue, not the visitor —
    /// and arguably right, since the crowding that caused the surge was never meant to be there.
    /// Lodging is excluded because HotelCapacitySystem owns it and would fight over the same field.
    ///
    /// The authored figures are held in a map rather than recovered by dividing out the last factor
    /// applied, so repeated changes always scale from the original and never compound a rounding
    /// error.
    ///
    /// PREFAB ENTITIES OUTLIVE A SAVE
    ///
    /// Up to 2.0.4 the map was cleared on every load, on the belief that prefab data is rebuilt from
    /// source then. It is not: prefab entities live for the whole game session, so on the second
    /// load in a session the "authored" figures recorded were the ones this system had already
    /// scaled, and they were scaled again. Measured by a player across three loads of one save:
    /// m_MaxService 20,000, 80,000, 320,000 and m_ServiceConsuming 20, 4, 1, while the log said x4
    /// every time. ServiceCompanySystem refills stock up to that maximum and ResourceAvailabilitySystem
    /// weights a service source by its stock with no cap, so land value beside every venue climbed
    /// with it. Only a restart of the game put it back.
    ///
    /// So the map is kept for the session, and each entry also holds what this system last wrote.
    /// A live value equal to that is ours and the recorded original stands; anything else means the
    /// prefab was rebuilt or changed by someone else, and the live value is taken as the new
    /// original. That holds whichever way the game treats prefab data on load.
    /// </summary>
    public partial class LeisurePricingSystem : GameSystemBase
    {
        private EntityQuery m_ServicePrefabQuery;

        private int m_AppliedMultiplier;
        private int m_AppliedCostPercent;

        /// <summary>
        /// Per venue prefab: authored m_MaxService and m_ServiceConsuming (xy), and the values this
        /// system last wrote over them (zw).
        ///
        /// Kept outside the component so every write is base x factor rather than a
        /// read-modify-write, which is what stops repeated setting changes from compounding. Kept for
        /// the whole session, not per save, because the prefab entities are.
        /// </summary>
        private NativeHashMap<Entity, int4> m_Authored;

        /// <summary>Prefabs adjusted, for diagnostics.</summary>
        public int AdjustedVenues { get; private set; }

        // Prefab data, so this only needs to run when the setting changes.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();

            m_Authored = new NativeHashMap<Entity, int4>(64, Allocator.Persistent);

            m_ServicePrefabQuery = GetEntityQuery(
                ComponentType.ReadWrite<Game.Companies.ServiceCompanyData>(),
                ComponentType.ReadOnly<IndustrialProcessData>(),
                ComponentType.ReadOnly<LeisureProviderData>(),
                ComponentType.ReadOnly<PrefabData>());

            m_CompanyQuery = GetEntityQuery(
                ComponentType.ReadWrite<Game.Companies.ServiceAvailable>(),
                ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.Exclude<Game.Common.Deleted>(),
                ComponentType.Exclude<Game.Tools.Temp>());

            m_LeisureConfigQuery = GetEntityQuery(ComponentType.ReadWrite<LeisureConfigData>());
        }

        private EntityQuery m_CompanyQuery;

        private EntityQuery m_LeisureConfigQuery;

        /// <summary>The game's own break-even occupancy, and the value this system last wrote.</summary>
        private float m_AuthoredBreakEven;
        private float m_WrittenBreakEven;

        protected override void OnDestroy()
        {
            if (m_Authored.IsCreated)
            {
                m_Authored.Dispose();
            }

            base.OnDestroy();
        }

        protected override void OnGameLoadingComplete(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);

            // Force a pass, so every venue prefab is checked against what was last written to it.
            // The recorded originals are kept: prefab entities outlive the save, and clearing them
            // here is what made each load in a session scale the already-scaled values again.
            m_AppliedMultiplier = 0;
            m_AppliedCostPercent = 0;

            // Now, before the simulation's first tick, not on the first update up to 4096 frames
            // later. In between, a venue's saved service stock, grown against the scaled maximum,
            // sat several times over the authored one: ServiceCompanySystem:169 flagged "not enough
            // customers" on every venue at once and the service price fell to its 0.7 floor, until
            // the update came round and it all went back as it was. Players saw it on every load.
            if (Mod.Settings != null && mode == GameMode.Game)
            {
                Apply(Mod.Settings);
                TrimServiceStock();
            }
        }

        /// <summary>
        /// Brings any commercial company's service stock at or over its prefab's maximum down to
        /// half of it, once per load. Stock above the maximum is unsold service that would take days to sell, and while
        /// it is there the company reads "not enough customers" and sells at the 0.7 price floor.
        ///
        /// Two ways it got there: up to 2.0.1 this system scaled every commercial company's
        /// capacity, not only leisure venues', so ordinary shops in older saves carry several times
        /// their maximum; and a venue's maximum drops back whenever the capacity setting is lowered.
        /// Hotels are left alone: HotelCapacitySystem sizes their maximum.
        /// </summary>
        private void TrimServiceStock()
        {
            if (m_CompanyQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            EntityManager.CompleteDependencyBeforeRW<Game.Companies.ServiceAvailable>();

            int trimmed = 0;
            int nearlyFull = 0;
            int checkedCompanies = 0;
            int ordinaryShops = 0;
            int fullOrdinaryShops = 0;
            NativeArray<Entity> companies = m_CompanyQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < companies.Length; i++)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(companies[i]).m_Prefab;

                    if (!EntityManager.HasComponent<Game.Companies.ServiceCompanyData>(prefab)
                        || (EntityManager.HasComponent<IndustrialProcessData>(prefab)
                            && (EntityManager.GetComponentData<IndustrialProcessData>(prefab).m_Output.m_Resource
                                & Resource.Lodging) != Resource.NoResource))
                    {
                        continue;
                    }

                    int max = EntityManager.GetComponentData<Game.Companies.ServiceCompanyData>(prefab).m_MaxService;
                    checkedCompanies++;
                    Game.Companies.ServiceAvailable stock =
                        EntityManager.GetComponentData<Game.Companies.ServiceAvailable>(companies[i]);

                    // Counted before any trim, for ShopRecoverySystem: how many ordinary shops sit
                    // on the game's own flag says whether this city was built on the inflated
                    // capacity of 2.0.1 and earlier.
                    if (max > 0 && ShopRecoverySystem.IsOrdinaryShop(EntityManager, prefab))
                    {
                        ordinaryShops++;

                        if (stock.m_ServiceAvailable > max * 0.9f)
                        {
                            fullOrdinaryShops++;
                        }
                    }

                    // To half the maximum, not to the maximum: ServiceCompanySystem:169 flags a
                    // company once stock is above 90% of it (m_NoCustomersServiceLimit), so a trim
                    // to 100% left every trimmed company flagged. Half is well clear of that and
                    // puts the service price multiplier at its neutral 1.0. At or above the maximum
                    // only: vanilla stock can sit anywhere below it.
                    if (max > 0 && stock.m_ServiceAvailable >= max)
                    {
                        stock.m_ServiceAvailable = max / 2;
                        EntityManager.SetComponentData(companies[i], stock);
                        trimmed++;
                    }
                    else if (max > 0 && stock.m_ServiceAvailable > max * 0.9f)
                    {
                        // Over the game's own 90% flag, but within capacity: vanilla stock can sit
                        // there, so it is left alone and only counted.
                        nearlyFull++;
                    }
                }
            }
            finally
            {
                companies.Dispose();
            }

            Mod.Log.Info(
                $"Service stock on load, {checkedCompanies} commercial companies: {trimmed} at or over " +
                $"capacity trimmed to half; {nearlyFull} between 90% and 100% of capacity left as they are " +
                $"(the game flags those itself); {fullOrdinaryShops} of {ordinaryShops} ordinary shops over 90%.");

            World.GetOrCreateSystemManaged<ShopRecoverySystem>().ConsiderStart(fullOrdinaryShops, ordinaryShops);
        }

        protected override void OnUpdate()
        {
            TourismOverhaulSetting settings = Mod.Settings;

            if (settings == null)
            {
                return;
            }

            Apply(settings);
        }

        private void Apply(TourismOverhaulSetting settings)
        {

            int multiplier = math.clamp(settings.LeisureCapacityMultiplier, 1, 10);
            int costPercent = math.clamp(settings.LeisureCostPercent, 5, 200);

            // Nothing to do unless one of the two factors has actually moved.
            if ((multiplier == m_AppliedMultiplier && costPercent == m_AppliedCostPercent)
                || m_ServicePrefabQuery.IsEmptyIgnoreFilter)
            {
                return;
            }

            int adjusted = 0;

            NativeArray<Entity> prefabs = m_ServicePrefabQuery.ToEntityArray(Allocator.Temp);
            try
            {
                for (int i = 0; i < prefabs.Length; i++)
                {
                    Entity prefab = prefabs[i];

                    // Hotels are HotelCapacitySystem's business. Two systems scaling the same field
                    // would multiply each other's work.
                    if (EntityManager.GetComponentData<IndustrialProcessData>(prefab)
                            .m_Output.m_Resource == Resource.Lodging)
                    {
                        continue;
                    }

                    Game.Companies.ServiceCompanyData data =
                        EntityManager.GetComponentData<Game.Companies.ServiceCompanyData>(prefab);

                    if (data.m_MaxService <= 0)
                    {
                        continue;
                    }

                    // The recorded original stands only while the prefab still holds exactly what
                    // was last written to it. First sight of a prefab, or a value someone else put
                    // there, is taken as the authored state.
                    int2 live = new int2(data.m_MaxService, data.m_ServiceConsuming);
                    int2 authored = live;
                    if (m_Authored.TryGetValue(prefab, out int4 record) && math.all(record.zw == live))
                    {
                        authored = record.xy;
                    }

                    data.m_MaxService = (int)math.min((long)authored.x * multiplier, int.MaxValue);

                    // Game 1.7 no longer reads m_ServiceConsuming (its prefab tooltip says so); the
                    // visit cost is set through LeisureConfigData below. Put back the authored
                    // value, in case an earlier build of this mod scaled it this session.
                    data.m_ServiceConsuming = authored.y;

                    EntityManager.SetComponentData(prefab, data);
                    m_Authored[prefab] = new int4(authored, data.m_MaxService, data.m_ServiceConsuming);
                    adjusted++;
                }
            }
            finally
            {
                prefabs.Dispose();
            }

            bool costApplied = ApplyVisitCost(costPercent, out float breakEven);

            m_AppliedMultiplier = multiplier;
            m_AppliedCostPercent = costPercent;
            AdjustedVenues = adjusted;

            Mod.Log.Info(
                $"Leisure venues: service capacity x{multiplier} across {adjusted} prefab(s); visit cost " +
                (costApplied
                    ? $"{costPercent}% of the game's (break-even occupancy {m_AuthoredBreakEven:0.###} -> {breakEven:0.###})."
                    : "unchanged, no LeisureConfigData found."));
        }

        /// <summary>
        /// Scales what a visit costs. Since game 1.7, LeisureSystem charges each visit
        /// m_ServiceUse = production per day / (visitor capacity x m_BreakEvenOccupancy), spread
        /// over the citizen's updates in a day (LeisureUtils.TryGetServiceUsePerDay), so use and
        /// price per visit are inversely proportional to m_BreakEvenOccupancy. Dividing it by the
        /// cost factor scales every visit by exactly that factor. The value is read by nothing
        /// else, so this touches only the charge and the stock check in the leisure search that
        /// asks whether a venue can serve one more visit.
        ///
        /// Base x factor, like the venue fields: the authored value is held here and recognised
        /// by the value this system last wrote, so a reload never compounds it.
        /// </summary>
        private bool ApplyVisitCost(int costPercent, out float breakEven)
        {
            breakEven = 0f;

            if (m_LeisureConfigQuery.IsEmptyIgnoreFilter)
            {
                return false;
            }

            Entity config = m_LeisureConfigQuery.GetSingletonEntity();
            LeisureConfigData data = EntityManager.GetComponentData<LeisureConfigData>(config);

            // Ours only while it still holds exactly what was last written.
            if (!(m_AuthoredBreakEven > 0f && data.m_BreakEvenOccupancy == m_WrittenBreakEven))
            {
                m_AuthoredBreakEven = data.m_BreakEvenOccupancy;
            }

            if (m_AuthoredBreakEven <= 0f)
            {
                return false;
            }

            data.m_BreakEvenOccupancy = m_AuthoredBreakEven * 100f / costPercent;
            EntityManager.SetComponentData(config, data);
            m_WrittenBreakEven = data.m_BreakEvenOccupancy;
            breakEven = m_WrittenBreakEven;
            return true;
        }
    }
}
