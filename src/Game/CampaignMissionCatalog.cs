using System;
using System.Collections.Generic;
using System.Linq;
using Falcon;
using Falcon.Game2.Arena2;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Reads native Arena campaign data and exposes stable descriptors for
    /// multiplayer lobby selection. Single-player unlock/progress rules are
    /// intentionally ignored for co-op scenarios.
    /// </summary>
    public class CampaignMissionCatalog
    {
        private const string Tag = "CAMPAIGN-CATALOG";
        private const int MaxMissingArenaNamesToLog = 8;
        private static bool _loggedCatalogSummary;

        public IReadOnlyList<CampaignMissionDescriptor> GetAllUnlockedMissions()
        {
            var result = new List<CampaignMissionDescriptor>();
            try
            {
                var campaigns = GameData.Core?.Campaigns?.Data;
                if (campaigns == null)
                    return result;

                int includedCampaigns = 0;
                int hiddenCampaigns = 0;
                int missionsSeen = 0;
                int missionsWithoutArena = 0;
                int missionsMissingArena = 0;
                var missingArenaNames = new List<string>();

                foreach (var entry in new SortedList<string, Campaign>(campaigns))
                {
                    var campaign = entry.Value;
                    if (campaign == null)
                        continue;
                    if (campaign.IsHidden)
                    {
                        hiddenCampaigns++;
                        continue;
                    }

                    includedCampaigns++;

                    foreach (var mission in campaign.Missions ?? Enumerable.Empty<CampaignMission>())
                    {
                        if (mission == null)
                            continue;

                        missionsSeen++;
                        if (string.IsNullOrWhiteSpace(mission.Arena))
                        {
                            missionsWithoutArena++;
                            continue;
                        }

                        if (IsExcludedFromCoop(campaign.Name, mission.Arena))
                            continue;

                        var arena = GameData.Core?.ArenaMissions?.GetData(mission.Arena);
                        if (arena == null)
                        {
                            missionsMissingArena++;
                            if (missingArenaNames.Count < MaxMissingArenaNamesToLog)
                                missingArenaNames.Add($"{campaign.Name}/{mission.Name}->{mission.Arena}");
                            continue;
                        }

                        result.Add(BuildDescriptor(campaign, mission, arena));
                    }
                }

                LogCatalogSummary(
                    includedCampaigns,
                    hiddenCampaigns,
                    missionsSeen,
                    result.Count,
                    missionsWithoutArena,
                    missionsMissingArena,
                    missingArenaNames);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to read campaign catalog: {ex.Message}");
            }

            return result;
        }

        // Prelude's "Island Tour" (T01) is won only by "the player" taking off and
        // landing. The native runtime credits those only to the host's own aircraft,
        // so clients could never complete it; co-op omits that mission.
        internal static bool IsExcludedFromCoop(string campaignName, string arenaName)
            => string.Equals(campaignName, "__C01", StringComparison.Ordinal)
                && string.Equals(arenaName, "T01", StringComparison.Ordinal);

        public CampaignMissionDescriptor GetFirstMission()
        {
            var missions = GetAllUnlockedMissions();
            return missions.Count > 0 ? missions[0] : null;
        }

        public CampaignMissionDescriptor Resolve(CampaignMissionSelection selection)
        {
            if (!selection.IsValid)
                return null;

            try
            {
                var campaign = GameData.Core?.Campaigns?.GetData(selection.CampaignName);
                if (campaign == null || campaign.IsHidden)
                    return null;

                var campaignMission = campaign.GetMissionByName(selection.CampaignMissionName);
                if (campaignMission == null)
                    return null;

                if (!string.Equals(campaignMission.Arena, selection.ArenaMissionName, StringComparison.Ordinal))
                    return null;
                if (IsExcludedFromCoop(campaign.Name, campaignMission.Arena))
                    return null;

                var arena = GameData.Core?.ArenaMissions?.GetData(campaignMission.Arena);
                return arena != null ? BuildDescriptor(campaign, campaignMission, arena) : null;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to resolve campaign mission '{selection.CampaignName}/{selection.CampaignMissionName}': {ex.Message}");
                return null;
            }
        }

        public CampaignMissionDescriptor ResolveOrFirst(CampaignMissionSelection selection)
        {
            return Resolve(selection) ?? GetFirstMission();
        }

        public ArenaMissionParams CreateMissionParams(CampaignMissionSelection selection)
        {
            var descriptor = Resolve(selection);
            if (descriptor == null)
                return null;

            return new ArenaMissionParams(
                descriptor.CampaignName,
                descriptor.CampaignMissionName,
                descriptor.ArenaMissionName,
                wasMissionRequested: true);
        }

        private static CampaignMissionDescriptor BuildDescriptor(
            Campaign campaign,
            CampaignMission campaignMission,
            ArenaMission arena)
        {
            string displayName = string.IsNullOrWhiteSpace(campaignMission.Name)
                ? arena.Name
                : campaignMission.Name;
            string campaignDisplayName = string.IsNullOrWhiteSpace(campaign.DisplayName)
                ? campaign.Name
                : campaign.DisplayName;

            string recommendedAircraft = string.IsNullOrWhiteSpace(arena.SelectedAircraft)
                ? FirstOrEmpty(arena.PlayableAircraft)
                : arena.SelectedAircraft;

            return new CampaignMissionDescriptor
            {
                CampaignName = campaign.Name ?? "",
                CampaignDisplayName = campaignDisplayName ?? "",
                CampaignMissionName = campaignMission.Name ?? "",
                MissionDisplayName = displayName ?? "",
                ArenaMissionName = arena.Name ?? campaignMission.Arena ?? "",
                ArenaDisplayName = string.IsNullOrWhiteSpace(arena.Name) ? campaignMission.Arena ?? "" : arena.Name,
                MapName = arena.Map ?? "",
                Description = arena.Description ?? "",
                Tactical = arena.Tactical ?? "",
                PlayerFaction = arena.PlayerFaction ?? "",
                HomeBase = arena.HomeBase ?? "",
                RecommendedAircraft = recommendedAircraft ?? "",
                RecommendedLoadout = arena.PlayerLoadout ?? "",
                RecommendedAmmoBelt = arena.PlayerAmmoBelt ?? "",
                StartTimeHours = arena.StartTimeHours,
                TimePasses = arena.TimePasses,
                PilotsAvailable = arena.PilotsAvailable,
                TicketsBlue = arena.TicketsBlue,
                TicketsRed = arena.TicketsRed,
                PlayerTicketCost = arena.PlayerTicketCost,
                PlayableAircraft = arena.PlayableAircraft?.ToArray() ?? Array.Empty<string>(),
                PrimaryObjectiveCount = arena.GetPrimaryObjectives()?.Count ?? 0,
                SecondaryObjectiveCount = arena.GetSecondaryObjectives()?.Count ?? 0
            };
        }

        private static string FirstOrEmpty(IList<string> values)
        {
            return values != null && values.Count > 0 ? values[0] : "";
        }

        private static void LogCatalogSummary(
            int includedCampaigns,
            int hiddenCampaigns,
            int missionsSeen,
            int loadedMissions,
            int missionsWithoutArena,
            int missionsMissingArena,
            IReadOnlyList<string> missingArenaNames)
        {
            if (_loggedCatalogSummary)
                return;

            _loggedCatalogSummary = true;
            Log.Info(
                Tag,
                $"Loaded {loadedMissions}/{missionsSeen} playable Arena campaign missions from {includedCampaigns} campaigns "
                    + $"(hidden campaigns skipped={hiddenCampaigns}, no Arena ref={missionsWithoutArena}, missing Arena data={missionsMissingArena})");

            if (missionsMissingArena > 0 && missingArenaNames != null && missingArenaNames.Count > 0)
            {
                string suffix = missionsMissingArena > missingArenaNames.Count ? ", ..." : "";
                Log.Warning(Tag, $"Skipped campaign missions with missing Arena data: {string.Join(", ", missingArenaNames)}{suffix}");
            }
        }
    }

    public class CampaignMissionDescriptor
    {
        public string CampaignName;
        public string CampaignDisplayName;
        public string CampaignMissionName;
        public string MissionDisplayName;
        public string ArenaMissionName;
        public string ArenaDisplayName;
        public string MapName;
        public string Description;
        public string Tactical;
        public string PlayerFaction;
        public string HomeBase;
        public string RecommendedAircraft;
        public string RecommendedLoadout;
        public string RecommendedAmmoBelt;
        public float StartTimeHours;
        public bool TimePasses;
        public int PilotsAvailable;
        public int TicketsBlue;
        public int TicketsRed;
        public int PlayerTicketCost;
        public string[] PlayableAircraft = Array.Empty<string>();
        public int PrimaryObjectiveCount;
        public int SecondaryObjectiveCount;

        public CampaignMissionSelection Selection =>
            new CampaignMissionSelection(CampaignName, CampaignMissionName, ArenaMissionName);
    }
}
