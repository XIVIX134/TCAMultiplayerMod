// Standalone only: NavigationAutonomyFixture.ps1 extracts the two unchanged
// production methods into a separate compilation unit. These are instrumented
// native boundaries, not another implementation of DisableVehicleAutonomy.
#if NAVIGATION_AUTONOMY_FIXTURE
using System;
using System.Collections.Generic;
using System.Linq;
using Falcon.Vehicles;
using TCAMultiplayer.Game;
using UnityEngine;
using UnityEngine.AI;

internal static class NativeBoundary
{
    internal const string InvalidStopMessage = "\"Stop\" can only be called on an active agent that has been placed on a NavMesh.";
    internal static readonly List<string> Events = new List<string>();
    internal static readonly List<string> Errors = new List<string>();
    internal static readonly List<NavMeshAgent> Agents = new List<NavMeshAgent>();
    internal static void Reset()
    {
        Events.Clear(); Errors.Clear(); Agents.Clear();
        TCAMultiplayer.Core.Log.Warnings.Clear();
    }
}

namespace UnityEngine
{
    // CLR-null only here. Destroyed Unity-object semantics and scene execution
    // are outside this navigation fixture (the menu fixture covers fake-null).
    public class Component { }
    public class Behaviour : Component
    {
        internal bool EnabledState = true;
        internal bool HierarchyActive = true;
        internal string Id = "component";
        internal int EnableWrites, ActivityReads;
        internal bool ThrowOnDisable, ThrowActivityQuery;
        public bool enabled
        {
            get { return EnabledState; }
            set
            {
                EnableWrites++;
                NativeBoundary.Events.Add(Id + ":enabled=" + value);
                if (!value && ThrowOnDisable) throw new InvalidOperationException("disable failure");
                EnabledState = value;
            }
        }
        public bool isActiveAndEnabled
        {
            get
            {
                ActivityReads++;
                if (ThrowActivityQuery) throw new InvalidOperationException("activity query failure");
                return EnabledState && HierarchyActive;
            }
        }
    }
}

namespace UnityEngine.AI
{
    // Native 5DA3 build metadata: sealed Behaviour subclass; all five members
    // are public instance Boolean properties. The mesh/activity getters are
    // read-only. The Stop setter records diagnostics independently of throwing.
    public sealed class NavMeshAgent : Behaviour
    {
        internal bool Placed;
        internal bool PositionState = true, RotationState = true, StoppedState;
        internal int PositionWrites, RotationWrites, MeshReads, StopAttempts, AcceptedStops, RejectedStops;
        internal bool ThrowMeshQuery, ThrowPositionWrite, ThrowRotationWrite, ThrowValidStop;
        internal bool ThrowRejectedStop;
        internal NavMeshAgent(string id, bool enabled = true, bool hierarchyActive = true, bool placed = true)
        {
            Id = id; EnabledState = enabled; HierarchyActive = hierarchyActive; Placed = placed;
            NativeBoundary.Agents.Add(this);
        }
        public bool updatePosition
        {
            get { return PositionState; }
            set
            {
                PositionWrites++; NativeBoundary.Events.Add(Id + ":updatePosition=" + value);
                if (ThrowPositionWrite) throw new InvalidOperationException("position setter failure");
                PositionState = value;
            }
        }
        public bool updateRotation
        {
            get { return RotationState; }
            set
            {
                RotationWrites++; NativeBoundary.Events.Add(Id + ":updateRotation=" + value);
                if (ThrowRotationWrite) throw new InvalidOperationException("rotation setter failure");
                RotationState = value;
            }
        }
        public bool isOnNavMesh
        {
            get
            {
                MeshReads++; NativeBoundary.Events.Add(Id + ":isOnNavMesh");
                if (ThrowMeshQuery) throw new InvalidOperationException("mesh query failure");
                return Placed;
            }
        }
        public bool isStopped
        {
            get { return StoppedState; }
            set
            {
                StopAttempts++; NativeBoundary.Events.Add(Id + ":isStopped=" + value);
                // Independent native contract: use raw engine state, never the
                // production guard's public getters. Log-and-return is the
                // default; the throwing variant also retains the diagnostic.
                if (!EnabledState || !HierarchyActive || !Placed)
                {
                    RejectedStops++;
                    NativeBoundary.Errors.Add(NativeBoundary.InvalidStopMessage);
                    if (ThrowRejectedStop) throw new InvalidOperationException(NativeBoundary.InvalidStopMessage);
                    return;
                }
                if (ThrowValidStop) throw new InvalidOperationException("valid stop setter failure");
                AcceptedStops++; StoppedState = value;
            }
        }
        internal string Observe()
        {
            return Id + ": enabled=" + EnabledState + " activeHierarchy=" + HierarchyActive + " placed=" + Placed
                + " position=" + PositionState + " rotation=" + RotationState + " stopped=" + StoppedState
                + " stopAttempts=" + StopAttempts + " accepted=" + AcceptedStops + " rejected=" + RejectedStops
                + " meshReads=" + MeshReads + " activityReads=" + ActivityReads + " disableWrites=" + EnableWrites;
        }
    }
}

