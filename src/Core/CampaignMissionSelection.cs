using System;

namespace TCAMultiplayer.Core
{
    /// <summary>
    /// Stable lobby selection for a native Arena campaign mission.
    /// </summary>
    public struct CampaignMissionSelection
    {
        public string CampaignName;
        public string CampaignMissionName;
        public string ArenaMissionName;

        public bool IsValid =>
            !string.IsNullOrWhiteSpace(CampaignName)
            && !string.IsNullOrWhiteSpace(CampaignMissionName)
            && !string.IsNullOrWhiteSpace(ArenaMissionName);

        public static CampaignMissionSelection Empty => default;

        public CampaignMissionSelection(string campaignName, string campaignMissionName, string arenaMissionName)
        {
            CampaignName = campaignName ?? "";
            CampaignMissionName = campaignMissionName ?? "";
            ArenaMissionName = arenaMissionName ?? "";
        }

        public bool Equals(CampaignMissionSelection other)
        {
            return string.Equals(CampaignName, other.CampaignName, StringComparison.Ordinal)
                && string.Equals(CampaignMissionName, other.CampaignMissionName, StringComparison.Ordinal)
                && string.Equals(ArenaMissionName, other.ArenaMissionName, StringComparison.Ordinal);
        }
    }
}
