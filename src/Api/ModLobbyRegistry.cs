using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace TCAMultiplayer.Api
{
    /// <summary>
    /// Describes a custom button row rendered inside TCAMP's Lobby
    /// "YOUR AIRCRAFT &amp; LOADOUT" card using TCAMP's native UI styling.
    /// </summary>
    public sealed class TcampLobbyAction
    {
        /// <summary>Unique stable identifier (e.g. <c>"qol.skins.select"</c>).</summary>
        public string Id;

        /// <summary>Left-hand row label (e.g. <c>"AIRCRAFT SKIN:"</c>).</summary>
        public string Label;

        /// <summary>Optional visibility filter given the currently selected aircraft name. Null means always visible.</summary>
        public Func<string, bool> IsVisible;

        /// <summary>Returns the button text for the currently selected aircraft name.</summary>
        public Func<string, string> GetButtonText;

        /// <summary>Invoked when clicked with the lobby canvas root Transform and selected aircraft name.</summary>
        public Action<Transform, string> OnClick;

        /// <summary>Deterministic ascending sort order (ties break by <see cref="Id"/>).</summary>
        public int Order;
    }

    /// <summary>
    /// Describes a custom match-setting row rendered inside TCAMP's Lobby
    /// "MISSION SETTINGS" card. Interactive button for the Host; read-only status row for Clients.
    /// </summary>
    public sealed class TcampLobbySettingAction
    {
        /// <summary>Unique stable identifier (e.g. <c>"arcade.missile.reload"</c>).</summary>
        public string Id;

        /// <summary>Left-hand row label (e.g. <c>"MISSILE RELOAD:"</c>).</summary>
        public string Label;

        /// <summary>Optional visibility filter. Null means always visible.</summary>
        public Func<bool> IsVisible;

        /// <summary>Returns the current display value shown to both Host and Clients (e.g. <c>"ENABLED"</c>).</summary>
        public Func<string> GetValueText;

        /// <summary>Invoked when the Host clicks the setting row, given the lobby canvas root Transform.</summary>
        public Action<Transform> OnHostClick;

        /// <summary>Deterministic ascending sort order (ties break by <see cref="Id"/>).</summary>
        public int Order;
    }

    /// <summary>
    /// Thread-safe ordered registry of third-party lobby aircraft and mission-setting actions.
    /// </summary>
    internal static class ModLobbyRegistry
    {
        private sealed class Entry
        {
            public long Token;
            public TcampLobbyAction Action;
        }

        private sealed class SettingEntry
        {
            public long Token;
            public TcampLobbySettingAction Action;
        }

        private static readonly object Sync = new object();
        private static readonly List<Entry> Entries = new List<Entry>();
        private static readonly List<SettingEntry> SettingEntries = new List<SettingEntry>();
        private static long _nextToken;
        private static TcampLobbyAction[] _snapshot = Array.Empty<TcampLobbyAction>();
        private static TcampLobbySettingAction[] _settingSnapshot = Array.Empty<TcampLobbySettingAction>();

        internal static event Action Changed;

        internal static IDisposable Register(TcampLobbyAction action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            if (string.IsNullOrWhiteSpace(action.Id))
                throw new ArgumentException("TcampLobbyAction.Id must not be empty.", nameof(action));
            if (action.OnClick == null)
                throw new ArgumentException("TcampLobbyAction.OnClick must not be null.", nameof(action));

            long token;
            Action notify;
            lock (Sync)
            {
                token = ++_nextToken;
                Entries.Add(new Entry { Token = token, Action = action });
                RebuildSnapshotLocked();
                notify = Changed;
            }

            InvokeSafe(notify);
            return new Handle(token, isSetting: false);
        }

        internal static IDisposable RegisterSetting(TcampLobbySettingAction action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));
            if (string.IsNullOrWhiteSpace(action.Id))
                throw new ArgumentException("TcampLobbySettingAction.Id must not be empty.", nameof(action));
            if (action.OnHostClick == null)
                throw new ArgumentException("TcampLobbySettingAction.OnHostClick must not be null.", nameof(action));

            long token;
            Action notify;
            lock (Sync)
            {
                token = ++_nextToken;
                SettingEntries.Add(new SettingEntry { Token = token, Action = action });
                RebuildSettingSnapshotLocked();
                notify = Changed;
            }

            InvokeSafe(notify);
            return new Handle(token, isSetting: true);
        }

        internal static TcampLobbyAction[] GetSnapshot()
        {
            lock (Sync)
                return _snapshot;
        }

        internal static TcampLobbySettingAction[] GetSettingSnapshot()
        {
            lock (Sync)
                return _settingSnapshot;
        }

        internal static void NotifyChanged()
        {
            Action notify;
            lock (Sync) notify = Changed;
            InvokeSafe(notify);
        }

        internal static void ClearForTests()
        {
            Action notify;
            lock (Sync)
            {
                Entries.Clear();
                SettingEntries.Clear();
                _snapshot = Array.Empty<TcampLobbyAction>();
                _settingSnapshot = Array.Empty<TcampLobbySettingAction>();
                notify = Changed;
            }
            InvokeSafe(notify);
        }

        private static void Unregister(long token, bool isSetting)
        {
            bool removed = false;
            Action notify = null;
            lock (Sync)
            {
                if (isSetting)
                {
                    for (int i = SettingEntries.Count - 1; i >= 0; i--)
                    {
                        if (SettingEntries[i].Token == token)
                        {
                            SettingEntries.RemoveAt(i);
                            removed = true;
                            break;
                        }
                    }
                    if (removed)
                    {
                        RebuildSettingSnapshotLocked();
                        notify = Changed;
                    }
                }
                else
                {
                    for (int i = Entries.Count - 1; i >= 0; i--)
                    {
                        if (Entries[i].Token == token)
                        {
                            Entries.RemoveAt(i);
                            removed = true;
                            break;
                        }
                    }
                    if (removed)
                    {
                        RebuildSnapshotLocked();
                        notify = Changed;
                    }
                }
            }
            if (removed)
                InvokeSafe(notify);
        }

        private static void RebuildSnapshotLocked()
        {
            _snapshot = Entries
                .OrderBy(e => e.Action.Order)
                .ThenBy(e => e.Action.Id, StringComparer.Ordinal)
                .ThenBy(e => e.Token)
                .Select(e => e.Action)
                .ToArray();
        }

        private static void RebuildSettingSnapshotLocked()
        {
            _settingSnapshot = SettingEntries
                .OrderBy(e => e.Action.Order)
                .ThenBy(e => e.Action.Id, StringComparer.Ordinal)
                .ThenBy(e => e.Token)
                .Select(e => e.Action)
                .ToArray();
        }

        private static void InvokeSafe(Action callback)
        {
            if (callback == null) return;
            foreach (Delegate d in callback.GetInvocationList())
            {
                try { ((Action)d)(); }
                catch { }
            }
        }

        private sealed class Handle : IDisposable
        {
            private long _token;
            private readonly bool _isSetting;
            public Handle(long token, bool isSetting) { _token = token; _isSetting = isSetting; }
            public void Dispose()
            {
                long t = System.Threading.Interlocked.Exchange(ref _token, 0);
                if (t != 0)
                    Unregister(t, _isSetting);
            }
        }
    }
}
