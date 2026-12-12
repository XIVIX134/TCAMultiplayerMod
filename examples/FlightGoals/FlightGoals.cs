using System;
using BepInEx;
using TCAMultiplayer.Api;

namespace FlightGoals
{
    [BepInPlugin(Id, "Flight Goals", "1.0.0")]
    [BepInDependency("com.tcamp.mod")]
    public sealed class FlightGoalsPlugin : BaseUnityPlugin
    {
        private const string Id = "example.flightgoals";
        private IDisposable _mod;
        private TcampRuleSet _rules;
        private TcampLobbyChoice _bonus;
        private TcampObjective _goal;

        private void Awake()
        {
            _mod = TcampApi.RegisterMod(Id, new Version(1, 0, 0));
            _rules = TcampApi.RegisterGameMode(Id, "Campaign challenge");
            _bonus = TcampApi.RegisterLobbyChoice(Id + ".bonus", "Challenge bonus", new[] { "50", "100" });
            _goal = TcampApi.RegisterObjective(Id + ".progress", 3, _rules);
            _goal.OnChanged += ShowProgress;
            _goal.OnHostCompleted += AwardBonus;
            TcampApi.OnCampaignEntityKilled += OnCampaignEvent;
        }

        private void OnCampaignEvent(TcampCampaignKillEvent entry)
        {
            // Clients can replay notifications while recovering. Only the host advances a goal.
            if (TcampApi.IsHost && entry.KillerPeerId != 0) _goal.HostAdvance(entry.KillerPeerId);
        }

        private void ShowProgress(int progress)
        {
            if (_rules.IsSelected && progress > 0)
                TcampApi.ShowHudMessage($"Campaign challenge  {progress} / {_goal.Goal}");
        }

        private void AwardBonus(ulong peerId)
        {
            if (!TcampApi.HostAwardPoints(peerId, _bonus.Index == 0 ? 50 : 100, "Campaign challenge"))
                Logger.LogWarning("Could not award the campaign challenge bonus.");
        }

        private void OnDestroy()
        {
            TcampApi.OnCampaignEntityKilled -= OnCampaignEvent;
            _goal?.Dispose();
            _bonus?.Dispose();
            _rules?.Dispose();
            _mod?.Dispose();
        }
    }
}
