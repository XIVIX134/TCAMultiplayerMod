namespace TCAMultiplayer.Protocol
{
    public static class NetworkTargetId
    {
        private const ulong CampaignEntityMask = 1UL << 63;

        public static ulong FromCampaignEntity(uint entityId)
        {
            return entityId == 0 ? 0UL : CampaignEntityMask | entityId;
        }

        public static bool TryGetCampaignEntity(ulong targetId, out uint entityId)
        {
            if ((targetId & CampaignEntityMask) == 0)
            {
                entityId = 0;
                return false;
            }

            entityId = (uint)(targetId & 0xFFFFFFFFUL);
            return entityId != 0;
        }

        public static bool IsPeerId(ulong targetId)
        {
            return targetId != 0 && (targetId & CampaignEntityMask) == 0;
        }
    }
}
