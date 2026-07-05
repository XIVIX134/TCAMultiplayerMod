using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Combat
{
    /// <summary>
    /// Pure (engine-free) attribution rules for forwarded damage. Centralizes
    /// the decisions that keep campaign AI/SAM/AAA/environment damage from
    /// being stamped as player-owned, while player-origin damage keeps native
    /// fatal-DamageSource.SourceTarget kill credit:
    ///
    ///  - Sender: damage whose source is neither a resolved campaign entity
    ///    nor the local player's own aircraft is marked with the non-player
    ///    sentinel so no receiver can resolve it to a player Target.
    ///  - Receiver (host validation): clients may report non-player-origin
    ///    damage (their locally simulated AI munitions hitting clones) but may
    ///    never claim a concrete campaign entity as the attacker.
    ///  - Receiver (victim): only true player-origin damage seeds the
    ///    recent-remote-attacker fallback memory used by death classification.
    /// </summary>
    public static class DamageAttributionPolicy
    {
        /// <summary>
        /// Decide the AttackerCampaignEntityId to send for locally observed
        /// clone damage. A resolved campaign entity id always wins; otherwise
        /// damage from a source that is not the local player's own aircraft
        /// (AI munition's own Target, destroyed/unregistered SAM or AAA,
        /// dead/briefing local player) is marked non-player so it can never
        /// be credited to the sending peer.
        /// </summary>
        public static uint ResolveAttackerCampaignEntityId(
            uint resolvedCampaignEntityId,
            bool sourceIsLocalPlayerOwned)
        {
            if (resolvedCampaignEntityId != 0)
                return resolvedCampaignEntityId;
            return sourceIsLocalPlayerOwned
                ? 0u
                : DamagePacket.NonPlayerAttackerCampaignEntityId;
        }

        /// <summary>True when the id marks non-player (AI/SAM/environment) origin.</summary>
        public static bool IsNonPlayerAttacker(uint attackerCampaignEntityId)
        {
            return attackerCampaignEntityId == DamagePacket.NonPlayerAttackerCampaignEntityId;
        }

        /// <summary>
        /// Host-side validation of client-sent damage: a client may report
        /// player-origin (0) or non-player-origin (sentinel) damage, but only
        /// the host — the campaign damage authority — may name a concrete
        /// campaign entity as the attacker.
        /// </summary>
        public static bool ShouldRejectClientCampaignAttacker(uint attackerCampaignEntityId)
        {
            return attackerCampaignEntityId != 0
                && !IsNonPlayerAttacker(attackerCampaignEntityId);
        }

        /// <summary>
        /// Only player-origin damage against the local victim may seed the
        /// recent-remote-attacker memory. Campaign-entity damage (forwarded by
        /// the host under its own peer id) and non-player-origin damage would
        /// otherwise let a later unrelated death fall back to
        /// "recent-remote-damage" and miscredit the kill to a player.
        /// </summary>
        public static bool ShouldSeedRecentAttacker(bool isLocalVictim, uint attackerCampaignEntityId)
        {
            return isLocalVictim && attackerCampaignEntityId == 0;
        }
    }
}
