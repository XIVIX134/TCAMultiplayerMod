using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using BepInEx.Logging;
using Falcon.Targeting;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class CampaignKillAttributionTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static void Set(object owner, string name, object value)
            => owner.GetType().GetField(name, Private).SetValue(owner, value);

        private sealed class TargetReferences : IEqualityComparer<Target>
        {
            public bool Equals(Target x, Target y) => ReferenceEquals(x, y);
            public int GetHashCode(Target target) => RuntimeHelpers.GetHashCode(target);
        }

        private sealed class Attribution : IDisposable
        {
            internal readonly GameSession Session;
            internal readonly ConnectionManager Connection;
            internal readonly WorldSyncChannel States;
            internal readonly NativeWorldReplication Adapter;
            internal readonly Target Source;

            internal Attribution(bool host = true, ulong owner = 2)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("CampaignKillAttribution"));
                Session = new GameSession(host) { SessionId = 42, MatchId = 7, LocalPeerId = host ? 1UL : 2UL };
                Session.AddPlayer(1, "Host"); Session.AddPlayer(2, "Pilot");
                Session.ApplyHostLife(2, 9);
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateClient(2));
                States = new WorldSyncChannel(Session, Connection, new WorldScope(42, 7));

                // Real native managed Target wrapper, with no live Unity object.
                // This exercises the shared production provider without native
                // construction or hierarchy access. Reference equality replaces
                // Unity's comparer, whose static initializer requires the engine.
                // Full tracker fake-null behavior uses the separate stub fixture;
                // physics and native callbacks require the isolated game probe.
                Source = (Target)FormatterServices.GetUninitializedObject(typeof(Target));
                Adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                Set(Adapter, "_session", Session); Set(Adapter, "_states", States);
                Set(Adapter, "_targetIds", new Dictionary<Target, ulong>(new TargetReferences()) { [Source] = 12 });
                Set(Adapter, "_actorOwners", new Dictionary<ulong, ulong> { [12] = owner });
                foreach (string field in new[] { "_damageBodies", "_targets", "_views" })
                    Set(Adapter, field, Activator.CreateInstance(typeof(NativeWorldReplication).GetField(field, Private).FieldType));
            }

            internal ulong Resolve(Target source)
                => Adapter.ResolveCampaignAttackerPeer(source);

            public void Dispose() { States.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [Test]
        public void RetainedNativeWrapper_ResolvesCanonicalOwnerAfterDeathAndNewLife()
        {
            using (var r = new Attribution())
            {
                Assert.AreEqual(2UL, r.Resolve(r.Source));
                r.Session.EndPlayerLife(2);
                Assert.AreEqual(2UL, r.Resolve(r.Source));
                Assert.IsTrue(r.Session.ApplyHostLife(2, 10));
                Assert.AreEqual(2UL, r.Resolve(r.Source), "Source belongs to the firing pilot across aircraft lives");
                Assert.AreEqual(10u, r.Session.GetPlayer(2).LifeId);
                Assert.AreEqual(0, r.Session.GetPlayer(2).Kills, "Attribution alone never changes scores");
            }
        }

        [Test]
        public void ActorRetirementHandler_RetainsInFlightSourceOwnership()
        {
            using (var r = new Attribution())
            {
                typeof(NativeWorldReplication).GetMethod("OnRemoved", Private).Invoke(r.Adapter, new object[] { 12UL });
                Assert.AreEqual(2UL, r.Resolve(r.Source));
            }
        }

        [Test]
        public void SameActorBoundToReplacementWrapper_DoesNotForgetOldHeldSource()
        {
            using (var r = new Attribution())
            {
                var replacement = (Target)FormatterServices.GetUninitializedObject(typeof(Target));
                var ids = (IDictionary)typeof(NativeWorldReplication).GetField("_targetIds", Private).GetValue(r.Adapter);
                ids[replacement] = 12UL;
                Assert.AreEqual(2UL, r.Resolve(r.Source)); Assert.AreEqual(2UL, r.Resolve(replacement));
                Assert.AreEqual(9u, r.Session.GetPlayer(2).LifeId);
            }
        }

        [TestCase(0UL), TestCase(99UL)]
        public void CampaignOrUnknownOwner_CannotBecomePlayerCredit(ulong owner)
        {
            using (var r = new Attribution(owner: owner))
                Assert.AreEqual(0UL, r.Resolve(r.Source));
        }

        [Test]
        public void MissingOrUnregisteredSource_IsUncredited()
        {
            using (var r = new Attribution())
            {
                Assert.AreEqual(0UL, r.Resolve(null));
                var unknown = (Target)FormatterServices.GetUninitializedObject(typeof(Target));
                Assert.AreEqual(0UL, r.Resolve(unknown));
            }
        }

        [TestCase(true), TestCase(false)]
        public void SessionOrMatchChange_RejectsRetainedSource(bool sessionChange)
        {
            using (var r = new Attribution())
            {
                if (sessionChange) r.Session.SessionId++; else r.Session.MatchId++;
                Assert.AreEqual(0UL, r.Resolve(r.Source));
            }
        }

        [Test]
        public void InvalidWorldScopeOrDisposedWorld_RejectsRetainedSource()
        {
            using (var r = new Attribution())
            {
                r.States.Reset(default);
                Assert.AreEqual(0UL, r.Resolve(r.Source));
                r.States.Reset(new WorldScope(42, 7)); Set(r.Adapter, "_disposed", true);
                Assert.AreEqual(0UL, r.Resolve(r.Source));
            }
        }

        [Test]
        public void ClientCannotProvideAuthoritativeAttribution()
        {
            using (var r = new Attribution(host: false))
                Assert.AreEqual(0UL, r.Resolve(r.Source));
        }

        [Test]
        public void DepartedPlayer_IsUncredited()
        {
            using (var r = new Attribution())
            {
                r.Session.RemovePlayer(2);
                Assert.AreEqual(0UL, r.Resolve(r.Source));
            }
        }
    }
}