namespace Falcon.Vehicles
{
    public sealed class JVehicle2 : Behaviour
    {
        private readonly Component[] _components;
        internal readonly List<bool> IncludeInactive = new List<bool>();
        internal bool ThrowEnumeration;
        internal JVehicle2(params Component[] components) { _components = components; }
        public T[] GetComponentsInChildren<T>(bool includeInactive) where T : Component
        {
            IncludeInactive.Add(includeInactive);
            if (ThrowEnumeration) throw new InvalidOperationException("enumeration failure");
            return _components.Where(c => c == null || c is T)
                .Where(c => includeInactive || !(c is Behaviour b) || b.HierarchyActive)
                .Select(c => (T)c).ToArray();
        }
    }
}

namespace Unrelated
{
    // Same short name and writable members, different full name. Its component
    // and properties must not be changed just because it resembles an agent.
    public sealed class NavMeshAgent : Behaviour
    {
        internal int PropertyWrites;
        public bool updatePosition { set { PropertyWrites++; } }
        public bool updateRotation { set { PropertyWrites++; } }
        public bool isStopped { set { PropertyWrites++; } }
    }
}

namespace TCAMultiplayer.Core
{
    internal static class Log
    {
        internal static readonly List<string> Warnings = new List<string>();
        public static void Warning(string tag, string message) { Warnings.Add(tag + "|" + message); }
    }
}

namespace TCAMultiplayer.Game
{
    public sealed partial class CampaignEntityStateManager
    {
        internal static void Run(JVehicle2 vehicle) { DisableVehicleAutonomy(vehicle); }
        internal static void SetMember(object target, string property, object value) { TrySetMember(target, property, value); }
    }
}

