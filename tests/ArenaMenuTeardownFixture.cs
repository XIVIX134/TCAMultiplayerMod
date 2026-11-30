#if ARENA_MENU_TEARDOWN_FIXTURE
// Standalone only. ArenaMenuTeardownFixture.ps1 compiles exact extracted production
// members and native Show beside these explicit, inert Unity/Harmony boundaries.
// No native assembly is loaded or executed by this process.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Falcon.Game2.Arena2.UI;
using TCAMultiplayer.UI;

namespace UnityEngine
{
    public class Object
    {
        internal bool Destroyed;
        public static bool operator ==(Object left, Object right)
        {
            if (ReferenceEquals(left, null)) return ReferenceEquals(right, null) || right.Destroyed;
            if (ReferenceEquals(right, null)) return left.Destroyed;
            return ReferenceEquals(left, right);
        }
        public static bool operator !=(Object left, Object right) => !(left == right);
        public static implicit operator bool(Object value) => value != null;
        public override bool Equals(object other) => other is Object value ? this == value : ReferenceEquals(other, null) && Destroyed;
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }
    public class Component : Object
    {
        internal GameObject Owner;
        internal int GameObjectReads;
        internal Exception GetterFailure;
        public GameObject gameObject
        {
            get
            {
                GameObjectReads++;
                // An explicit fixture boundary, not the native implementation.
                // The observed native teardown failed at Canvas.gameObject.
                if (Destroyed) throw new NullReferenceException("Fixture: destroyed Component.gameObject");
                if (GetterFailure != null) throw GetterFailure;
                return Owner;
            }
        }
    }
    public class Behaviour : Component { }
    public class MonoBehaviour : Behaviour { }
    public sealed class Canvas : Behaviour { }
    public sealed class GameObject : Object
    {
        internal bool Active = true;
        internal int SetActiveCalls;
        internal int CompletedSetActiveCalls;
        internal bool? LastRequestedActive;
        internal Exception SetActiveFailure;
        public void SetActive(bool value)
        {
            SetActiveCalls++;
            LastRequestedActive = value;
            if (Destroyed) throw new MissingReferenceException("Fixture: destroyed GameObject.SetActive");
            if (SetActiveFailure != null) throw SetActiveFailure;
            Active = value;
            CompletedSetActiveCalls++;
        }
    }
    public sealed class MissingReferenceException : Exception
    {
        public MissingReferenceException(string message) : base(message) { }
    }
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeField : Attribute { }
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class HeaderAttribute : Attribute
    {
        public HeaderAttribute(string value) { }
    }
}

namespace HarmonyLib
{
    public static class AccessTools
    {
        // Real CLR FieldInfo/GetValue are used. Only Harmony's lookup endpoint is
        // replaced; the production cached-field declaration is extracted exactly.
        public static FieldInfo Field(Type type, string name)
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "after-missing-metadata") >= 0)
                return null;
            return type.GetField(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        }
    }
}

internal sealed class ArenaBoundary
{
    internal ArenaMenuUI MenuUI;
}

internal static class ArenaMenuTeardownFixture
{
    private sealed class State
    {
        internal readonly UnityEngine.GameObject Target = new UnityEngine.GameObject();
        internal readonly UnityEngine.Canvas Canvas;
        internal readonly ArenaMenuUI Menu;
        internal readonly UnityEngine.GameObject UnrelatedTarget = new UnityEngine.GameObject();
        internal readonly UnityEngine.Canvas UnrelatedCanvas;
        internal readonly ArenaMenuUI UnrelatedMenu;
        internal State()
        {
            Canvas = new UnityEngine.Canvas { Owner = Target };
            Menu = NewMenu(Canvas);
            UnrelatedCanvas = new UnityEngine.Canvas { Owner = UnrelatedTarget };
            UnrelatedMenu = NewMenu(UnrelatedCanvas);
        }
    }

    private static readonly FieldInfo NativeCanvas = typeof(ArenaMenuUI).GetField("Canvas", BindingFlags.Instance | BindingFlags.NonPublic);
    private static Action<ArenaMenuUI> _hide;
    private static string _mode;
    private static int _passed, _failed, _assertions;
    private static List<string> _errors;

