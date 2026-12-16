using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Model;
using Game.Messages;
using Model.AI;
using UI.Common;
using UI.EngineControls;

namespace Conductor
{
    // Waypoint Queue (PrinceOfPluto's mod, optional) keeps its own queue of waypoints per engine, and
    // looping routes that refill it. When an engine Conductor is driving also has a queue or a route
    // there, Waypoint Queue sends its own waypoints or cancels Conductor's active waypoint. So while
    // Conductor is driving an engine:
    // - Waypoint Queue's add, insert and apply-route calls are refused for it.
    // - Waypoint Queue's AutoEngineerService SendToWaypoint and CancelActiveOrders are skipped for it.
    // - Waypoint Queue's AutoEngineerOrdersHelper prefixes don't hijack Conductor's orders.
    // - Any existing queue or route assignment for that engine is cleared without losing Conductor's waypoint.
    // Other engines are left completely untouched for Waypoint Queue.
    internal static class WaypointQueueGuard
    {
        private static bool _tried;
        private static PropertyInfo _shared;
        private static PropertyInfo _states, _assignments;
        private static MethodInfo _removeState, _removeAssignment;
        private static Type _plusApi;
        private static MethodInfo _plusGetQueued, _plusIsYielding, _plusGetSavedRoutes, _plusStartRoute;
        private static readonly FieldInfo HelperLoco = AccessTools.Field(typeof(AutoEngineerOrdersHelper), "_locomotive");
        private static readonly Dictionary<string, float> _toasted = new Dictionary<string, float>();

        public static void Forget()
        {
            _tried = false;
            _shared = null;
            _states = null;
            _assignments = null;
            _removeState = null;
            _removeAssignment = null;
            _plusApi = null;
            _plusGetQueued = null;
            _plusIsYielding = null;
            _plusGetSavedRoutes = null;
            _plusStartRoute = null;
            _toasted.Clear();
        }

        public static bool HasPlusApi
        {
            get
            {
                if (!_tried)
                    Setup(Patcher.Harmony);
                return _plusApi != null;
            }
        }

        public static bool IsYieldingToConductor(BaseLocomotive loco)
        {
            if (loco == null || !HasPlusApi || _plusIsYielding == null)
                return false;
            try { return (bool)_plusIsYielding.Invoke(null, new object[] { loco }); }
            catch { return false; }
        }

        public static string[] GetQueuedLocationStrings(BaseLocomotive loco, int maxCount = 2)
        {
            if (loco == null || !HasPlusApi || _plusGetQueued == null)
                return Array.Empty<string>();
            try { return _plusGetQueued.Invoke(null, new object[] { loco, maxCount }) as string[] ?? Array.Empty<string>(); }
            catch { return Array.Empty<string>(); }
        }

        public static List<KeyValuePair<string, string>> GetSavedRoutes()
        {
            if (!HasPlusApi || _plusGetSavedRoutes == null)
                return new List<KeyValuePair<string, string>>();
            try { return _plusGetSavedRoutes.Invoke(null, null) as List<KeyValuePair<string, string>> ?? new List<KeyValuePair<string, string>>(); }
            catch { return new List<KeyValuePair<string, string>>(); }
        }

        public static bool StartRouteForConductor(BaseLocomotive loco, string routeId, bool resumeWhenDone)
        {
            if (loco == null || string.IsNullOrEmpty(routeId) || !HasPlusApi || _plusStartRoute == null)
                return false;
            try { return (bool)_plusStartRoute.Invoke(null, new object[] { loco, routeId, resumeWhenDone }); }
            catch (Exception ex)
            {
                Journal.Warning($"Conductor: couldn't start Waypoint Queue Plus route for {loco.DisplayName}: {ex.Message}");
                return false;
            }
        }

