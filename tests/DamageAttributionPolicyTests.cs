using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Engine-free coverage of the damage attribution rules that keep campaign
    /// AI/SAM/AAA/environment kills from being credited to a human while
    /// preserving player kill credit against bots.
    /// </summary>
    [TestFixture]
    public class DamageAttributionPolicyTests
    {
        private const uint Sentinel = DamagePacket.NonPlayerAttackerCampaignEntityId;

        // ── Sender-side stamping ─────────────────────────────────────

        [Test]
        public void ResolveAttacker_ResolvedCampaignEntity_WinsRegardlessOfOwnership()
        {
            Assert.AreEqual(42u, DamageAttributionPolicy.ResolveAttackerCampaignEntityId(42u, sourceIsLocalPlayerOwned: false));
            // Defensive: a resolved campaign id also wins over a (contradictory)
            // player-owned claim — campaign resolution is authoritative.
            Assert.AreEqual(42u, DamageAttributionPolicy.ResolveAttackerCampaignEntityId(42u, sourceIsLocalPlayerOwned: true));
        }

        [Test]
        public void ResolveAttacker_PlayerOwnedSource_KeepsPlayerAttribution()
        {
            Assert.AreEqual(0u, DamageAttributionPolicy.ResolveAttackerCampaignEntityId(0u, sourceIsLocalPlayerOwned: true));
        }

        [Test]
        public void ResolveAttacker_UnresolvableNonPlayerSource_MarkedNonPlayer()
        {
            // AI missile carrying its own Target, destroyed/unregistered
            // SAM/AAA, or damage seen while local player is dead/briefing.
            Assert.AreEqual(Sentinel, DamageAttributionPolicy.ResolveAttackerCampaignEntityId(0u, sourceIsLocalPlayerOwned: false));
        }

        // ── Sentinel classification ──────────────────────────────────

        [Test]
        public void IsNonPlayerAttacker_OnlySentinelMatches()
        {
            Assert.IsTrue(DamageAttributionPolicy.IsNonPlayerAttacker(Sentinel));
            Assert.IsFalse(DamageAttributionPolicy.IsNonPlayerAttacker(0u));
            Assert.IsFalse(DamageAttributionPolicy.IsNonPlayerAttacker(1u));
            Assert.IsFalse(DamageAttributionPolicy.IsNonPlayerAttacker(Sentinel - 1));
        }

        // ── Host validation of client-sent damage ────────────────────

        [Test]
        public void HostValidation_ClientNamingConcreteCampaignEntity_IsRejected()
        {
            Assert.IsTrue(DamageAttributionPolicy.ShouldRejectClientCampaignAttacker(1u));
            Assert.IsTrue(DamageAttributionPolicy.ShouldRejectClientCampaignAttacker(1234u));
        }

        [Test]
        public void HostValidation_PlayerOriginAndNonPlayerOrigin_AreAccepted()
        {
            Assert.IsFalse(DamageAttributionPolicy.ShouldRejectClientCampaignAttacker(0u));
            Assert.IsFalse(DamageAttributionPolicy.ShouldRejectClientCampaignAttacker(Sentinel));
        }

        // ── Recent-remote-attacker seeding (death-credit fallback) ───

        [Test]
        public void RecentAttackerSeeding_OnlyPlayerOriginDamageToLocalVictim()
        {
            Assert.IsTrue(DamageAttributionPolicy.ShouldSeedRecentAttacker(isLocalVictim: true, attackerCampaignEntityId: 0u));
        }

        [Test]
        public void RecentAttackerSeeding_CampaignOrNonPlayerOrigin_NeverSeeds()
        {
            // Host-forwarded campaign AI damage (AttackerId == host peer id)
            // must not let a later death miscredit the host.
            Assert.IsFalse(DamageAttributionPolicy.ShouldSeedRecentAttacker(isLocalVictim: true, attackerCampaignEntityId: 7u));
            Assert.IsFalse(DamageAttributionPolicy.ShouldSeedRecentAttacker(isLocalVictim: true, attackerCampaignEntityId: Sentinel));
        }

        [Test]
        public void RecentAttackerSeeding_CloneMirrorDamage_NeverSeeds()
        {
            Assert.IsFalse(DamageAttributionPolicy.ShouldSeedRecentAttacker(isLocalVictim: false, attackerCampaignEntityId: 0u));
            Assert.IsFalse(DamageAttributionPolicy.ShouldSeedRecentAttacker(isLocalVictim: false, attackerCampaignEntityId: Sentinel));
        }

        // ── Wire-value sanity ────────────────────────────────────────

        [Test]
        public void Sentinel_RoundTripsThroughDamagePacketSerialization()
        {
            var packet = new DamagePacket
            {
                VictimId = 2,
                AttackerId = 1,
                Damage = 25,
                WeaponName = "SA-11A Gadfly",
                AttackerCampaignEntityId = Sentinel
            };

            var payload = PacketSerializer.SerializeDamage(packet);
            var restored = PacketSerializer.DeserializeDamage(payload);

            Assert.AreEqual(Sentinel, restored.AttackerCampaignEntityId);
            Assert.AreEqual("SA-11A Gadfly", restored.WeaponName);
        }
    }
}