    private static ArenaMenuUI NewMenu(UnityEngine.Canvas canvas)
    {
        var menu = new ArenaMenuUI();
        NativeCanvas.SetValue(menu, canvas);
        return menu;
    }
    private static Exception Invoke(ArenaMenuUI menu)
    {
        try { _hide(menu); return null; }
        catch (Exception error) { return error; }
    }
    private static void Check(bool condition, string message)
    {
        _assertions++;
        if (!condition) _errors.Add(message);
    }
    private static void Untouched(State state)
    {
        Check(state.UnrelatedCanvas.GameObjectReads == 0, "unrelated canvas dereferenced");
        Check(state.UnrelatedTarget.SetActiveCalls == 0 && state.UnrelatedTarget.Active, "unrelated GameObject changed");
        Check(ReferenceEquals(NativeCanvas.GetValue(state.UnrelatedMenu), state.UnrelatedCanvas), "unrelated menu field changed");
    }
    private static void Skipped(State state, ArenaMenuUI menu)
    {
        var error = Invoke(menu);
        Observe(state, error);
        Check(error == null, "skip threw " + ErrorName(error));
        Check(state.Canvas.GameObjectReads == 0, "skip entered native Show's Canvas getter");
        Check(state.Target.SetActiveCalls == 0 && state.Target.Active, "skip activated/deactivated target");
    }
    private static string ErrorName(Exception error) => error == null ? "none" : error.GetType().FullName + ": " + error.Message;
    private static void Observe(State state, Exception error)
    {
        Console.WriteLine("OBS error=" + ErrorName(error) + " canvasReads=" + state.Canvas.GameObjectReads +
            " setActiveCalls=" + state.Target.SetActiveCalls + " completed=" + state.Target.CompletedSetActiveCalls +
            " active=" + state.Target.Active + " lastRequested=" + state.Target.LastRequestedActive);
    }
    private static void Healthy(State state)
    {
        var error = Invoke(state.Menu);
        Observe(state, error);
        Check(error == null, "healthy hide threw " + ErrorName(error));
        // The unchanged Show body has exactly one getter and one SetActive. These
        // observations establish one completed Show(false) without instrumenting it.
        Check(state.Canvas.GameObjectReads == 1, "expected exactly one native Show body entry");
        Check(state.Target.SetActiveCalls == 1 && state.Target.CompletedSetActiveCalls == 1, "expected exactly one completed SetActive");
        Check(state.Target.LastRequestedActive == false && !state.Target.Active, "Show(false) did not hide target");
    }
    private static void Run(string name, Action<State> test)
    {
        _errors = new List<string>();
        var state = new State();
        Console.WriteLine("CASE " + name);
        try { test(state); }
        catch (Exception error) { _errors.Add("fixture exception " + error); }
        Untouched(state);
        if (_errors.Count == 0) { _passed++; Console.WriteLine("PASS " + name); }
        else { _failed++; Console.WriteLine("FAIL " + name + " | " + string.Join("; ", _errors)); }
    }
    private static void MissingMetadataCases()
    {
        Run("missing-metadata-clr-null-menu-skips", s => Skipped(s, null));
        Run("missing-metadata-destroyed-menu-skips", s => { s.Menu.Destroyed = true; Skipped(s, s.Menu); });
        Run("missing-metadata-live-menu-throws", s => {
            var error = Invoke(s.Menu); Observe(s, error);
            Check(error is MissingFieldException, "missing metadata was swallowed or changed: " + ErrorName(error));
            Check(error != null && error.Message.Contains("Canvas"), "missing field diagnostic omitted Canvas");
            Check(s.Canvas.GameObjectReads == 0 && s.Target.SetActiveCalls == 0 && s.Target.Active, "missing metadata entered native Show");
        });
        Run("missing-metadata-null-canvas-still-throws", s => {
            NativeCanvas.SetValue(s.Menu, null);
            var error = Invoke(s.Menu); Observe(s, error);
            Check(error is MissingFieldException, "missing metadata falsely treated as missing Canvas: " + ErrorName(error));
            Check(s.Canvas.GameObjectReads == 0 && s.Target.SetActiveCalls == 0 && s.Target.Active, "missing metadata changed target");
        });
    }
    private static void CommonCases()
    {
        Run("fixture-clr-versus-unity-null-boundaries", s => {
            foreach (var value in new UnityEngine.Object[] { s.Menu, s.Canvas, s.Target })
            {
                Check(!ReferenceEquals(value, null) && value != null && null != value && value, "live boundary incorrectly null");
                value.Destroyed = true;
                Check(!ReferenceEquals(value, null) && value == null && null == value && !value, "destroyed boundary is not CLR-live/Unity-null");
                value.Destroyed = false;
            }
            UnityEngine.Object absent = null;
            Check(ReferenceEquals(absent, null) && absent == null && !absent, "CLR null boundary incorrect");
        });
        Run("healthy-visible-hides-once", Healthy);
        Run("healthy-already-hidden-calls-once", s => { s.Target.Active = false; Healthy(s); });
        Run("clr-null-menu-skips", s => Skipped(s, null));
        Run("destroyed-menu-live-canvas-skips", s => { s.Menu.Destroyed = true; Skipped(s, s.Menu); });
        Run("live-menu-clr-null-canvas-skips", s => { NativeCanvas.SetValue(s.Menu, null); Skipped(s, s.Menu); });
        Run("live-menu-destroyed-canvas-skips", s => { s.Canvas.Destroyed = true; Skipped(s, s.Menu); });
        Run("destroyed-menu-destroyed-canvas-skips", s => { s.Menu.Destroyed = true; s.Canvas.Destroyed = true; Skipped(s, s.Menu); });
        // Independent component/owner liveness and injected failures below are
        // synthetic error contracts, not claims about reachable Unity lifetimes.
        Run("live-canvas-clr-null-gameobject-error-propagates", s => {
            s.Canvas.Owner = null;
            var error = Invoke(s.Menu); Observe(s, error);
            Check(error is NullReferenceException, "null owner error swallowed/changed: " + ErrorName(error));
            Check(s.Canvas.GameObjectReads == 1 && s.Target.SetActiveCalls == 0 && s.Target.Active, "null owner access counts changed");
        });
        Run("live-canvas-destroyed-gameobject-error-propagates", s => {
            s.Target.Destroyed = true;
            var error = Invoke(s.Menu); Observe(s, error);
            Check(error is UnityEngine.MissingReferenceException, "destroyed owner error swallowed/changed: " + ErrorName(error));
            Check(s.Canvas.GameObjectReads == 1 && s.Target.SetActiveCalls == 1 && s.Target.CompletedSetActiveCalls == 0, "destroyed owner access counts changed");
            Check(s.Target.Active, "failed SetActive changed state");
        });
        Run("native-gameobject-getter-error-propagates-unchanged", s => {
            var expected = new InvalidOperationException("native getter sentinel"); s.Canvas.GetterFailure = expected;
            var error = Invoke(s.Menu); Observe(s, error);
            Check(ReferenceEquals(error, expected), "getter exception identity changed: " + ErrorName(error));
            Check(s.Canvas.GameObjectReads == 1 && s.Target.SetActiveCalls == 0 && s.Target.Active, "getter fault changed state/counts");
        });
        Run("native-setactive-error-propagates-unchanged", s => {
            var expected = new InvalidOperationException("native SetActive sentinel"); s.Target.SetActiveFailure = expected;
            var error = Invoke(s.Menu); Observe(s, error);
            Check(ReferenceEquals(error, expected), "SetActive exception identity changed: " + ErrorName(error));
            Check(s.Canvas.GameObjectReads == 1 && s.Target.SetActiveCalls == 1 && s.Target.CompletedSetActiveCalls == 0, "SetActive fault changed counts");
            Check(s.Target.LastRequestedActive == false && s.Target.Active, "SetActive fault changed state/argument");
        });
        Run("only-requested-menu-canvas-hidden", s => {
            Healthy(s);
            Check(ReferenceEquals(NativeCanvas.GetValue(s.Menu), s.Canvas), "requested Canvas field was replaced");
        });
        Run("current-canvas-read-after-field-replacement", s => {
            var replacementTarget = new UnityEngine.GameObject();
            var replacementCanvas = new UnityEngine.Canvas { Owner = replacementTarget };
            NativeCanvas.SetValue(s.Menu, replacementCanvas);
            var error = Invoke(s.Menu); Observe(s, error);
            Check(error == null, "replacement hide threw " + ErrorName(error));
            Check(replacementCanvas.GameObjectReads == 1 && replacementTarget.SetActiveCalls == 1 && !replacementTarget.Active, "current Canvas not hidden once");
            Check(s.Canvas.GameObjectReads == 0 && s.Target.SetActiveCalls == 0 && s.Target.Active, "old Canvas reused");
        });
        Run("canvas-destruction-between-teardowns-skips-second", s => {
            Healthy(s); s.Canvas.Destroyed = true;
            var error = Invoke(s.Menu); Observe(s, error);
            Check(error == null, "second teardown threw " + ErrorName(error));
            Check(s.Canvas.GameObjectReads == 1 && s.Target.SetActiveCalls == 1 && !s.Target.Active, "second teardown touched destroyed Canvas");
        });
    }
    public static int Main(string[] args)
    {
        if (args.Length != 1) throw new ArgumentException("Expected fixture mode.");
        _mode = args[0];
        switch (_mode)
        {
            case "before-direct-native": _hide = menu => menu.Show(false); break;
            case "before-historical-guard": _hide = HistoricalCallSite.Hide; break;
            case "after-current-helper":
            case "after-missing-metadata": _hide = MapMenuUI.HideForTeardown; break;
            default: throw new ArgumentException("Unknown mode: " + _mode);
        }
        Console.WriteLine("MODE " + _mode);
        if (_mode == "after-missing-metadata") MissingMetadataCases(); else CommonCases();
        Console.WriteLine("TOTAL mode=" + _mode + " passed=" + _passed + " failed=" + _failed + " assertions=" + _assertions);
        return _failed == 0 ? 0 : 1;
    }
}
#endif