        // Waypoint Queue may load after Conductor, so this is done on first Start/tick, not at load.
        public static void Setup(Harmony harmony)
        {
            if (_tried || harmony == null)
                return;
            _tried = true;
            try
            {
                Type controller = AccessTools.TypeByName("WaypointQueue.WaypointQueueController");
                Type manager = AccessTools.TypeByName("WaypointQueue.State.ModStateManager");
                if (controller == null || manager == null)
                    return;

                var hooked = new List<string>();
                var block = new HarmonyMethod(AccessTools.Method(typeof(WaypointQueueGuard), nameof(Block)));
                var keepOurs = new HarmonyMethod(AccessTools.Method(typeof(WaypointQueueGuard), nameof(KeepOurs)));
                var skipPatch = new HarmonyMethod(AccessTools.Method(typeof(WaypointQueueGuard), nameof(SkipPatchForConducted)));

                // Block adding/inserting/applying routes across all overloads.
                var blockNames = new HashSet<string> { "AddWaypoint", "InsertWaypoint", "AddWaypointsFromRoute" };
                foreach (MethodInfo m in AccessTools.GetDeclaredMethods(controller))
                {
                    if (!blockNames.Contains(m.Name) || !HasLocoParam(m))
                        continue;
                    harmony.Patch(m, prefix: block);
                    hooked.Add(controller.Name + "." + m.Name);
                }

                // Scan the WaypointQueue assembly so renamed namespaces or added overloads/optional
                // parameters in newer WPQ versions (e.g. 2.2.2+) are still caught cleanly.
                Type[] allTypes;
                try { allTypes = controller.Assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { allTypes = ex.Types.Where(t => t != null).ToArray(); }

                var orderNames = new HashSet<string> { "CancelActiveOrders", "SendToWaypoint" };
                foreach (Type t in allTypes)
                {
                    if (t.IsInterface)
                        continue;
                    foreach (MethodInfo m in AccessTools.GetDeclaredMethods(t))
                    {
                        if (m.IsAbstract || m.IsGenericMethod)
                            continue;
                        if (orderNames.Contains(m.Name) && HasLocoParam(m))
                        {
                            harmony.Patch(m, prefix: keepOurs);
                            hooked.Add(t.Name + "." + m.Name);
                        }
                        else if (t.Name.Contains("AutoEngineerOrdersHelper") && m.ReturnType == typeof(bool) && m.Name.EndsWith("Prefix") && HasLocoParam(m))
                        {
                            harmony.Patch(m, prefix: skipPatch);
                            hooked.Add(t.Name + "." + m.Name);
                        }
                    }
                }

                _shared = AccessTools.Property(manager, "Shared");
                _states = AccessTools.Property(manager, "LocoWaypointStates");
                _assignments = AccessTools.Property(manager, "RouteAssignments");
                _removeState = AccessTools.Method(manager, "RemoveLocoWaypointState", new[] { typeof(string) });
                _removeAssignment = AccessTools.Method(manager, "RemoveRouteAssignment", new[] { typeof(string) });

                _plusApi = AccessTools.TypeByName("WaypointQueue.WaypointQueuePlusApi");
                if (_plusApi != null)
                {
                    _plusGetQueued = AccessTools.Method(_plusApi, "GetQueuedLocationStrings", new[] { typeof(BaseLocomotive), typeof(int) });
                    _plusIsYielding = AccessTools.Method(_plusApi, "IsYieldingToConductor", new[] { typeof(BaseLocomotive) });
                    _plusGetSavedRoutes = AccessTools.Method(_plusApi, "GetSavedRoutes");
                    _plusStartRoute = AccessTools.Method(_plusApi, "StartRouteForConductor", new[] { typeof(BaseLocomotive), typeof(string), typeof(bool) });
                }

                Journal.Info($"Conductor: Waypoint Queue{(_plusApi != null ? " Plus" : "")} found; hooked {hooked.Count} methods ({string.Join(", ", hooked)}).");
            }
            catch (Exception ex)
            {
                Journal.Warning("Conductor: couldn't hook Waypoint Queue: " + ex.Message);
            }
        }

        private static bool HasLocoParam(MethodInfo m) => m.GetParameters().Any(p =>
            typeof(BaseLocomotive).IsAssignableFrom(p.ParameterType)
            || typeof(AutoEngineerOrdersHelper).IsAssignableFrom(p.ParameterType));

        private static BaseLocomotive FindLocomotive(object[] args)
        {
            if (args == null)
                return null;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] is BaseLocomotive loco)
                    return loco;
                if (args[i] is AutoEngineerOrdersHelper helper && HelperLoco != null)
                    return HelperLoco.GetValue(helper) as BaseLocomotive;
            }
            return null;
        }

        private static bool Block(object[] __args)
        {
            BaseLocomotive loco = FindLocomotive(__args);
            if (!Conducted.Is(loco))
                return true;
            // Once in a while per engine: Waypoint Queue retries a looping route every tick.
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!_toasted.TryGetValue(loco.id, out float last) || now - last > 30f)
            {
                _toasted[loco.id] = now;
                Toast.Present($"Conductor is driving {loco.DisplayName}. Stop it in the Conductor window to give it Waypoint Queue orders.");
            }
            return false;
        }

        private static bool KeepOurs(object[] __args) => !Conducted.Is(FindLocomotive(__args));

        // Lets Railroader's own AutoEngineerOrdersHelper methods run untouched for conducted engines
        // without Waypoint Queue's Harmony prefixes hijacking them into a queue.
        private static bool SkipPatchForConducted(object[] __args, ref bool __result)
        {
            if (!Conducted.Is(FindLocomotive(__args)))
                return true;
            __result = true;
            return false;
        }

        // Clears any Waypoint Queue queue or route for an engine Conductor is driving, keeping
        // Conductor's own waypoint (clearing the queue may make Waypoint Queue try to cancel the current one).
        public static void Release(BaseLocomotive loco, Plan plan)
        {
            if (_shared == null)
                return;
            try
            {
                object manager = _shared.GetValue(null);
                if (manager == null)
                    return;
                bool queued = _states?.GetValue(manager) is IDictionary states && states.Contains(loco.id);
                bool routed = _assignments?.GetValue(manager) is IDictionary routes && routes.Contains(loco.id);
                if (!queued && !routed)
                    return;
                var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                OrderWaypoint? keep = ae.Mode == AutoEngineerMode.Waypoint && ae.Orders.Waypoint.HasValue
                    && Runner.OurWaypoint(plan, ae.Orders.Waypoint.Value.LocationString)
                    ? ae.Orders.Waypoint : null;
                int mph = ae.Orders.MaxSpeedMph;
                if (routed)
                    _removeAssignment?.Invoke(manager, new object[] { loco.id });
                if (queued)
                    _removeState?.Invoke(manager, new object[] { loco.id });
                if (keep.HasValue)
                {
                    var after = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                    if (!after.Orders.Waypoint.HasValue)
                        after.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, keep.Value);
                }
                Journal.Info($"Conductor: {loco.DisplayName} had Waypoint Queue {(queued && routed ? "waypoints and a route" : queued ? "waypoints" : "a route")}; cleared them so they don't take over.");
            }
            catch (Exception ex)
            {
                Journal.Warning($"Conductor: couldn't clear Waypoint Queue's orders for {loco.DisplayName}: {ex.Message}");
            }
        }
    }
}
