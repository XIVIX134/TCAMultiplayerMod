// Built ONLY by NativeRearmEditingFixture.ps1. The complete, unmodified
// SortieEndPatch and selected Plugin wiring/continuation are separate snapshots.
// Native UI, Unity objects, session data and UniTask scheduling are explicit
// boundaries. This does not launch a game or simulate authoritative store repair.
#if NATIVE_REARM_EDITING_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Cysharp.Threading.Tasks;
using Falcon.Game2.UI;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Patches;

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class)]
    internal sealed class AsyncMethodBuilderAttribute : Attribute
    {
        public Type BuilderType { get; }
        public AsyncMethodBuilderAttribute(Type builderType) { BuilderType = builderType; }
    }
}
namespace Cysharp.Threading.Tasks
{
    // Bridge the unchanged production async method to a controllable Task.
    // Await remains genuinely incomplete until the native boundary completes.
    [AsyncMethodBuilder(typeof(UniTaskBuilder<>))]
    public struct UniTask<T>
    {
        internal readonly Task<T> Inner;
        public UniTask(Task<T> task) { Inner = task; }
        public TaskAwaiter<T> GetAwaiter() => Inner.GetAwaiter();
    }
    public struct UniTaskBuilder<T>
    {
        private AsyncTaskMethodBuilder<T> _builder;
        public static UniTaskBuilder<T> Create() => new UniTaskBuilder<T> { _builder = AsyncTaskMethodBuilder<T>.Create() };
        public UniTask<T> Task => new UniTask<T>(_builder.Task);
        public void SetResult(T result) => _builder.SetResult(result);
        public void SetException(Exception error) => _builder.SetException(error);
        public void SetStateMachine(IAsyncStateMachine state) => _builder.SetStateMachine(state);
        public void Start<TState>(ref TState state) where TState : IAsyncStateMachine => _builder.Start(ref state);
        public void AwaitOnCompleted<TAwaiter, TState>(ref TAwaiter awaiter, ref TState state)
            where TAwaiter : INotifyCompletion where TState : IAsyncStateMachine => _builder.AwaitOnCompleted(ref awaiter, ref state);
        public void AwaitUnsafeOnCompleted<TAwaiter, TState>(ref TAwaiter awaiter, ref TState state)
            where TAwaiter : ICriticalNotifyCompletion where TState : IAsyncStateMachine => _builder.AwaitUnsafeOnCompleted(ref awaiter, ref state);
    }
    [AsyncMethodBuilder(typeof(UniTaskVoidBuilder))]
    public struct UniTaskVoid
    {
        internal Task Inner;
        public void Forget() { Boundary.Deferred.Add(Inner); }
    }
    public struct UniTaskVoidBuilder
    {
        private AsyncTaskMethodBuilder _builder;
        public static UniTaskVoidBuilder Create() => new UniTaskVoidBuilder { _builder = AsyncTaskMethodBuilder.Create() };
        public UniTaskVoid Task => new UniTaskVoid { Inner = _builder.Task };
        public void SetResult() => _builder.SetResult();
        public void SetException(Exception error) => _builder.SetException(error);
        public void SetStateMachine(IAsyncStateMachine state) => _builder.SetStateMachine(state);
        public void Start<TState>(ref TState state) where TState : IAsyncStateMachine => _builder.Start(ref state);
        public void AwaitOnCompleted<TAwaiter, TState>(ref TAwaiter awaiter, ref TState state)
            where TAwaiter : INotifyCompletion where TState : IAsyncStateMachine => _builder.AwaitOnCompleted(ref awaiter, ref state);
        public void AwaitUnsafeOnCompleted<TAwaiter, TState>(ref TAwaiter awaiter, ref TState state)
            where TAwaiter : ICriticalNotifyCompletion where TState : IAsyncStateMachine => _builder.AwaitUnsafeOnCompleted(ref awaiter, ref state);
    }
    public enum PlayerLoopTiming { Update }
    public static class UniTask
    {
        public static Task Yield(PlayerLoopTiming timing)
        {
            var completion = new TaskCompletionSource<bool>();
            Boundary.Frames.Add(completion);
            return completion.Task;
        }
    }
}
namespace UnityEngine
{
    public class Object
    {
        public bool Destroyed;
        public static bool operator ==(Object a, Object b) => ReferenceEquals(a, null)
            ? ReferenceEquals(b, null) || b.Destroyed : ReferenceEquals(b, null) ? a.Destroyed : ReferenceEquals(a, b);
        public static bool operator !=(Object a, Object b) => !(a == b);
        public static implicit operator bool(Object value) => value != null;
        public override bool Equals(object other) => ReferenceEquals(this, other);
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
    public class GameObject : Object
    {
        public bool Active = true;
        public void SetActive(bool active) { Active = active; }
    }
}
namespace UnityEngine.UI
{
    public class Button
    {
        public UnityEngine.GameObject gameObject = new UnityEngine.GameObject();
        public bool interactable = true;
        public readonly ClickEvent onClick = new ClickEvent();
        public T GetComponentInChildren<T>(bool includeInactive) where T : class => null;
        public sealed class ClickEvent
        {
            private readonly List<Action> _listeners = new List<Action>();
            public void AddListener(Action listener) { _listeners.Add(listener); }
            public void RemoveAllListeners() { _listeners.Clear(); }
            public void Invoke() { foreach (var listener in _listeners.ToArray()) listener(); }
        }
    }
}
namespace TMPro { public class TextMeshProUGUI { public string text; } }
namespace HarmonyLib
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
    public class HarmonyPatch : Attribute
    {
        public HarmonyPatch() { }
        public HarmonyPatch(Type type, string method) { }
    }
    public class HarmonyPostfix : Attribute { }
    public static class AccessTools
    {
        public static FieldInfo Field(Type type, string name) => type.GetField(name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
    }
}
namespace Falcon.Stores
{
    public class StoresManagement
    {
        public string LastLoadoutName = "Air Superiority";
        public int NativeLoadCalls;
        // Explicit native load boundary: only its observable name/call count.
        // The archived engine implementation unloads/reloads stores, fuel, gun,
        // countermeasures, then sets LastLoadoutName and invokes OnLoadoutLoaded.
        // None of those engine internals is reimplemented or claimed tested here.
        public void LoadLoadout(string selected) { NativeLoadCalls++; LastLoadoutName = selected; }
    }
}
namespace Falcon.UniversalAircraft
{
    public class UniAircraft : UnityEngine.Object
    {
        public static UniAircraft Player;
        public Falcon.Stores.StoresManagement Stores = new Falcon.Stores.StoresManagement();
    }
}
namespace Falcon.Game2.UI
{
    public class PauseMenu
    {
        public enum Result { Resume, FinishMission }
        private UnityEngine.UI.Button FinishMissionButton = new UnityEngine.UI.Button();
        private UnityEngine.UI.Button ExitGameButton = new UnityEngine.UI.Button();
        private UnityEngine.UI.Button ResumeButton = new UnityEngine.UI.Button();
        public UniTask<Result> ShowPauseMenu() => throw new NotSupportedException("Outside this fixture");
    }
    public class RearmRefuelDialog
    {
        public enum Action { Resume, EndSortie }
        public struct RearmResult { public Action Action; public string Loadout; }
        private UnityEngine.UI.Button EndSortieButton = new UnityEngine.UI.Button();
        private UnityEngine.UI.Button RearmRefuelButton = new UnityEngine.UI.Button();
        private UnityEngine.UI.Button SelectLoadoutButton = new UnityEngine.UI.Button();
        internal readonly TaskCompletionSource<RearmResult> Completion = new TaskCompletionSource<RearmResult>();
        internal UniAircraft Aircraft;
        public UniTask<RearmResult> RunLoadoutSelector(UniAircraft player)
        {
            Aircraft = player;
            return new UniTask<RearmResult>(Completion.Task);
        }
        internal void ClickSelect(string selected)
        {
            Aircraft.Stores.LoadLoadout(selected);
            SelectLoadoutButton.onClick.Invoke();
        }
        internal void ClickRefuel()
        {
            Aircraft.Stores.LoadLoadout(Aircraft.Stores.LastLoadoutName);
            RearmRefuelButton.onClick.Invoke();
        }
        internal void CleanupNativeListeners()
        {
            EndSortieButton.onClick.RemoveAllListeners();
            RearmRefuelButton.onClick.RemoveAllListeners();
            SelectLoadoutButton.onClick.RemoveAllListeners();
        }
    }
}
namespace TCAMultiplayer.Core
{
    internal static class Log
    {
        internal static readonly List<string> Warnings = new List<string>();
        public static void Info(string category, string text) { }
        public static void Warning(string category, string text) { Warnings.Add(text); }
    }
    internal enum GameState { Disconnected, InGame, ReturningToLobby, Respawning }
    internal class StateMachine { internal GameState CurrentState = GameState.InGame; }
    internal class PlayerInfo { internal uint LifeId = 9, LoadoutEpoch = 4; internal bool IsAlive = true, IsAwaitingRespawn; }
    internal class GameSession
    {
        internal ulong SessionId = 42, LocalPeerId = 2;
        internal uint MatchId = 7;
        internal bool IsHost;
        internal StateMachine StateMachine = new StateMachine();
        internal PlayerInfo Player = new PlayerInfo();
        internal PlayerInfo GetLocalPlayer() => Player;
        // Explicit session live-life boundary; session admission/locking is not
        // under test. The captured production continuation supplies the life.
        internal bool IsCurrentLiveLife(ulong peer, uint life) => peer == LocalPeerId && Player != null
            && Player.IsAlive && !Player.IsAwaitingRespawn && Player.LifeId != 0 && Player.LifeId == life;
    }
}

// Only these native/session endpoints are substituted. Scope policy belongs to
// the extracted production Plugin continuation when that API is present.
internal sealed class SpawnBoundary { internal UniAircraft LocalAircraft = new UniAircraft(); }
internal sealed class WorldBoundary { internal bool Active = true; internal Func<bool> LocalLoadoutEditing; }
internal sealed class LobbyBoundary { internal int Returns; internal void ReturnToLobby() { Returns++; } }
internal sealed class ConnectionBoundary { internal int Disconnects; internal void Disconnect() { Disconnects++; } }
internal sealed partial class PluginBoundary
{
    internal GameSession _activeSession = new GameSession();
    internal SpawnBoundary _spawnManager = new SpawnBoundary();
    internal WorldBoundary _world = new WorldBoundary();
    internal LobbyBoundary _lobby = new LobbyBoundary();
    internal ConnectionBoundary _connection = new ConnectionBoundary();
    internal bool LocalAircraftRepairPending, Campaign;
    internal int EndSorties;
    internal readonly List<string> Submissions = new List<string>();
    internal Action<string> OnSubmitted;
    internal UniAircraft Root => _spawnManager.LocalAircraft;
    internal bool Editing => _world.LocalLoadoutEditing?.Invoke() == true;
    private bool CanEndLocalSortie() => Campaign;
    private void RequestEndLocalSortie() { EndSorties++; }
    private void HandleLocalLoadoutRearmed(string loadout) { Submissions.Add(loadout); OnSubmitted?.Invoke(loadout); }
}
internal static class Boundary
{
    internal static readonly List<TaskCompletionSource<bool>> Frames = new List<TaskCompletionSource<bool>>();
    internal static readonly List<Task> Deferred = new List<Task>();
    internal static void NextFrame()
    {
        var frames = Frames.ToArray(); Frames.Clear();
        foreach (var frame in frames) frame.SetResult(true);
        foreach (var task in Deferred.ToArray()) Finish(task);
        Deferred.Clear();
    }
    internal static void Finish(Task task)
    {
        if (!task.IsCompleted && !((IAsyncResult)task).AsyncWaitHandle.WaitOne(2000))
            throw new Exception("Async boundary did not finish within 2 seconds");
        task.GetAwaiter().GetResult();
    }
}
internal static class NativeRearmEditingFixture
{
    private static int _passed, _failed;
    private static readonly MethodInfo Postfix = typeof(SortieEndPatch).GetMethod("RearmPostfix", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly MethodInfo Guard = typeof(SortieEndPatch).GetMethod("IsRearmOpenFor", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly List<Menu> OpenMenus = new List<Menu>();
    private sealed class Menu
    {
        internal readonly RearmRefuelDialog Dialog = new RearmRefuelDialog();
        internal readonly Task<RearmRefuelDialog.RearmResult> Wrapped;
        internal Menu(UniAircraft aircraft)
        {
            var args = new object[] { Dialog, aircraft, Dialog.RunLoadoutSelector(aircraft) };
            Postfix.Invoke(null, args);
            Wrapped = ((UniTask<RearmRefuelDialog.RearmResult>)args[2]).Inner;
            OpenMenus.Add(this);
        }
        internal RearmRefuelDialog.RearmResult Complete(string loadout = "Strike", RearmRefuelDialog.Action action = RearmRefuelDialog.Action.Resume)
        {
            Dialog.CleanupNativeListeners();
            Dialog.Completion.SetResult(new RearmRefuelDialog.RearmResult { Action = action, Loadout = loadout });
            Boundary.Finish(Wrapped);
            return Wrapped.GetAwaiter().GetResult();
        }
    }
    private static bool Editing(UniAircraft aircraft)
    {
        // Historical before-source has no guard. Explicit compatibility observer:
        // absence is false, and the guard tests fail; production is never patched.
        return Guard != null && (bool)Guard.Invoke(null, new object[] { aircraft });
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static PluginBoundary Setup()
    {
        foreach (var field in typeof(SortieEndPatch).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            if (!field.IsInitOnly && !field.IsLiteral) field.SetValue(null, field.FieldType.IsValueType ? Activator.CreateInstance(field.FieldType) : null);
        Log.Warnings.Clear();
        var plugin = new PluginBoundary();
        UniAircraft.Player = plugin.Root;
        plugin.WireProduction();
        return plugin;
    }
    private static void Run(string name, Action<PluginBoundary> test)
    {
        try { test(Setup()); _passed++; Console.WriteLine("PASS " + name); }
        catch (Exception error) { _failed++; Console.WriteLine("FAIL " + name + ": " + error.GetBaseException().Message); }
        finally
        {
            foreach (var menu in OpenMenus)
            {
                menu.Dialog.CleanupNativeListeners();
                menu.Dialog.Completion.TrySetCanceled();
                // Observe faults from the explicit native cancellation cleanup.
                if (menu.Wrapped.IsFaulted) { var ignored = menu.Wrapped.Exception; }
            }
            OpenMenus.Clear(); Boundary.NextFrame();
        }
    }
    private static void Stale(string name, Action<PluginBoundary> invalidate)
    {
        Run(name, plugin => {
            var menu = new Menu(plugin.Root); menu.Dialog.ClickSelect("Strike");
            invalidate(plugin);
            var result = menu.Complete();
            Check(plugin.Submissions.Count == 0, "obsolete menu submitted " + plugin.Submissions.Count + " rearm(s)");
            Check(result.Loadout == "Strike" && result.Action == RearmRefuelDialog.Action.Resume, "stale native result was altered");
        });
    }
    public static int Main()
    {
        Console.WriteLine("BOUNDARY native menu = explicit TaskCompletionSource; UniTask = Task builder bridge; no game/Unity runtime");
        Console.WriteLine("BOUNDARY historical absent guard API = false observation, no production method rewritten");
        Run("incomplete menu protects exact root through production wiring", p => {
            var m = new Menu(p.Root);
            Check(!m.Wrapped.IsCompleted && !m.Dialog.Completion.Task.IsCompleted, "native boundary was not suspended");
            Check(Editing(p.Root) && p.Editing, "exact root is not protected while native menu is incomplete");
            Check(!Editing(null) && !Editing(new UniAircraft()), "guard leaked to null or unrelated root");
            Check(p.Submissions.Count == 0, "submitted before completion");
        });
        Run("native selected loadout completes once after guard release", p => {
            var m = new Menu(p.Root); m.Dialog.ClickSelect("Strike");
            Check(p.Root.Stores.LastLoadoutName == "Strike" && !m.Wrapped.IsCompleted, "selection did not precede dialog completion");
            Check(p.Submissions.Count == 0, "submitted during menu edit");
            p.OnSubmitted = _ => Check(!p.Editing, "completion notified while edit guard remained active");
            var r = m.Complete();
            Check(p.Submissions.SequenceEqual(new[] { "Strike" }), "selected loadout did not submit exactly once");
            Check(p.Root.Stores.NativeLoadCalls == 1, "mod wrapper reloaded native loadout a second time");
            Check(r.Loadout == "Strike" && !p.Editing, "result or guard incorrect");
        });
        Run("many button clicks and duplicate completion never double rearm", p => {
            var m = new Menu(p.Root); m.Dialog.ClickRefuel(); m.Dialog.ClickSelect("Strike"); m.Dialog.ClickRefuel();
            Check(p.Submissions.Count == 0, "button clicks submitted early");
            m.Complete();
            Check(!m.Dialog.Completion.TrySetResult(new RearmRefuelDialog.RearmResult { Loadout = "Defense" }), "native completion accepted twice");
            Boundary.Finish(m.Wrapped);
            Check(p.Submissions.SequenceEqual(new[] { "Strike" }), "completion submitted more than once");
        });
        Run("plain resume with preseeded loadout does not rearm", p => {
            new Menu(p.Root).Complete("Air Superiority"); Check(p.Submissions.Count == 0 && !p.Editing, "plain resume became rearm");
        });
        Run("same loadout refuel click rearms once", p => {
            var m = new Menu(p.Root); m.Dialog.ClickRefuel(); m.Complete("Air Superiority");
            Check(p.Submissions.SequenceEqual(new[] { "Air Superiority" }), "same-loadout refuel was lost");
        });
        Run("same loadout selection click rearms once", p => {
            var m = new Menu(p.Root); m.Dialog.ClickSelect("Air Superiority"); m.Complete("Air Superiority");
            Check(p.Submissions.Count == 1, "same-loadout selection was lost");
        });
        Run("changed result without click still rearms once", p => {
            new Menu(p.Root).Complete("Defense"); Check(p.Submissions.SequenceEqual(new[] { "Defense" }), "loadout-difference fallback failed");
        });
        Run("empty result never submits", p => {
            var m = new Menu(p.Root); m.Dialog.ClickRefuel(); m.Complete(""); Check(p.Submissions.Count == 0 && !p.Editing, "empty rearm submitted");
        });
        Stale("disconnected session completion cannot submit", p => p._activeSession.StateMachine.CurrentState = GameState.Disconnected);
        Stale("returning to lobby completion cannot submit", p => p._activeSession.StateMachine.CurrentState = GameState.ReturningToLobby);
        Stale("changed session id completion cannot submit", p => p._activeSession.SessionId++);
        Stale("changed match completion cannot submit", p => p._activeSession.MatchId++);
        Stale("changed aircraft life completion cannot submit", p => p._activeSession.Player.LifeId++);
        Stale("dead aircraft completion cannot submit", p => p._activeSession.Player.IsAlive = false);
        Stale("awaiting respawn completion cannot submit", p => p._activeSession.Player.IsAwaitingRespawn = true);
        Stale("inactive world completion cannot submit", p => p._world.Active = false);
        Stale("replaced world instance completion cannot submit", p => p._world = new WorldBoundary());
        Stale("replaced spawner with same root completion cannot submit", p => p._spawnManager = new SpawnBoundary { LocalAircraft = p.Root });
        Stale("owner repair completion cannot submit", p => p.LocalAircraftRepairPending = true);
        Stale("replaced native root completion cannot submit", p => { p._spawnManager.LocalAircraft = new UniAircraft(); UniAircraft.Player = p.Root; });
        Stale("destroyed native root completion cannot submit", p => p.Root.Destroyed = true);
        Stale("replaced session object with same ids cannot submit", p => p._activeSession = new GameSession());
        Run("new epoch while editing preserves current native completion", p => {
            var m = new Menu(p.Root); m.Dialog.ClickSelect("Strike"); p._activeSession.Player.LoadoutEpoch++;
            Check(p.Editing, "accepted epoch change ended valid native edit"); m.Complete();
            Check(p.Submissions.SequenceEqual(new[] { "Strike" }), "epoch advance lost legitimate selection");
        });
        Run("host native edit completes exactly once", p => {
            p._activeSession.IsHost = true; var m = new Menu(p.Root); m.Dialog.ClickSelect("Strike");
            Check(p.Editing && p.Submissions.Count == 0, "host edit guard or completion timing wrong"); m.Complete();
            Check(p.Submissions.SequenceEqual(new[] { "Strike" }) && !p.Editing, "host completion duplicated or leaked guard");
        });
        Run("invalid scope releases passive edit query before completion", p => {
            var m = new Menu(p.Root); p._activeSession.MatchId++;
            Check(!p.Editing && !Editing(p.Root), "stale scope remains edit-protected");
            Check(!m.Wrapped.IsCompleted, "query completed native task");
        });
        Run("older same-root completion cannot clear current guard", p => {
            var old = new Menu(p.Root); old.Dialog.ClickSelect("Strike"); var current = new Menu(p.Root);
            old.Complete("Strike");
            Check(p.Editing, "older operation cleared newer same-root guard");
            Check(!current.Wrapped.IsCompleted, "older operation completed newer dialog");
        });
        Run("older same-root completion cannot submit", p => {
            var old = new Menu(p.Root); old.Dialog.ClickSelect("Strike"); var current = new Menu(p.Root);
            old.Complete("Strike"); Check(p.Submissions.Count == 0, "older operation submitted across newer dialog");
            current.Dialog.ClickSelect("Defense"); current.Complete("Defense");
            Check(p.Submissions.SequenceEqual(new[] { "Defense" }), "newer dialog did not submit alone");
        });
        Run("old match completion cannot clear new match same-root guard", p => {
            var old = new Menu(p.Root); old.Dialog.ClickSelect("Strike"); p._activeSession.MatchId++;
            var current = new Menu(p.Root); old.Complete();
            Check(p.Editing && !current.Wrapped.IsCompleted, "old match cleared new match edit guard");
            Check(p.Submissions.Count == 0, "old match submitted across new match menu");
            current.Dialog.ClickSelect("Defense"); current.Complete("Defense");
            Check(p.Submissions.SequenceEqual(new[] { "Defense" }), "new match selection missing or duplicated");
        });
        Run("disposed old session cannot notify newly wired session", p => {
            var old = new Menu(p.Root); old.Dialog.ClickSelect("Strike"); p.DisposeProductionWiring();
            var capture = typeof(SortieEndPatch).GetField("CaptureRearmContinuation", BindingFlags.Static | BindingFlags.Public);
            Check(capture == null || capture.GetValue(null) == null, "production disposal retained capture callback");
            p._activeSession = new GameSession(); p._world = new WorldBoundary(); p.WireProduction();
            var current = new Menu(p.Root); old.Complete();
            Check(p.Editing && p.Submissions.Count == 0, "disposed dialog cleared guard or notified new session");
            current.Dialog.ClickSelect("Defense"); current.Complete("Defense");
            Check(p.Submissions.SequenceEqual(new[] { "Defense" }), "new session did not submit alone");
        });
        Run("older different-root completion preserves current guard and request", p => {
            var old = new Menu(p.Root); old.Dialog.ClickSelect("Strike");
            p._spawnManager.LocalAircraft = new UniAircraft(); UniAircraft.Player = p.Root;
            var current = new Menu(p.Root); old.Complete();
            Check(p.Editing, "old root cleared new root guard");
            Check(p.Submissions.Count == 0, "old root submitted into new root");
            current.Dialog.ClickSelect("Defense"); current.Complete("Defense");
            Check(p.Submissions.SequenceEqual(new[] { "Defense" }), "replacement root did not submit alone");
        });
        Run("newer completion followed by older completion submits only newer", p => {
            var old = new Menu(p.Root); old.Dialog.ClickSelect("Strike"); var current = new Menu(p.Root);
            current.Dialog.ClickSelect("Defense"); current.Complete("Defense"); old.Complete();
            Check(p.Submissions.SequenceEqual(new[] { "Defense" }), "obsolete completion caused second rearm");
        });
        Run("older native exception cannot clear current same-root guard", p => {
            var old = new Menu(p.Root); var current = new Menu(p.Root);
            old.Dialog.Completion.SetException(new InvalidOperationException("native failure"));
            try { Boundary.Finish(old.Wrapped); } catch (InvalidOperationException) { }
            Check(p.Editing && !current.Wrapped.IsCompleted, "old fault cleared current guard");
            Check(p.Submissions.Count == 0, "fault submitted rearm");
        });
        Run("native exception propagates and finally releases guard", p => {
            var m = new Menu(p.Root); var expected = new InvalidOperationException("native failure");
            m.Dialog.Completion.SetException(expected); Exception observed = null;
            try { Boundary.Finish(m.Wrapped); } catch (Exception ex) { observed = ex; }
            Check(ReferenceEquals(observed, expected), "native exception changed or vanished");
            Check(!p.Editing && !Editing(p.Root) && p.Submissions.Count == 0, "fault leaked guard or submitted");
        });
        Run("native cancellation releases guard without notification", p => {
            var m = new Menu(p.Root); m.Dialog.Completion.SetCanceled(); bool cancelled = false;
            try { Boundary.Finish(m.Wrapped); } catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && !p.Editing && p.Submissions.Count == 0, "cancel leaked guard or submitted");
        });
        Run("subscriber exception is contained without second rearm", p => {
            var m = new Menu(p.Root); p.OnSubmitted = _ => throw new InvalidOperationException("subscriber failure");
            var result = m.Complete();
            Check(result.Loadout == "Strike" && p.Submissions.Count == 1 && !p.Editing, "subscriber failure escaped or duplicated");
            Check(Log.Warnings.Any(x => x.Contains("subscriber failure")), "subscriber exception not diagnosed");
        });
        Run("reentrant completion subscriber opens next guard safely", p => {
            var old = new Menu(p.Root); Menu current = null;
            p.OnSubmitted = _ => { if (current == null) current = new Menu(p.Root); };
            old.Complete();
            Check(p.Editing && current != null && !current.Wrapped.IsCompleted, "completion erased reentrant guard");
            current.Complete("Air Superiority"); Check(p.Submissions.Count == 1, "plain second menu duplicated rearm");
        });
        Run("end sortie never rearms and defers campaign end one frame", p => {
            p.Campaign = true; var m = new Menu(p.Root); m.Dialog.ClickSelect("Strike");
            var result = m.Complete("Strike", RearmRefuelDialog.Action.EndSortie);
            Check(p.Submissions.Count == 0 && !p.Editing && p.EndSorties == 0, "end sortie rearmed or ran before frame");
            Check(result.Action == RearmRefuelDialog.Action.Resume, "current end sortie not normalized");
            Boundary.NextFrame(); Check(p.EndSorties == 1, "deferred end sortie missing or duplicated");
        });
        Run("stale end-sortie result causes no multiplayer side effects", p => {
            p.Campaign = true; var m = new Menu(p.Root); p._activeSession.MatchId++;
            var result = m.Complete("Strike", RearmRefuelDialog.Action.EndSortie); Boundary.NextFrame();
            Check(p.Submissions.Count == 0 && p.EndSorties == 0 && p._lobby.Returns == 0, "stale menu ended current sortie/session");
            Check(result.Action == RearmRefuelDialog.Action.EndSortie, "stale native result was rewritten");
        });
        Run("scope change during deferred end-sortie frame cannot end new sortie", p => {
            p.Campaign = true; var m = new Menu(p.Root);
            m.Complete("Air Superiority", RearmRefuelDialog.Action.EndSortie);
            p._activeSession.MatchId++; Boundary.NextFrame();
            Check(p.EndSorties == 0 && p.Submissions.Count == 0, "deferred old end-sortie acted after scope changed");
        });
        Run("non-multiplayer postfix leaves native task untouched", p => {
            p._activeSession.StateMachine.CurrentState = GameState.Disconnected; var m = new Menu(p.Root);
            Check(ReferenceEquals(m.Wrapped, m.Dialog.Completion.Task) && !p.Editing, "offline native menu was intercepted");
            m.Complete(); Check(p.Submissions.Count == 0, "offline menu submitted multiplayer rearm");
        });
        Console.WriteLine("TOTAL passed=" + _passed + " failed=" + _failed);
        return _failed == 0 ? 0 : 1;
    }
}
#endif
