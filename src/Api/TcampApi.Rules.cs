using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Api
{
    /// <summary>A session setting rendered by the existing lobby on every peer.</summary>
    public sealed class TcampLobbyChoice : IDisposable
    {
        private readonly SyncedValue<int> _value;
        private readonly IDisposable _row;
        private readonly string[] _choices;
        private readonly int _initial;
        public int Index
        {
            get
            {
                int index = _value.Value;
                return index >= 0 && index < _choices.Length ? index : _initial;
            }
        }
        public string Selected => _choices[Index];
        public event Action<int> OnChanged { add => _value.OnChanged += value; remove => _value.OnChanged -= value; }

        internal TcampLobbyChoice(string id, string label, string[] choices, int initial, int order)
        {
            if (string.IsNullOrWhiteSpace(label) || choices == null || choices.Length < 2
                || Array.Exists(choices, string.IsNullOrWhiteSpace) || initial < 0 || initial >= choices.Length)
                throw new ArgumentException("Supply a label, two or more choices and a valid default index.");
            _choices = (string[])choices.Clone();
            _initial = initial;
            _value = TcampApi.RegisterSyncedValue(id, initial, Authority.Host, SyncScope.Session);
            _row = TcampApi.RegisterLobbySettingAction(new TcampLobbySettingAction {
                Id = id, Label = label, Order = order, GetValueText = () => Selected,
                OnHostClick = _ => HostSelect((Index + 1) % _choices.Length)
            });
        }

        public bool HostSelect(int index) => index >= 0 && index < _choices.Length
            && TcampApi.InSettingsLobby && _value.TrySet(index);
        public void Dispose() { _row.Dispose(); _value.Dispose(); }
    }

    /// <summary>One selectable set of rules running over the native game mode and score tracker.</summary>
    public sealed class TcampRuleSet : IDisposable
    {
        public readonly string Id, Label;
        internal TcampRuleSet(string id, string label) { Id = id; Label = label; }
        public bool IsSelected => TcampApi.SelectedRuleSet == this;
        public bool HostSelect() => TcampApi.SelectRuleSet(this);
        public event Action<uint> OnHostMatchStarted;
        internal void Started(uint match) => TcampApi.InvokeSafe(OnHostMatchStarted, match, nameof(OnHostMatchStarted));
        public void Dispose()
        {
            TcampApi.RemoveRuleSet(this);
            OnHostMatchStarted = null;
        }
    }

    /// <summary>Match progress lives in the host property store. Only an actual host advance can signal completion.</summary>
    public sealed class TcampObjective : IDisposable
    {
        private readonly SyncedValue<int> _progress;
        private readonly TcampRuleSet _mode;
        public readonly int Goal;
        public int Progress => _progress.Value;
        public bool Complete => Progress >= Goal;
        public event Action<int> OnChanged { add => _progress.OnChanged += value; remove => _progress.OnChanged -= value; }
        public event Action<ulong> OnHostCompleted;

        internal TcampObjective(string id, int goal, TcampRuleSet mode)
        {
            if (goal <= 0) throw new ArgumentOutOfRangeException(nameof(goal));
            Goal = goal;
            _mode = mode;
            _progress = TcampApi.RegisterSyncedValue(id, 0);
        }

        public bool HostAdvance(ulong peer, int amount = 1)
        {
            if (!TcampApi.IsHost || amount <= 0 || (_mode != null && !_mode.IsSelected)
                || !TcampApi.TryGetPlayer(peer, out var player) || !player.IsConnected) return false;
            int current = Progress;
            if (current >= Goal) return false;
            int next = current + Math.Min(Goal - current, amount);
            if (!_progress.TrySet(next)) return false;
            if (next == Goal && TcampApi.SessionId == player.Aircraft.SessionId && TcampApi.MatchId == player.Aircraft.MatchId)
                TcampApi.InvokeSafe(OnHostCompleted, peer, nameof(OnHostCompleted));
            return true;
        }

        public void Dispose() { _progress.Dispose(); OnHostCompleted = null; }
    }

    public static partial class TcampApi
    {
        private static readonly SortedDictionary<string, TcampRuleSet> RuleSets =
            new SortedDictionary<string, TcampRuleSet>(StringComparer.Ordinal);
        private static SyncedValue<string> _selected;
        private static IDisposable _modeRow;
        internal static bool InSettingsLobby => IsHost && _session.StateMachine.CurrentState == Core.GameState.HostingLobby;
        public static TcampRuleSet SelectedRuleSet => _selected != null && RuleSets.TryGetValue(_selected.Value, out var mode)
            ? mode : null;

        public static TcampLobbyChoice RegisterLobbyChoice(string id, string label, string[] choices,
            int defaultIndex = 0, int order = 0) => new TcampLobbyChoice(id, label, choices, defaultIndex, order);

        public static TcampObjective RegisterObjective(string id, int goal, TcampRuleSet mode = null)
            => new TcampObjective(id, goal, mode);

        public static TcampRuleSet RegisterGameMode(string id, string label)
        {
            if (!ModHandshakeRegistry.IsValidIdentifier(id) || string.IsNullOrWhiteSpace(label) || RuleSets.ContainsKey(id))
                throw new ArgumentException("A unique mode id and a label are required.");
            if (_selected == null)
                _selected = RegisterSyncedValue("tcamp.rules", "", Authority.Host, SyncScope.Session);
            var mode = new TcampRuleSet(id, label);
            RuleSets.Add(id, mode);
            if (_modeRow == null)
                _modeRow = RegisterLobbySettingAction(new TcampLobbySettingAction {
                    Id = "tcamp.rules", Label = "CUSTOM RULES", GetValueText = () => SelectedRuleSet?.Label ?? "OFF",
                    OnHostClick = _ => CycleRuleSet()
                });
            else ModLobbyRegistry.NotifyChanged();
            return mode;
        }

        private static void CycleRuleSet()
        {
            var current = SelectedRuleSet;
            TcampRuleSet next = null;
            foreach (var mode in RuleSets.Values)
            {
                if (current == null) { next = mode; break; }
                if (mode == current) current = null;
            }
            SelectRuleSet(next);
        }

        internal static bool SelectRuleSet(TcampRuleSet mode) => InSettingsLobby && _selected != null
            && (mode == null || (RuleSets.TryGetValue(mode.Id, out var found) && found == mode))
            && _selected.TrySet(mode?.Id ?? "");

        internal static void RemoveRuleSet(TcampRuleSet mode)
        {
            if (!RuleSets.TryGetValue(mode.Id, out var current) || current != mode) return;
            if (mode.IsSelected) SelectRuleSet(null);
            RuleSets.Remove(mode.Id);
            if (RuleSets.Count == 0) ClearRuleSets();
            else ModLobbyRegistry.NotifyChanged();
        }

        private static void ClearRuleSets()
        {
            RuleSets.Clear();
            _modeRow?.Dispose();
            _modeRow = null;
            _selected?.Dispose();
            _selected = null;
        }
    }
}