internal static class NavigationAutonomyFixture
{
    private static int _passed, _failed, _assertions, _failedAssertions;
    private static List<string> _failures;
    private static void Equal<T>(T expected, T actual, string reason)
    {
        _assertions++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            _failedAssertions++;
            _failures.Add(reason + ": expected=" + expected + " actual=" + actual);
        }
    }
    private static void Detached(NavMeshAgent agent)
    {
        Equal(false, agent.EnabledState, agent.Id + " disabled");
        Equal(false, agent.PositionState, agent.Id + " position detached");
        Equal(false, agent.RotationState, agent.Id + " rotation detached");
    }
    private static void Quiet()
    {
        Equal(0, NativeBoundary.Errors.Count, "native error count");
        Equal(0, TCAMultiplayer.Core.Log.Warnings.Count, "managed warning count");
    }
    private static void Warning(string message)
    {
        Equal(1, TCAMultiplayer.Core.Log.Warnings.Count, "one outer warning");
        Equal("CAMPAIGN-ENTITY|Failed to disable campaign vehicle autonomy: " + message,
            TCAMultiplayer.Core.Log.Warnings.FirstOrDefault(), "original outer warning message");
    }
    private static void Case(string name, Action body)
    {
        NativeBoundary.Reset(); _failures = new List<string>();
        int assertionsBefore = _assertions;
        try { body(); }
        catch (Exception ex) { _failures.Add("unexpected escaped exception: " + ex); }
        if (_failures.Count == 0) _passed++; else _failed++;
        Console.WriteLine((_failures.Count == 0 ? "PASS " : "FAIL ") + name + " assertions=" + (_assertions - assertionsBefore));
        foreach (var failure in _failures) Console.WriteLine("  ASSERT " + failure);
        foreach (var agent in NativeBoundary.Agents) Console.WriteLine("  STATE " + agent.Observe());
        foreach (var error in NativeBoundary.Errors) Console.WriteLine("  NATIVE_ERROR " + error);
        foreach (var warning in TCAMultiplayer.Core.Log.Warnings) Console.WriteLine("  WARNING " + warning);
        Console.WriteLine("  EVENTS " + string.Join(" -> ", NativeBoundary.Events));
    }
    private static void UnsafeAgent(string name, bool enabled, bool hierarchyActive, bool placed)
    {
        Case(name, () =>
        {
            var agent = new NavMeshAgent(name, enabled, hierarchyActive, placed);
            var vehicle = new JVehicle2(agent);
            CampaignEntityStateManager.Run(vehicle);
            Detached(agent);
            Equal(0, agent.StopAttempts, "unsafe agent never reaches native Stop");
            Equal(0, agent.RejectedStops, "no rejected native Stop");
            Equal(true, vehicle.IncludeInactive.Single(), "enumeration includes inactive hierarchy");
            Quiet();
        });
    }
    public static int Main()
    {
        Case("boundary_rejects_invalid_stop_even_without_managed_exception", () =>
        {
            var agent = new NavMeshAgent("disabled", enabled: false);
            agent.isStopped = true;
            Equal(1, agent.StopAttempts, "boundary setter reached");
            Equal(1, agent.RejectedStops, "boundary rejects native stop");
            Equal(false, agent.StoppedState, "rejected stop does not mutate engine state");
            Equal(NativeBoundary.InvalidStopMessage, NativeBoundary.Errors.Single(), "engine diagnostic retained");
        });
        Case("try_set_member_cannot_erase_native_error_when_exception_swallowed", () =>
        {
            var agent = new NavMeshAgent("disabled", enabled: false) { ThrowRejectedStop = true };
            CampaignEntityStateManager.SetMember(agent, "isStopped", true);
            Equal(1, agent.RejectedStops, "real reflected setter reached");
            Equal(NativeBoundary.InvalidStopMessage, NativeBoundary.Errors.Single(), "native log survives reflection catch");
            Equal(0, TCAMultiplayer.Core.Log.Warnings.Count, "original helper remains silent");
        });
        Case("initial_active_placed_agent_stops_once_before_disabling", () =>
        {
            var agent = new NavMeshAgent("healthy");
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Detached(agent);
            Equal(1, agent.StopAttempts, "one native stop attempt");
            Equal(1, agent.AcceptedStops, "native stop accepted");
            Equal(true, agent.StoppedState, "native stopped state set");
            Equal(1, agent.PositionWrites, "one position write");
            Equal(1, agent.RotationWrites, "one rotation write");
            Equal(1, agent.EnableWrites, "one disable write");
            Equal(true, NativeBoundary.Events.IndexOf("healthy:isStopped=True") < NativeBoundary.Events.IndexOf("healthy:enabled=False"), "stop precedes disable");
            Quiet();
        });
        Case("repeated_repair_does_not_repeat_native_stop_on_disabled_agent", () =>
        {
            var agent = new NavMeshAgent("repeat");
            var vehicle = new JVehicle2(agent);
            for (int i = 0; i < 9; i++) CampaignEntityStateManager.Run(vehicle);
            Detached(agent);
            Equal(1, agent.StopAttempts, "only first of nine repairs calls Stop");
            Equal(1, agent.AcceptedStops, "one accepted Stop");
            Equal(0, agent.RejectedStops, "no rejected repeat calls");
            Equal(9, agent.PositionWrites, "each repair detaches position");
            Equal(9, agent.RotationWrites, "each repair detaches rotation");
            Equal(9, agent.EnableWrites, "each repair disables native agent");
            Quiet();
        });
        UnsafeAgent("already_disabled_agent", false, true, true);
        UnsafeAgent("enabled_agent_off_navmesh", true, true, false);
        UnsafeAgent("enabled_agent_in_inactive_hierarchy", true, false, true);
        UnsafeAgent("disabled_inactive_offmesh_agent", false, false, false);
        Case("throwing_invalid_stop_is_prevented_on_repeat", () =>
        {
            var agent = new NavMeshAgent("throw-repeat") { ThrowRejectedStop = true };
            var vehicle = new JVehicle2(agent);
            CampaignEntityStateManager.Run(vehicle); CampaignEntityStateManager.Run(vehicle);
            Detached(agent);
            Equal(1, agent.StopAttempts, "no hidden invalid second call");
            Equal(0, agent.RejectedStops, "catch must not hide rejected Stop");
            Quiet();
        });
        Case("mixed_hierarchy_disables_every_agent_and_ignores_other_components", () =>
        {
            var live = new NavMeshAgent("live");
            var disabled = new NavMeshAgent("disabled", enabled: false);
            var inactive = new NavMeshAgent("inactive", hierarchyActive: false);
            var unplaced = new NavMeshAgent("unplaced", placed: false);
            var other = new Unrelated.NavMeshAgent();
            CampaignEntityStateManager.Run(new JVehicle2(null, live, other, disabled, new Component(), inactive, unplaced));
            foreach (var agent in new[] { live, disabled, inactive, unplaced }) Detached(agent);
            Equal(1, live.AcceptedStops, "active placed agent stops");
            Equal(0, disabled.StopAttempts + inactive.StopAttempts + unplaced.StopAttempts, "unsafe agents never stop");
            Equal(true, other.EnabledState, "unrelated component remains enabled");
            Equal(0, other.EnableWrites + other.PropertyWrites, "same short type name is untouched");
            Quiet();
        });
        Case("mesh_query_failure_still_disables_and_preserves_outer_warning", () =>
        {
            var agent = new NavMeshAgent("query-failure") { ThrowMeshQuery = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Detached(agent);
            Equal(1, agent.MeshReads, "query actually attempted");
            Equal(0, agent.StopAttempts, "no Stop after failed placement query");
            Equal(0, NativeBoundary.Errors.Count, "no invalid native Stop diagnostic");
            Warning(new System.Reflection.TargetInvocationException(new InvalidOperationException("mesh query failure")).Message);
        });
        Case("activity_query_failure_still_disables_and_preserves_outer_warning", () =>
        {
            var agent = new NavMeshAgent("activity-failure") { ThrowActivityQuery = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Detached(agent);
            Equal(0, agent.StopAttempts, "no Stop after failed activity query");
            Equal(0, agent.MeshReads, "no mesh query after failed activity query");
            Warning("activity query failure");
        });
        Case("disabled_agent_does_not_query_native_mesh", () =>
        {
            var agent = new NavMeshAgent("disabled-query", enabled: false) { ThrowMeshQuery = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Detached(agent); Equal(0, agent.MeshReads, "disabled mesh query not reached");
            Equal(0, agent.StopAttempts, "disabled Stop not reached"); Quiet();
        });
        Case("inactive_hierarchy_does_not_query_native_mesh", () =>
        {
            var agent = new NavMeshAgent("inactive-query", hierarchyActive: false) { ThrowMeshQuery = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Detached(agent); Equal(0, agent.MeshReads, "inactive mesh query not reached");
            Equal(0, agent.StopAttempts, "inactive Stop not reached"); Quiet();
        });
        Case("position_setter_exception_is_swallowed_and_other_shutdown_steps_continue", () =>
        {
            var agent = new NavMeshAgent("position-failure") { ThrowPositionWrite = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Equal(1, agent.PositionWrites, "failing reflected setter reached");
            Equal(true, agent.PositionState, "failed position write not claimed successful");
            Equal(false, agent.RotationState, "rotation still detached");
            Equal(false, agent.EnabledState, "agent still disabled");
            Equal(1, agent.AcceptedStops, "valid native stop still occurs"); Quiet();
        });
        Case("rotation_setter_exception_is_swallowed_and_other_shutdown_steps_continue", () =>
        {
            var agent = new NavMeshAgent("rotation-failure") { ThrowRotationWrite = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Equal(1, agent.RotationWrites, "failing reflected setter reached");
            Equal(true, agent.RotationState, "failed rotation write not claimed successful");
            Equal(false, agent.PositionState, "position detached");
            Equal(false, agent.EnabledState, "agent still disabled");
            Equal(1, agent.AcceptedStops, "valid native stop still occurs"); Quiet();
        });
        Case("valid_stop_setter_exception_remains_swallowed_and_agent_is_disabled", () =>
        {
            var agent = new NavMeshAgent("valid-stop-failure") { ThrowValidStop = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Detached(agent); Equal(1, agent.StopAttempts, "real setter failure injected");
            Equal(0, agent.AcceptedStops, "failed stop not claimed successful"); Quiet();
        });
        Case("enumeration_exception_keeps_original_warning_and_aborts_before_mutation", () =>
        {
            var agent = new NavMeshAgent("unvisited");
            CampaignEntityStateManager.Run(new JVehicle2(agent) { ThrowEnumeration = true });
            Equal(true, agent.EnabledState, "unvisited agent unchanged");
            Equal(0, agent.PositionWrites + agent.RotationWrites + agent.StopAttempts + agent.EnableWrites, "no mutations after enumeration failure");
            Warning("enumeration failure");
        });
        Case("disable_exception_keeps_original_outer_warning", () =>
        {
            var agent = new NavMeshAgent("disable-failure") { ThrowOnDisable = true };
            CampaignEntityStateManager.Run(new JVehicle2(agent));
            Equal(1, agent.EnableWrites, "disable attempted once");
            Equal(true, agent.EnabledState, "failed disable not claimed successful");
            Equal(false, agent.PositionState, "position detached first");
            Equal(false, agent.RotationState, "rotation detached first");
            Equal(1, agent.AcceptedStops, "valid stop happened first"); Warning("disable failure");
        });
        Case("try_set_member_missing_property_and_null_target_remain_silent", () =>
        {
            var agent = new NavMeshAgent("untouched");
            CampaignEntityStateManager.SetMember(agent, "missingProperty", true);
            CampaignEntityStateManager.SetMember(null, "isStopped", true);
            Equal(0, agent.StopAttempts + agent.PositionWrites + agent.RotationWrites + agent.EnableWrites, "missing member does not mutate agent"); Quiet();
        });
        Case("try_set_member_wrong_value_type_remains_silent", () =>
        {
            var agent = new NavMeshAgent("wrong-value");
            CampaignEntityStateManager.SetMember(agent, "isStopped", "not a boolean");
            Equal(0, agent.StopAttempts, "reflection rejects bad value before native setter"); Quiet();
        });
        Console.WriteLine("ASSERTIONS total=" + _assertions + " failed=" + _failedAssertions);
        Console.WriteLine("TOTAL passed=" + _passed + " failed=" + _failed);
        return _failed == 0 ? 0 : 1;
    }
}
#endif
