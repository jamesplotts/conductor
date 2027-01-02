using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Core;
using Game;
using Game.Messages;
using Game.State;
using Model;
using Model.AI;
using Model.AI.Waypoints;
using Model.Ops;
using Model.Definition.Data;
using Model.Ops.Definition;
using Network;
using RollingStock;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;
using TT = Model.Ops.Timetable.Timetable;

namespace Conductor
{
    // Runs every Conductor train, on the host only. Everything is done with Auto Engineer
    // waypoints, so the engine can be sent anywhere: stations, sidings, fuel stops.
    internal sealed class Runner : MonoBehaviour
    {
        // The least a station stop lasts, in game seconds: the station boards and alights every few seconds.
        private const double MinDwell = 30;
        // Give up on a fuel stop that has stopped filling for this long, in game seconds.
        private const double FillStall = 40;
        // Lining-up attempts before giving up on a fuel stop.
        private const int MaxTries = 3;
        private const int MaxFuelMoves = 6;
        // Aim at the far end of the platform again this close to the station, in meters.
        private const float ReAimMeters = 400f;
        // Fuel stops this close to one just used are topped up too (a water tank beside a coal chute).
        private const float NearbyFuel = 200f;

        private static Runner _instance;
        // Fill level last seen while filling, per engine, to tell when filling has stalled.
        private readonly Dictionary<string, (float level, double at)> _filling = new Dictionary<string, (float, double)>();
        // When each engine last looked ahead for trains coming the other way, in real seconds.
        private readonly Dictionary<string, float> _lookedAhead = new Dictionary<string, float>();
        // Look ahead this often, in real seconds.
        private const float LookEvery = 5f;
        // Give up waiting for a train that doesn't come, in game seconds.
        private const double MeetPatience = 30 * 60;
        // Give up a meet when the other train hasn't come MeetCloser meters nearer in MeetStall game seconds.
        private const double MeetStall = 5 * 60;
        private const float MeetCloser = 30f;
        // A train given up on isn't waited for again for this long, in game seconds.
        private const double MeetSkip = 15 * 60;
        // What to do once refueling finishes: continue mid-run, return to an end station to board,
        // or head to overnight layup parking.
        private const int FuelPurposeMidRun = 0, FuelPurposeEndOfLine = 1, FuelPurposeBeforeLayup = 2;
        // How often a waiting meet checks whether the line ahead has cleared, in real seconds.
        private const float MeetCheckEvery = 2f;
        private readonly Dictionary<string, (string other, double until)> _meetSkip = new Dictionary<string, (string, double)>();
        private readonly Dictionary<string, (float gap, double at)> _meetGap = new Dictionary<string, (float, double)>();
        private readonly Dictionary<string, float> _meetCheck = new Dictionary<string, float>();
        private readonly Dictionary<string, double> _meetBlocked = new Dictionary<string, double>();
        private readonly Dictionary<string, bool> _meetRouteBlocked = new Dictionary<string, bool>();
        private readonly HashSet<string> _meetBlockNoted = new HashSet<string>();
        private readonly Dictionary<string, float> _platformRecheck = new Dictionary<string, float>();
        private readonly Dictionary<string, double> _layoverBlocked = new Dictionary<string, double>();
        private readonly Dictionary<string, float> _opposeBreak = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _bypassCheck = new Dictionary<string, float>();
        private readonly Dictionary<string, float> _bypassAt = new Dictionary<string, float>();

        public static void Install()
        {
            if (_instance != null)
                return;
            var host = new GameObject("Conductor");
            DontDestroyOnLoad(host);
            _instance = host.AddComponent<Runner>();
        }

        public static void Remove()
        {
            if (_instance != null)
                Destroy(_instance.gameObject);
            _instance = null;
        }

        public static void Forget()
        {
            _instance?._filling.Clear();
            _instance?._lookedAhead.Clear();
            _instance?._meetCheck.Clear();
            _instance?._meetBlocked.Clear();
            _instance?._meetRouteBlocked.Clear();
            _instance?._meetBlockNoted.Clear();
            _instance?._platformRecheck.Clear();
            _instance?._layoverBlocked.Clear();
            _instance?._opposeBreak.Clear();
            _instance?._bypassCheck.Clear();
            _instance?._bypassAt.Clear();
        }

        private void Start() => StartCoroutine(Loop());

        private IEnumerator Loop()
        {
            var wait = new WaitForSecondsRealtime(0.5f);
            while (true)
            {
                yield return wait;
                try
                {
                    TickAll();
                }
                catch (Exception ex)
                {
                    Journal.Error("Conductor: " + ex);
                }
            }
        }

        private void TickAll()
        {
            TrainController trains = TrainController.Shared;
            if (trains == null || Graph.Shared == null || !StateManager.IsHost)
                return;
            foreach (BaseLocomotive loco in trains.Cars.OfType<BaseLocomotive>().ToList())
            {
                if (loco.IsInBardo)
                    continue;
                var plan = new Plan(loco);
                if (plan.Running)
                {
                    try
                    {
                        Tick(loco, plan);
                        if (plan.Running)
                            RunClock.Observe(loco, plan);
                        else
                            RunClock.Forget(loco);
                    }
                    catch (Exception ex)
                    {
                        Journal.Error($"Conductor ({loco.DisplayName}): " + ex);
                    }
                }
            }
        }

        // Starts a run from wherever the train is: at the nearest station it calls at, heading
        // down the list (or up it, from the last one).
        public static string Begin(BaseLocomotive loco)
        {
            var plan = new Plan(loco);
            if (plan.Timetable)
                return BeginTimetable(loco, plan);
            List<Station> route = Route(plan);
            if (route.Count < 2)
                return "Pick at least two stations to run between.";
            Vector3 at = Graph.Shared.GetPosition(loco.LocationF);
            int nearest = 0;
            float best = float.MaxValue;
            for (int i = 0; i < route.Count; i++)
            {
                float d = Fuel.Flat(at, Center(route[i].Stop));
                if (d < best)
                {
                    best = d;
                    nearest = i;
                }
            }
            // From an end the only way is back; from partway along, the way the train is going.
            plan.Direction = nearest == 0 ? 1 : nearest == route.Count - 1 ? -1 : plan.FirstWay != 0 ? plan.FirstWay : WayGoing(loco, route, nearest);
            plan.Running = true;
            WaypointMode(loco, plan);
            plan.Enabled = true;
            plan.Held = false;
            plan.Tries = 0;
            plan.Loader = "";
            plan.FuelPurpose = FuelPurposeMidRun;
            plan.TurnBeforeBoard = false;
            plan.RefuelBeforeBoard = false;
            plan.LayingUp = false;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            WaypointQueueGuard.Setup(Patcher.Harmony);
            WaypointQueueGuard.Release(loco, plan);
            int aboard = loco.EnumerateCoupled().Where(c => c.IsPassengerCar())
                .Sum(c => (c.GetPassengerMarker() ?? PassengerMarker.Empty()).TotalPassengers);
            if (plan.LayUp && Layover.IsNight(plan) && !AtStation(loco, route[nearest].Stop) && aboard == 0)
            {
                Station endStop = nearest == 0 || nearest == route.Count - 1
                    ? route[nearest]
                    : (Fuel.Flat(at, Center(route[0].Stop)) <= Fuel.Flat(at, Center(route[route.Count - 1].Stop)) ? route[0] : route[route.Count - 1]);
                BeginLayoverAtStart(loco, plan, endStop.Stop);
                return null;
            }
            if (AtStation(loco, route[nearest].Stop))
            {
                Arrive(loco, plan, route[nearest].Stop);
            }
            else if ((nearest == 0 || nearest == route.Count - 1) && ShouldCallAtEnd(loco, route, nearest))
            {
                // Positioned near (or on the yard side of) an end station: pull into it first.
                // Arrive() will set Direction back down the line once it gets there.
                plan.Direction = nearest == 0 ? -1 : 1;
                Head(loco, plan, route[nearest].Stop);
            }
            else
            {
                Head(loco, plan, NextFromHere(loco, plan, route));
            }
            string toward = (nearest == 0 || nearest == route.Count - 1) && plan.Station == route[nearest].Id
                ? (nearest == 0 ? route.Last().Name : route.First().Name)
                : (plan.Direction > 0 ? route.Last().Name : route.First().Name);
            Journal.Info($"Conductor: {loco.DisplayName} starting near {route[nearest].Name}, going toward {toward}.");
            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is running {route.First().Name} to {route.Last().Name}, going toward {toward} first.");
            return null;
        }

        // Timetable mode: run the ticked train that's due away soonest from the station nearest the
        // train, or, if none calls there, the one due away soonest anywhere, from its first station.
        private static string BeginTimetable(BaseLocomotive loco, Plan plan)
        {
            if (Timetables.Current == null)
                return "The game's timetable is off or empty. Turn it on and add passenger trains, or turn Timetable Mode off.";
            HashSet<string> ticked = plan.TimetableTrains;
            List<TT.Train> trains = Timetables.PassengerTrains().Where(t => ticked.Contains(t.Name)).ToList();
            if (trains.Count == 0)
                return "Tick at least one timetable train for this engine to run.";
            Vector3 at = Graph.Shared.GetPosition(loco.LocationF);
            Station nearest = trains.SelectMany(Timetables.Stations).Where(st => st.Closed == null)
                .OrderBy(st => Fuel.Flat(at, Center(st.Stop))).FirstOrDefault();
            double from = TimeWeather.Now.TotalSeconds - Timetables.StartLate;
            TT.Train train = nearest != null ? Timetables.NextFrom(plan, nearest.Id, from) : null;
            string startId = nearest?.Id;
            if (train == null)
            {
                train = Timetables.Soonest(plan, from);
                startId = train != null ? Timetables.Stations(train).FirstOrDefault(st => st.Closed == null)?.Id : null;
            }
            if (train == null || startId == null)
                return "None of the ticked timetable trains can be run from here.";
            plan.TimetableTrain = train.Name;
            plan.TimetableFrom = from;
            List<Station> route = Route(plan);
            if (route.Count < 2)
                return $"Train {train.DisplayStringShort} doesn't call at two open stations.";
            Station start = route.FirstOrDefault(st => st.Id == startId) ?? route[0];
            plan.Direction = 1;
            plan.Running = true;
            WaypointMode(loco, plan);
            plan.Enabled = true;
            plan.Held = false;
            plan.Tries = 0;
            plan.Loader = "";
            plan.FuelPurpose = FuelPurposeMidRun;
            plan.TurnBeforeBoard = false;
            plan.RefuelBeforeBoard = false;
            plan.LayingUp = false;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            WaypointQueueGuard.Setup(Patcher.Harmony);
            WaypointQueueGuard.Release(loco, plan);
            Timetables.SyncSymbol(loco, train.Name);
            double now = TimeWeather.Now.TotalSeconds;
            double? due = Timetables.Departure(plan, start.Id);
            int aboard = loco.EnumerateCoupled().Where(c => c.IsPassengerCar())
                .Sum(c => (c.GetPassengerMarker() ?? PassengerMarker.Empty()).TotalPassengers);
            bool layUpNow = plan.LayUp && start.Id == route[0].Id && due.HasValue
                && due.Value - now > TimetableLayUpGap
                && TimetableWake(plan, due.Value, now) - now > TimetableComeBack;
            if (layUpNow && !AtStation(loco, start.Stop) && aboard == 0)
            {
                BeginLayoverAtStart(loco, plan, start.Stop, $"next train {train.DisplayStringShort} from {start.Name} at {Timetables.Clock(due.Value)}");
                return null;
            }
            if (AtStation(loco, start.Stop))
                Arrive(loco, plan, start.Stop);
            else
                Head(loco, plan, start.Stop);
            Journal.Info($"Conductor: {loco.DisplayName} running timetable train {train.DisplayStringShort} from {start.Name}.");
            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is running timetable train {train.DisplayStringShort} from {start.Name}{(due.HasValue ? ", due away at " + Timetables.Clock(due.Value) : "")}.");
            return null;
        }

        // Started during an overnight/layup window with no passengers aboard: stay put if already on a
        // repair track, else go straight to park without making a pointless trip to the station first.
        private static void BeginLayoverAtStart(BaseLocomotive loco, Plan plan, PassengerStop endStop, string nextNote = null)
        {
            plan.Station = endStop.identifier;
            plan.LayingUp = true;
            SetDestinations(loco, new List<string>());
            if (Layover.OnRepairTrack(loco, out string where))
            {
                plan.Phase = Phase.Layover;
                plan.ParkedUp = true;
                plan.ParkSpot = "";
                plan.ParkedAt = where;
                plan.Since = TimeWeather.Now.TotalSeconds;
                string until = ResumeText(plan);
                plan.Status = $"Laid up {where} until {until}";
                string extra = string.IsNullOrEmpty(nextNote) ? "" : $" ({nextNote})";
                Journal.Info($"Conductor: {loco.DisplayName} already parked {where}; staying laid up until {until}{extra}.");
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is laid up {where} until {until}{extra}.");
                return;
            }
            StartLayover(loco, plan, endStop);
        }

        public static void End(BaseLocomotive loco, string why)
        {
            var plan = new Plan(loco);
            plan.TurnHold = false;
            plan.TurnBeforeBoard = false;
            plan.RefuelBeforeBoard = false;
            plan.FuelPurpose = FuelPurposeMidRun;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            if (plan.Phase == Phase.Fueling)
            {
                CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
                if (loader != null)
                    Fuel.SetLoading(loader, false);
            }
            plan.Running = false;
            plan.Held = false;
            plan.Phase = Phase.Idle;
            plan.Status = why ?? "";
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            if (ae.Mode == AutoEngineerMode.Waypoint && ae.Orders.Waypoint.HasValue)
                ae.ClearWaypoint();
        }

        // Disabled: stop the train where it is and let the spout go, so a player can sort things
        // out by hand. The run keeps its place for when Conductor is enabled again.
        private void Hold(BaseLocomotive loco, Plan plan)
        {
            plan.Held = true;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            if (plan.Phase == Phase.Fueling)
            {
                CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
                if (loader != null)
                    Fuel.SetLoading(loader, false);
                _filling.Remove(loco.id);
            }
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            if (ae.Mode == AutoEngineerMode.Waypoint && ae.Orders.Waypoint.HasValue)
                ae.ClearWaypoint();
            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is disabled and holding; it's yours until Conductor is enabled again.");
        }

        // Enabled again: pick the run up where it left off, from wherever the train is now.
        private void Resume(BaseLocomotive loco, Plan plan)
        {
            plan.Held = false;
            plan.Tries = 0;
            if (plan.Phase != Phase.Layover)
                plan.Since = TimeWeather.Now.TotalSeconds;
            WaypointMode(loco, plan);
            List<Station> route = Route(plan);
            if (route.Count < 2)
                return;
            if (plan.Timetable && plan.TimetableTrain.Length > 0)
                Timetables.SyncSymbol(loco, plan.TimetableTrain);
            switch (plan.Phase)
            {
                case Phase.ToStation:
                    PassengerStop nextStop = NextFromHere(loco, plan, route);
                    if (nextStop != null && AtStation(loco, nextStop) && loco.IsStopped(2f))
                        Arrive(loco, plan, nextStop);
                    else
                        Head(loco, plan, nextStop);
                    break;
                case Phase.ToFuel:
                case Phase.Fueling:
                    CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
                    if (loader == null)
                        AfterFuel(loco, plan, route);
                    else if (Fuel.LinedUp(loco, loader) && Fuel.SetLoading(loader, true))
                        plan.Phase = Phase.Fueling;
                    else
                    {
                        plan.Phase = Phase.ToFuel;
                        SendToFuel(loco, plan, loader);
                    }
                    break;
                case Phase.AtStation:
                    // If moved away from the station while disabled, carry on from wherever it is now.
                    PassengerStop wasAt = StationStop(plan);
                    if (wasAt == null || !AtStation(loco, wasAt))
                    {
                        plan.TurnBeforeBoard = false;
                        plan.RefuelBeforeBoard = false;
                        HeadFromHere(loco, plan, route);
                    }
                    break;
                case Phase.Layover:
                    ResumeLayover(loco, plan, route);
                    break;
                case Phase.Meeting:
                    if (!plan.MeetWaiting && plan.MeetSpot.Length > 0)
                        Order(loco, plan, new OrderWaypoint(plan.MeetSpot, null), plan.SpeedMph);
                    break;
                case Phase.Turning:
                    string[] steps = plan.TurnMoves;
                    if (plan.TurnStep < steps.Length && IsMove(steps[plan.TurnStep]))
                        IssueStep(loco, plan, steps[plan.TurnStep]);
                    break;
            }
            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is enabled again and carrying on.");
        }

        // Resuming from a layover after Conductor was disabled: if the train was moved away by hand,
        // pick up from where it is now instead of driving back across the map to yesterday's station.
        private static void ResumeLayover(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            Vector3 at = Graph.Shared.GetPosition(loco.LocationF);
            Vector3? leftAt = null;
            if (plan.ParkSpot.Length > 0)
            {
                try { leftAt = Graph.Shared.GetPosition(Graph.Shared.ResolveLocationString(plan.ParkSpot)); }
                catch (Exception) { }
            }
            if (!leftAt.HasValue)
            {
                PassengerStop was = StationStop(plan);
                if (was != null)
                    leftAt = Center(was);
            }
            bool moved = leftAt.HasValue && Fuel.Flat(at, leftAt.Value) > 300f;
            bool stillNight = plan.Timetable ? TimetableLaidUp(plan, out _) : Layover.IsNight(plan);
            if (!moved)
            {
                if (!plan.ParkedUp && plan.ParkSpot.Length > 0)
                {
                    PassengerStop stop = StationStop(plan) ?? (route.Count > 0 ? route[0].Stop : null);
                    if (plan.TurnOnWyes && stop != null)
                    {
                        Location? spot = Layover.FindSpot(loco, stop, out string where, out BodyToward bodyToward, out HashSet<TrackSegment> trackSegs);
                        if (spot.HasValue)
                        {
                            plan.ParkSpot = Graph.LocationToString(spot.Value);
                            plan.ParkedAt = where;
                            IssueLayoverWaypoint(loco, plan, stop, route, spot.Value, bodyToward, trackSegs, where);
                            return;
                        }
                    }
                    Order(loco, plan, new OrderWaypoint(plan.ParkSpot, null), plan.SpeedMph);
                }
                return;
            }
            plan.ParkSpot = "";
            if (!stillNight)
            {
                plan.LayingUp = false;
                plan.ParkedUp = false;
                if (plan.Timetable)
                {
                    Station station = route.FirstOrDefault(s => s.Id == plan.Station);
                    Head(loco, plan, station != null ? station.Stop : route[0].Stop);
                }
                else
                {
                    HeadFromHere(loco, plan, route);
                }
                return;
            }
            // Still night, and the player parked it somewhere else: keep it there until morning.
            plan.ParkedUp = true;
            if (!plan.Timetable)
            {
                int nearest = NearestStation(loco, route);
                plan.Station = route[nearest].Id;
                plan.ParkedAt = "near " + route[nearest].Name;
            }
        }

        // Starts/resumes heading for the right station from wherever the train currently sits.
        private static void HeadFromHere(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            int nearest = NearestStation(loco, route);
            if (AtStation(loco, route[nearest].Stop))
            {
                Arrive(loco, plan, route[nearest].Stop);
                return;
            }
            if (!plan.Timetable && (nearest == 0 || nearest == route.Count - 1) && ShouldCallAtEnd(loco, route, nearest))
            {
                plan.Direction = nearest == 0 ? -1 : 1;
                Head(loco, plan, route[nearest].Stop);
                return;
            }
            Head(loco, plan, NextFromHere(loco, plan, route));
        }

        private static int NearestStation(BaseLocomotive loco, List<Station> route)
        {
            Vector3 at = Graph.Shared.GetPosition(loco.LocationF);
            int nearest = 0;
            float best = float.MaxValue;
            for (int i = 0; i < route.Count; i++)
            {
                float d = Fuel.Flat(at, Center(route[i].Stop));
                if (d < best)
                {
                    best = d;
                    nearest = i;
                }
            }
            return nearest;
        }

        // Drops the Auto Engineer's current cached route and re-issues Conductor's active waypoint so
        // the Auto Engineer plans a fresh path around any trains or cars that moved into the way.
        public static void Reroute(BaseLocomotive loco)
        {
            var plan = new Plan(loco);
            if (!plan.Running || !plan.Enabled)
                return;
            List<Station> route = Route(plan);
            if (route.Count < 2)
                return;
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            if (ae.Mode == AutoEngineerMode.Waypoint && ae.Orders.Waypoint.HasValue)
                ae.ClearWaypoint();
            if (loco.AutoEngineerPlanner != null)
                HarmonyLib.AccessTools.Method(typeof(AutoEngineerPlanner), "ClearRoute")?.Invoke(loco.AutoEngineerPlanner, null);
            WaypointMode(loco, plan);
            plan.Tries = 0;
            Journal.Info($"Conductor: {loco.DisplayName} rerouting ({plan.Phase}).");
            switch (plan.Phase)
            {
                case Phase.ToStation:
                    Station station = route.FirstOrDefault(s => s.Id == plan.Station);
                    Head(loco, plan, station != null ? station.Stop : NextFromHere(loco, plan, route));
                    break;
                case Phase.AtStation:
                    if (plan.OpposeReady)
                    {
                        plan.OpposeClearedAt = plan.Station;
                        plan.OpposeReady = false;
                        Journal.Info($"Conductor: {loco.DisplayName} rerouting: releasing oppose hold at {Name(route, plan.Station)}.");
                    }
                    break;
                case Phase.ToFuel:
                    CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
                    if (loader != null)
                        SendToFuel(loco, plan, loader);
                    else
                        AfterFuel(loco, plan, route);
                    break;
                case Phase.Meeting:
                    if (!plan.MeetWaiting && plan.MeetSpot.Length > 0 && !loco.IsStopped(2f))
                    {
                        Order(loco, plan, new OrderWaypoint(plan.MeetSpot, null), plan.SpeedMph);
                    }
                    else
                    {
                        if (plan.MeetWaiting && !string.IsNullOrEmpty(plan.MeetWith) && _instance != null)
                            _instance._meetSkip[loco.id] = (plan.MeetWith, TimeWeather.Now.TotalSeconds + MeetSkip);
                        else
                            _instance?._lookedAhead.Remove(loco.id);
                        _instance?._meetGap.Remove(loco.id);
                        _instance?._meetCheck.Remove(loco.id);
                        _instance?._meetBlocked.Remove(loco.id);
                        _instance?._meetRouteBlocked.Remove(loco.id);
                        _instance?._meetBlockNoted.Remove(loco.id);
                        plan.MeetWith = "";
                        plan.MeetSiding = "";
                        plan.MeetSpot = "";
                        plan.MeetWaiting = false;
                        plan.Phase = Phase.ToStation;
                        Station target = route.FirstOrDefault(s => s.Id == plan.Station);
                        Head(loco, plan, target != null ? target.Stop : NextFromHere(loco, plan, route));
                    }
                    break;
                case Phase.Turning:
                    string[] steps = plan.TurnMoves;
                    if (plan.TurnStep < steps.Length && IsMove(steps[plan.TurnStep]))
                    {
                        plan.TurnHold = false;
                        IssueStep(loco, plan, steps[plan.TurnStep]);
                    }
                    break;
                case Phase.Layover:
                    if (!plan.ParkedUp)
                    {
                        PassengerStop stop = StationStop(plan) ?? route[0].Stop;
                        Location? spot = Layover.FindSpot(loco, stop, out string where, out BodyToward bodyToward, out HashSet<TrackSegment> trackSegs);
                        plan.ParkSpot = spot.HasValue ? Graph.LocationToString(spot.Value) : "";
                        plan.ParkedAt = where;
                        if (spot.HasValue)
                            IssueLayoverWaypoint(loco, plan, stop, route, spot.Value, bodyToward, trackSegs, where);
                        else
                            plan.ParkedUp = true;
                    }
                    break;
            }
        }

        // Turns the train around: it carries on to the station behind it.
        // Turn Back: the train goes back the way it came, to the station it last left, and runs
        // the line the other way from there. Works however far through the trip it is: heading
        // for a station, pulled into a siding for a meet, at a fuel stop, or standing at a platform.
        public static void Reverse(BaseLocomotive loco)
        {
            var plan = new Plan(loco);
            if (!plan.Running)
            {
                plan.Direction = -plan.Direction;
                return;
            }
            if (plan.Timetable)
                return; // the button isn't offered in Timetable mode
            List<Station> route = Route(plan);
            if (route.Count < 2)
                return;
            switch (plan.Phase)
            {
                case Phase.Turning:
                    plan.Status = "Turning on the wye: Turn Back once it's done.";
                    Journal.Info($"Conductor: {loco.DisplayName} Turn Back ignored: it's partway through a wye turn.");
                    return;
                case Phase.Layover:
                    plan.Direction = -plan.Direction;
                    Journal.Info($"Conductor: {loco.DisplayName} Turn Back: after the layover it'll go toward {End(route, plan.Direction)}.");
                    return;
                case Phase.AtStation:
                    plan.Direction = -plan.Direction;
                    plan.OpposeReady = false;
                    plan.OpposeClearedAt = "";
                    if (plan.TurnBeforeBoard || plan.RefuelBeforeBoard)
                    {
                        plan.TurnBeforeBoard = false;
                        plan.RefuelBeforeBoard = false;
                        SetDestinations(loco, Ahead(plan, route, plan.Station));
                    }
                    Journal.Info($"Conductor: {loco.DisplayName} Turn Back: it'll leave {Name(route, plan.Station)} toward {End(route, plan.Direction)}.");
                    plan.Status = $"At {Name(route, plan.Station)}; leaving toward {End(route, plan.Direction)}";
                    return;
            }
            if (plan.Phase == Phase.Fueling)
            {
                CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
                if (loader != null)
                    Fuel.SetLoading(loader, false);
                _instance?._filling.Remove(loco.id);
            }
            // On the way somewhere (a station, a meet siding, a fuel stop): reverse from where the
            // train actually is along the line, not just relative to a possibly distant plan.Station.
            plan.Direction = -plan.Direction;
            int stretch = StretchOf(loco, route);
            PassengerStop target;
            if (stretch >= 0)
            {
                int idx = plan.Direction > 0 ? stretch + 1 : stretch;
                if (route[idx].Id == plan.Station)
                {
                    int further = idx + plan.Direction;
                    if (further >= 0 && further < route.Count)
                        idx = further;
                }
                target = route[idx].Stop;
            }
            else
            {
                target = Next(plan, route, plan.Station);
            }
            plan.MeetWith = "";
            plan.MeetSiding = "";
            plan.MeetSpot = "";
            plan.MeetWaiting = false;
            plan.Loader = "";
            plan.FuelPurpose = FuelPurposeMidRun;
            plan.TurnBeforeBoard = false;
            plan.RefuelBeforeBoard = false;
            plan.LayingUp = false;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            Journal.Info($"Conductor: {loco.DisplayName} Turn Back: heading back to {target.DisplayName}, then on toward {End(route, plan.Direction)}.");
            Head(loco, plan, target);
        }

        private static string End(List<Station> route, int direction) => direction > 0 ? route[route.Count - 1].Name : route[0].Name;

        private static string Name(List<Station> route, string id) => route.FirstOrDefault(st => st.Id == id)?.Name ?? id;

        // The stations this train calls at, in order down the line, open ones only.
        public static List<Station> Route(Plan plan)
        {
            if (plan.Timetable)
                return Timetables.Stations(Timetables.Find(plan.TimetableTrain)).Where(s => s.Closed == null).ToList();
            HashSet<string> stops = plan.Stops;
            return Line.Stations().Where(s => stops.Contains(s.Id) && s.Closed == null).ToList();
        }

        // Engines whose saved run has been looked over since the game loaded.
        private readonly HashSet<string> _checked = new HashSet<string>();

        private void Tick(BaseLocomotive loco, Plan plan)
        {
            if (!plan.Enabled)
            {
                if (!plan.Held)
                    Hold(loco, plan);
                return;
            }
            if (plan.Held)
            {
                Resume(loco, plan);
                return;
            }
            // A whole-train wye turn saved mid-way may have been planned by an older version, so
            // plan it again from where the train is. (A turn that has cut cars off carries on.)
            if (_checked.Add(loco.id) && plan.Phase == Phase.Turning && plan.TurnMoves.All(m => StepKind(m) == "go" || StepKind(m) == "via"))
            {
                Journal.Info($"Conductor: {loco.DisplayName} was partway through a wye turn when the game was saved; planning it again.");
                plan.TurnMoves = null;
                plan.Turned = false;
                plan.TurnPending = true;
                List<Station> savedRoute = Route(plan);
                if (plan.LayingUp)
                    StartLayover(loco, plan, StationStop(plan) ?? (savedRoute.Count > 0 ? savedRoute[0].Stop : null), skipRefuel: true, skipTurn: false);
                else if (plan.TurnBeforeBoard)
                    TryTurnBeforeBoard(loco, plan, savedRoute);
                else
                    Leave(loco, plan, savedRoute);
                return;
            }
            WaypointQueueGuard.Setup(Patcher.Harmony);
            WaypointQueueGuard.Release(loco, plan);
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            // Someone took the controls: hand the train over.
            if (ae.Mode != AutoEngineerMode.Waypoint && plan.Phase != Phase.AtStation && plan.Phase != Phase.Fueling && !(plan.Phase == Phase.Layover && plan.ParkedUp))
            {
                End(loco, "Stopped: the Auto Engineer was taken off waypoints.");
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} handed over; the Auto Engineer was taken off waypoints.");
                return;
            }
            // Someone gave it another waypoint: by hand, or another mod such as Waypoint Queue. Hand
            // the train over rather than fight over it.
            if (ae.Mode == AutoEngineerMode.Waypoint && ae.Orders.Waypoint.HasValue && !OurWaypoint(plan, ae.Orders.Waypoint.Value.LocationString))
            {
                Journal.Info($"Conductor: {loco.DisplayName}'s waypoint was changed to {ae.Orders.Waypoint.Value.LocationString} (Conductor's was {plan.Sent}); handing over.");
                End(loco, "Stopped: something else changed the Auto Engineer's waypoint.");
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} handed over; something else changed its waypoint (by hand, or another mod such as Waypoint Queue).");
                return;
            }
            List<Station> route = Route(plan);
            if (route.Count < 2)
            {
                if (plan.Timetable)
                {
                    End(loco, $"Stopped: timetable train {plan.TimetableTrain} isn't in the timetable any more, or calls at fewer than two open stations.");
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} stopped; timetable train {plan.TimetableTrain} isn't in the timetable any more.");
                }
                else
                    End(loco, "Stopped: fewer than two open stations are picked.");
                return;
            }
            if (plan.Timetable && plan.TimetableTrain.Length > 0)
                Timetables.SyncSymbol(loco, plan.TimetableTrain);
            switch (plan.Phase)
            {
                case Phase.ToStation:
                    ToStation(loco, plan, ae, route);
                    break;
                case Phase.AtStation:
                    AtStation(loco, plan, route);
                    break;
                case Phase.ToFuel:
                    ToFuel(loco, plan, ae, route);
                    break;
                case Phase.Fueling:
                    Fueling(loco, plan, route);
                    break;
                case Phase.Turning:
                    Turning(loco, plan, ae, route);
                    break;
                case Phase.Meeting:
                    Meeting(loco, plan, ae, route);
                    break;
                case Phase.Layover:
                    LaidUp(loco, plan, ae, route);
                    break;
                default:
                    Head(loco, plan, route[0].Stop);
                    break;
            }
        }

        private void ToStation(BaseLocomotive loco, Plan plan, AutoEngineerOrdersHelper ae, List<Station> route)
        {
            Station station = route.FirstOrDefault(s => s.Id == plan.Station);
            if (station != null && plan.MeetTrains && LookAhead(loco, plan))
                return;
            if (ae.Orders.Waypoint.HasValue && TryBypassBlocker(loco, ae))
                return;
            if (station == null)
            {
                // The station was unpicked on the way: go on to the next one.
                plan.TurnBeforeBoard = false;
                plan.RefuelBeforeBoard = false;
                Head(loco, plan, Next(plan, route, plan.Station));
                return;
            }
            // Re-aim once close by: the station building may have just loaded, or the train's route
            // may have changed since it left the last stop. Only re-send if the spot actually moved.
            if (!plan.Aimed && ae.Orders.Waypoint.HasValue && Fuel.Flat(Graph.Shared.GetPosition(loco.LocationF), Center(station.Stop)) < ReAimMeters)
            {
                plan.Aimed = true;
                Location? platform = Platform(station.Stop, loco);
                if (platform != null && !OurWaypoint(plan, Graph.LocationToString(platform.Value)))
                    Send(loco, plan, platform.Value);
                return;
            }
            // If stopped near a multi-track station (e.g. another train occupied our chosen track
            // after ReAim, so AE is "Lookin' at another train"), switch to an open platform track.
            if (ae.Orders.Waypoint.HasValue && loco.IsStopped(2f)
                && Fuel.Flat(Graph.Shared.GetPosition(loco.LocationF), Center(station.Stop)) < 500f)
            {
                float realNow = Time.realtimeSinceStartup;
                if (!_platformRecheck.TryGetValue(loco.id, out float lastRecheck) || realNow - lastRecheck >= 5f)
                {
                    _platformRecheck[loco.id] = realNow;
                    Location? alt = Platform(station.Stop, loco);
                    if (alt != null && !OurWaypoint(plan, Graph.LocationToString(alt.Value)))
                    {
                        Journal.Info($"Conductor: {loco.DisplayName} switching to open platform track at {station.Name} ({Graph.LocationToString(alt.Value)}).");
                        Send(loco, plan, alt.Value);
                        plan.Status = $"Heading for {station.Name}{(Platforms.LastWasSiding ? " (siding)" : "")}";
                        return;
                    }
                }
            }
            // If a two-stage pull-past waypoint became unroutable (or was saved from an earlier build),
            // don't sit frozen retrying it every 10 s forever: clear it and re-head to the station.
            if (plan.Status.StartsWith("Pulling past switch") && ae.Orders.Waypoint.HasValue
                && loco.IsStopped(2f) && !Meets.HasRoute(loco) && TimeWeather.Now.TotalSeconds - plan.Since > 10.0)
            {
                Journal.Warning($"Conductor: {loco.DisplayName} couldn't route to pull-past waypoint {plan.Sent}; heading directly for {station.Name}.");
                ae.ClearWaypoint();
                Head(loco, plan, station.Stop);
                return;
            }
            if (!loco.IsStopped(2f) || ae.Orders.Waypoint.HasValue)
                return;
            if (AtStation(loco, station.Stop))
            {
                Arrive(loco, plan, station.Stop);
                return;
            }
            // Finished a two-stage pull-past-switch move: now reverse cleanly into the station platform.
            if (plan.Status.StartsWith("Pulling past switch") && OverSpot(loco, plan.Sent))
            {
                Head(loco, plan, station.Stop);
                return;
            }
            // Stopped short (aimed at the wrong end, a switch against it, a car in the way): try again, then give up.
            {
                List<Car> cars = loco.EnumerateCoupled().ToList();
                Graph g = Graph.Shared;
                Vector3 ea = g.GetPosition(cars[0].LocationFor(Car.LogicalEnd.A)), eb = g.GetPosition(cars[cars.Count - 1].LocationFor(Car.LogicalEnd.B));
                Journal.Warning($"Conductor: {loco.DisplayName} stopped short of {station.Name}'s platform (try {plan.Tries + 1}); train ends ({ea.x:0},{ea.z:0}) and ({eb.x:0},{eb.z:0}), last waypoint {plan.Sent}. How it was picked: {Platforms.LastWhy}");
            }
            if (++plan.Tries > MaxTries)
            {
                if (OverSpot(loco, plan.Sent))
                {
                    // It got where it was sent, as far as the track lets it, and still no coach is at the platform.
                    End(loco, $"Stopped: at {station.Name} the engine can't run far enough past the platform for a coach to reach it. Pull the train in by hand.");
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} stopped at {station.Name}; the coaches can't reach the platform there.");
                    return;
                }
                End(loco, $"Stopped: couldn't get into {station.Name}. Check the switches and the track ahead.");
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} couldn't get into {station.Name} and has stopped.");
                return;
            }
            Head(loco, plan, station.Stop);
        }

        private static void Arrive(BaseLocomotive loco, Plan plan, PassengerStop stop)
        {
            bool returnedFromTurn = plan.TurnBeforeBoard && plan.Station == stop.identifier;
            bool returnedFromRefuel = plan.RefuelBeforeBoard && plan.Station == stop.identifier;
            bool returnedFromEndService = returnedFromTurn || returnedFromRefuel;
            plan.Phase = Phase.AtStation;
            plan.Station = stop.identifier;
            plan.Since = TimeWeather.Now.TotalSeconds;
            plan.Tries = 0;
            plan.TurnBeforeBoard = false;
            plan.RefuelBeforeBoard = false;
            plan.Turned = returnedFromTurn;
            plan.Parked = false;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            if (plan.Timetable)
            {
                ArriveTimetable(loco, plan, stop, returnedFromTurn, returnedFromRefuel);
                return;
            }
            List<Station> route = Route(plan);
            // Leaving from an end of the line, the train goes back the other way.
            int i = route.FindIndex(s => s.Id == stop.identifier);
            if (i == 0)
                plan.Direction = 1;
            else if (i == route.Count - 1)
                plan.Direction = -1;
            // The last run's done: at an end of the line after the cutoff, everyone off and nobody on.
            plan.LayingUp = plan.LayUp && (i == 0 || i == route.Count - 1) && Layover.IsNight(plan);
            if (!returnedFromEndService && NeedsEndRefuel(loco, plan, stop, route))
            {
                plan.RefuelBeforeBoard = true;
                SetDestinations(loco, new List<string>());
                plan.Status = $"At {stop.DisplayName}: unloading before refueling";
                return;
            }
            if (!returnedFromTurn && NeedsEndTurn(loco, plan, stop, route))
            {
                plan.TurnBeforeBoard = true;
                SetDestinations(loco, new List<string>());
                plan.Status = $"At {stop.DisplayName}: unloading before turning";
                return;
            }
            // Board passengers for the stations ahead.
            SetDestinations(loco, plan.LayingUp ? new List<string>() : Ahead(plan, route, stop.identifier));
            plan.Status = $"At {stop.DisplayName}";
        }

        // In a long gap before the next timetable train, park rather than stand at the platform.
        private const double TimetableLayUpGap = 90 * 60;
        // Come back to the station this long before the train is due away.
        private const double TimetableComeBack = 30 * 60;

        // Timetable mode: at the last stop of a train, take up the next ticked train that leaves from
        // here; board passengers for the stations still ahead on the train being run.
        private static void ArriveTimetable(BaseLocomotive loco, Plan plan, PassengerStop stop, bool returnedFromTurn, bool returnedFromRefuel)
        {
            bool returnedFromEndService = returnedFromTurn || returnedFromRefuel;
            plan.Direction = 1;
            List<Station> route = Route(plan);
            int i = route.FindIndex(s => s.Id == stop.identifier);
            if (!returnedFromEndService && (i < 0 || i == route.Count - 1))
            {
                double after = NextAfter(plan, stop.identifier);
                TT.Train next = Timetables.NextFrom(plan, stop.identifier, after, plan.TimetableTrain);
                if (next != null)
                {
                    string done = plan.TimetableTrain;
                    plan.TimetableTrain = next.Name;
                    plan.TimetableFrom = after;
                    Timetables.SyncSymbol(loco, next.Name);
                    route = Route(plan);
                    i = route.FindIndex(s => s.Id == stop.identifier);
                    double? due = Timetables.Departure(plan, stop.identifier);
                    Journal.Info($"Conductor: {loco.DisplayName} done as train {done}; next is {next.DisplayStringShort} from {stop.DisplayName}.");
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} goes out as train {next.DisplayStringShort}{(due.HasValue ? ", due away from " + stop.DisplayName + " at " + Timetables.Clock(due.Value) : "")}.");
                }
            }
            bool more = i >= 0 && i < route.Count - 1;
            double? dep = more ? Timetables.Departure(plan, stop.identifier) : null;
            double now = TimeWeather.Now.TotalSeconds;
            plan.LayingUp = plan.LayUp && i == 0 && dep.HasValue
                && dep.Value - now > TimetableLayUpGap
                && TimetableWake(plan, dep.Value, now) - now > TimetableComeBack;
            if (!returnedFromEndService && more && NeedsEndRefuel(loco, plan, stop, route))
            {
                plan.RefuelBeforeBoard = true;
                SetDestinations(loco, new List<string>());
                plan.Status = $"At {stop.DisplayName}: unloading before refueling";
                return;
            }
            if (!returnedFromTurn && more && NeedsEndTurn(loco, plan, stop, route))
            {
                plan.TurnBeforeBoard = true;
                SetDestinations(loco, new List<string>());
                plan.Status = $"At {stop.DisplayName}: unloading before turning";
                return;
            }
            SetDestinations(loco, plan.LayingUp || !more ? new List<string>() : route.Skip(i + 1).Select(s => s.Id).ToList());
            plan.Status = $"At {stop.DisplayName}";
        }

        // Whether arriving at an end station should unload first and top up fuel/water while empty
        // before turning and boarding for the return run.
        private static bool NeedsEndRefuel(BaseLocomotive loco, Plan plan, PassengerStop stop, List<Station> route)
        {
            if (plan.RefuelAtEndBelow <= 0 || plan.LayingUp)
                return false;
            int i = route.FindIndex(s => s.Id == stop.identifier);
            bool atEnd = plan.Timetable ? i == 0 : (i == 0 || i == route.Count - 1);
            if (!atEnd)
                return false;
            return FuelNeeded(loco, plan, null, plan.RefuelAtEndBelow / 100f) != null;
        }

        // Whether arriving at an end station should unload first, turn empty on its wye/loop, and pull
        // back into the platform before boarding passengers for the return run.
        private static bool NeedsEndTurn(BaseLocomotive loco, Plan plan, PassengerStop stop, List<Station> route, bool ignoreLayingUp = false)
        {
            if (!plan.TurnOnWyes || (!ignoreLayingUp && plan.LayingUp))
                return false;
            int i = route.FindIndex(s => s.Id == stop.identifier);
            bool atEnd = plan.Timetable ? i == 0 : (i == 0 || i == route.Count - 1);
            if (!atEnd)
                return false;
            PassengerStop next = NextForLayup(plan, route, stop);
            if (next == null)
                return false;
            Graph graph = Graph.Shared;
            Location? platform = Platform(next, loco);
            if (platform == null)
                return false;
            Vector3 toward = graph.GetPosition(platform.Value);
            List<Car> train = loco.EnumerateCoupled().ToList();
            Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            Vector3 front = graph.GetPosition(loco.LocationF), back = graph.GetPosition(loco.LocationR);
            Vector3 farEnd = Fuel.Flat(endA, front) > Fuel.Flat(endB, front) ? endA : endB;
            bool atFront = Fuel.Flat(front, toward) < Fuel.Flat(farEnd, toward);
            bool facing = Fuel.Flat(front, toward) < Fuel.Flat(back, toward);
            if (atFront && facing)
                return false;
            float wyeRange = plan.LayingUp ? 5000f : 3000f;
            if (!facing && !Wyes.All().Any(w => w.StopId == stop.identifier && Fuel.Flat(w.Center, front) < wyeRange))
                return false;
            return true;
        }

        // Next station after `stop` on the outgoing leg, without mutating `plan.Direction`.
        private static PassengerStop NextForLayup(Plan plan, List<Station> route, PassengerStop stop)
        {
            if (stop == null || route == null || route.Count < 2)
                return null;
            int i = route.FindIndex(s => s.Id == stop.identifier);
            if (i < 0)
                return null;
            if (plan.Timetable)
                return i + 1 < route.Count ? route[i + 1].Stop : null;
            int dir = i == 0 ? 1 : i == route.Count - 1 ? -1 : plan.Direction;
            int n = i + dir;
            return n >= 0 && n < route.Count ? route[n].Stop : null;
        }

        // At the end of a timetable train's run, the next train must be due away no earlier than this
        // one was due in, so a train already run today isn't taken up again.
        private static double NextAfter(Plan plan, string stopId)
        {
            double now = TimeWeather.Now.TotalSeconds;
            double? due = Timetables.ArrivalNear(Timetables.Find(plan.TimetableTrain), stopId);
            return due.HasValue ? Math.Min(due.Value, now) : now - Timetables.StartLate;
        }

        // When a laid-up Timetable Mode train should come back to the station, in game seconds:
        // for an overnight layover (started before Resume At on the departure day), honor Resume At
        // (or TimetableComeBack before departure if that's earlier); for a daytime gap, return
        // TimetableComeBack before the next train is due away.
        private static double TimetableWake(Plan plan, double dep, double startedAt)
        {
            const double DaySeconds = 86400.0;
            double wake = dep - TimetableComeBack;
            double resumeOnDepDay = Math.Floor(dep / DaySeconds) * DaySeconds + plan.ResumeMinutes * 60.0;
            if (startedAt < resumeOnDepDay)
                wake = Math.Min(wake, resumeOnDepDay);
            return wake;
        }

        // Timetable mode, laid up: until TimetableWake (Resume At for overnight, else 30 min before departure).
        private static bool TimetableLaidUp(Plan plan, out string until)
        {
            double? dep = Timetables.Departure(plan, plan.Station);
            if (!dep.HasValue)
            {
                until = "the next train";
                return false;
            }
            double wake = TimetableWake(plan, dep.Value, plan.Since);
            until = Timetables.Clock(wake);
            return TimeWeather.Now.TotalSeconds < wake;
        }

        private static string ResumeText(Plan plan)
        {
            if (!plan.Timetable)
                return Layover.Clock(plan.ResumeMinutes);
            TimetableLaidUp(plan, out string until);
            return until;
        }

        private void AtStation(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            PassengerStop stop = route.FirstOrDefault(s => s.Id == plan.Station)?.Stop ?? PassengerStop.FindAll().FirstOrDefault(s => s.identifier == plan.Station);
            if (stop == null)
            {
                Leave(loco, plan, route);
                return;
            }
            double waited = TimeWeather.Now.TotalSeconds - plan.Since;
            List<Car> coaches = loco.EnumerateCoupled().Where(c => c.IsPassengerCar()).ToList();
            int getting = coaches.Sum(c => GettingOff(c, stop.identifier));
            HashSet<string> ahead = new HashSet<string>(Ahead(plan, route, stop.identifier));
            int waiting = ahead.Sum(stop.GetTotalWaitingForDestination);
            bool full = coaches.All(Full);
            if (plan.LayingUp)
            {
                plan.Status = getting > 0 ? $"At {stop.DisplayName}, last run done: {getting.Pluralize("passenger")} getting off" : $"At {stop.DisplayName}, last run done";
                int aboard = coaches.Sum(c => (c.GetPassengerMarker() ?? PassengerMarker.Empty()).TotalPassengers);
                if (waited < Math.Max(MinDwell, plan.MinStopSeconds) || aboard > 0)
                    return;
                StartLayover(loco, plan, stop);
                return;
            }
            if (plan.RefuelBeforeBoard)
            {
                plan.Status = getting > 0
                    ? $"At {stop.DisplayName}: {getting.Pluralize("passenger")} getting off before refueling"
                    : $"At {stop.DisplayName}: heading to refuel before boarding";
                if (waited < MinDwell || getting > 0)
                    return;
                CarLoadTargetLoader fuel = FuelNeeded(loco, plan, null, plan.RefuelAtEndBelow / 100f);
                if (fuel != null)
                {
                    plan.FuelPurpose = FuelPurposeEndOfLine;
                    GoFuel(loco, plan, fuel, plan.RefuelAtEndBelow);
                    return;
                }
                plan.RefuelBeforeBoard = false;
                if (NeedsEndTurn(loco, plan, stop, route))
                {
                    plan.TurnBeforeBoard = true;
                    TryTurnBeforeBoard(loco, plan, route);
                    return;
                }
                plan.Since = TimeWeather.Now.TotalSeconds;
                SetDestinations(loco, Ahead(plan, route, stop.identifier));
                plan.Status = $"At {stop.DisplayName}";
                return;
            }
            if (plan.TurnBeforeBoard)
            {
                plan.Status = getting > 0
                    ? $"At {stop.DisplayName}: {getting.Pluralize("passenger")} getting off before turning"
                    : $"At {stop.DisplayName}: turning before boarding";
                if (waited < MinDwell || getting > 0)
                    return;
                TryTurnBeforeBoard(loco, plan, route);
                return;
            }
            int seated = coaches.Sum(c => (c.GetPassengerMarker() ?? PassengerMarker.Empty()).TotalPassengers);
            int seats = coaches.Sum(Seats);
            int pct = seats > 0 ? seated * 100 / seats : 100;
            int hold = plan.HoldFor(stop.identifier);
            bool holding = hold > 0 && !full && pct < hold && waited < plan.HoldMaxMinutes * 60.0;
            if (getting > 0)
                plan.Status = $"At {stop.DisplayName}: {getting.Pluralize("passenger")} getting off";
            else if (waiting > 0 && !full)
                plan.Status = $"At {stop.DisplayName}: {waiting} boarding";
            else if (holding)
                plan.Status = $"At {stop.DisplayName}: {pct}% full, waiting for {hold}% (up to {Layover.Clock((int)((long)((plan.Since + plan.HoldMaxMinutes * 60.0) / 60.0) % (24 * 60)))})";
            else
                plan.Status = $"At {stop.DisplayName}: all aboard";
            if (plan.Timetable)
            {
                int ti = route.FindIndex(s => s.Id == stop.identifier);
                if (ti < 0 || ti == route.Count - 1)
                {
                    // The end of this train's run and no ticked train goes on from here (yet).
                    if (getting > 0)
                        return;
                    if (Timetables.NextFrom(plan, stop.identifier, NextAfter(plan, stop.identifier), plan.TimetableTrain) != null)
                    {
                        Arrive(loco, plan, stop);
                        return;
                    }
                    plan.Status = $"At {stop.DisplayName}: train {plan.TimetableTrain} done; no ticked timetable train leaves from here";
                    return;
                }
                double? dep = Timetables.Departure(plan, stop.identifier);
                if (dep.HasValue && TimeWeather.Now.TotalSeconds < dep.Value)
                {
                    if (getting == 0 && !(waiting > 0 && !full) && !holding)
                        plan.Status = $"At {stop.DisplayName}: train {plan.TimetableTrain}, due away at {Timetables.Clock(dep.Value)}";
                    return;
                }
            }
            bool fullLeave = !plan.Timetable && seats > 0 && full && getting == 0;
            if (!fullLeave && (waited < Math.Max(MinDwell, plan.MinStopSeconds) || getting > 0 || (waiting > 0 && !full) || holding))
                return;
            // The cutoff came while it stood at an end: lay up rather than start a run, unless
            // someone has already boarded.
            int at = route.FindIndex(s => s.Id == stop.identifier);
            if (!plan.Timetable && plan.LayUp && (at == 0 || at == route.Count - 1) && Layover.IsNight(plan)
                && coaches.Sum(c => (c.GetPassengerMarker() ?? PassengerMarker.Empty()).TotalPassengers) == 0)
            {
                plan.LayingUp = true;
                SetDestinations(loco, new List<string>());
                StartLayover(loco, plan, stop);
                return;
            }
            if (!plan.Timetable && (at == 0 || at == route.Count - 1) && WaitForOpposing(loco, plan, route, stop))
                return;
            string timing = DepartureTiming(plan, stop.identifier);
            Journal.Info($"Conductor: {loco.DisplayName} leaving {stop.DisplayName}{(timing != null ? " (" + timing + ")" : "")} after {waited / 60:0.#} min: {seated} of {seats} seats taken ({pct}%), boarding for {string.Join(", ", ahead)}; {waiting} still waiting for them, coaches {(full ? "full" : "not full")}"
                + (hold > 0 ? $"; holding for {hold}%{(pct < hold && !full ? $", gave up after {plan.HoldMaxMinutes} min" : "")}" : "") + ".");
            if (full && waiting > 0)
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is full ({seated} of {seats} seats) leaving {stop.DisplayName}; {waiting.Pluralize("passenger")} left waiting. Another coach would carry them.");
            Leave(loco, plan, route);
        }

        public static BaseLocomotive FindLocomotive(string id)
        {
            if (string.IsNullOrEmpty(id) || TrainController.Shared == null)
                return null;
            return TrainController.Shared.Cars.OfType<BaseLocomotive>().FirstOrDefault(l => !l.IsInBardo && l.id == id);
        }

        // Pairs (or unpairs) two locomotives to oppose each other symmetrically, unlinking any previous
        // partners so there are never stale one-way or three-way links.
        public static void SetOppose(BaseLocomotive loco, string targetId)
        {
            if (loco == null)
                return;
            var plan = new Plan(loco);
            string oldId = plan.OpposeId;
            targetId = targetId ?? "";
            if (targetId == loco.id)
                targetId = "";
            if (oldId == targetId)
                return;
            if (!string.IsNullOrEmpty(oldId))
            {
                BaseLocomotive oldOther = FindLocomotive(oldId);
                if (oldOther != null)
                {
                    var oldPlan = new Plan(oldOther);
                    if (oldPlan.AuthorizedToWrite && oldPlan.OpposeId == loco.id)
                    {
                        oldPlan.OpposeId = "";
                        oldPlan.OpposeReady = false;
                        oldPlan.OpposeClearedAt = "";
                    }
                }
            }
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            if (string.IsNullOrEmpty(targetId))
            {
                plan.OpposeId = "";
                return;
            }
            BaseLocomotive target = FindLocomotive(targetId);
            if (target == null)
            {
                plan.OpposeId = "";
                return;
            }
            var targetPlan = new Plan(target);
            string prevId = targetPlan.OpposeId;
            if (!string.IsNullOrEmpty(prevId) && prevId != loco.id)
            {
                BaseLocomotive prev = FindLocomotive(prevId);
                if (prev != null)
                {
                    var prevPlan = new Plan(prev);
                    if (prevPlan.AuthorizedToWrite && prevPlan.OpposeId == target.id)
                    {
                        prevPlan.OpposeId = "";
                        prevPlan.OpposeReady = false;
                        prevPlan.OpposeClearedAt = "";
                    }
                }
            }
            plan.OpposeId = target.id;
            if (targetPlan.AuthorizedToWrite)
            {
                targetPlan.OpposeId = loco.id;
                targetPlan.OpposeReady = false;
                targetPlan.OpposeClearedAt = "";
            }
        }

        // If this train is paired to oppose another Conductor train, hold at an end of the line until
        // the partner is also ready at the far end (releasing both together without a tick-order race).
        // Returns true while holding at the station, false when free to leave.
        private bool WaitForOpposing(BaseLocomotive loco, Plan plan, List<Station> route, PassengerStop stop)
        {
            if (string.IsNullOrEmpty(plan.OpposeId))
            {
                plan.OpposeReady = false;
                plan.OpposeClearedAt = "";
                return false;
            }
            if (plan.OpposeClearedAt == stop.identifier)
            {
                plan.OpposeClearedAt = "";
                plan.OpposeReady = false;
                return false;
            }
            BaseLocomotive other = FindLocomotive(plan.OpposeId);
            if (other == null || other == loco)
            {
                if (plan.OpposeReady)
                    Journal.Info($"Conductor: {loco.DisplayName} no longer waiting (opposing locomotive not found); leaving {stop.DisplayName}.");
                plan.OpposeReady = false;
                plan.OpposeClearedAt = "";
                return false;
            }
            var otherPlan = new Plan(other);
            // Keep waiting if the partner is only temporarily disabled/held while still Running (e.g.
            // the player paused it briefly to clear a switch); release if it is Stopped, unpaired,
            // switched to Timetable Mode, or laying up for the night.
            if (otherPlan.OpposeId != loco.id || !otherPlan.Running || otherPlan.Timetable
                || otherPlan.Phase == Phase.Layover || otherPlan.LayingUp)
            {
                if (plan.OpposeReady)
                    Journal.Info($"Conductor: {loco.DisplayName} no longer waiting for {other.DisplayName} (not running in opposition); leaving {stop.DisplayName}.");
                plan.OpposeReady = false;
                plan.OpposeClearedAt = "";
                return false;
            }

            List<Station> otherRoute = Route(otherPlan);
            Station far = FarEnd(otherRoute, stop.identifier, plan.Direction);
            string farEndId = far?.Id ?? "";
            string farEnd = far != null ? far.Name : "the far end";
            bool otherReady = otherPlan.OpposeReady && otherPlan.Phase == Phase.AtStation && !string.IsNullOrEmpty(otherPlan.Station);
            if (otherReady)
            {
                bool oppositeEnd = otherPlan.Direction != plan.Direction && otherPlan.Station != stop.identifier;
                if (oppositeEnd)
                {
                    otherPlan.OpposeClearedAt = otherPlan.Station;
                    otherPlan.OpposeReady = false;
                    plan.OpposeReady = false;
                    plan.OpposeClearedAt = "";
                    Journal.Info($"Conductor: {loco.DisplayName} at {stop.DisplayName} and opposing train {other.DisplayName} at {Name(otherRoute, otherPlan.Station)} are both ready; departing.");
                    return false;
                }
                // Both trains wound up ready at the same end: release the earlier-arrived one first so
                // they separate into opposite ends automatically instead of deadlocking.
                bool weGoFirst = plan.Since < otherPlan.Since
                    || (Math.Abs(plan.Since - otherPlan.Since) < 0.01 && string.CompareOrdinal(loco.id, other.id) < 0);
                if (weGoFirst)
                {
                    plan.OpposeReady = false;
                    plan.OpposeClearedAt = "";
                    Journal.Info($"Conductor: {loco.DisplayName} and opposing train {other.DisplayName} are both ready at the same end; {loco.DisplayName} leaves {stop.DisplayName} first.");
                    return false;
                }
                otherPlan.OpposeClearedAt = otherPlan.Station;
                otherPlan.OpposeReady = false;
            }
            else
            {
                // If the partner is already heading toward our end (not finishing a turn/boarding at the
                // far end), or is heading for / already at this same end (even with the same Direction,
                // e.g. pulling into an end station from the yard or after a loop turn), leave now so we
                // clear our end and oppose it rather than deadlocking at the platform.
                bool otherAtFarEnd = !string.IsNullOrEmpty(farEndId) && otherPlan.Station == farEndId
                    && (otherPlan.Phase == Phase.AtStation || otherPlan.Phase == Phase.Turning
                        || otherPlan.Phase == Phase.ToFuel || otherPlan.Phase == Phase.Fueling
                        || (otherPlan.Phase == Phase.ToStation && (otherPlan.TurnBeforeBoard || otherPlan.RefuelBeforeBoard)));
                bool otherHeadingToUs = otherPlan.Direction != plan.Direction && !otherAtFarEnd;
                bool otherForOurEnd = otherPlan.Station == stop.identifier;
                if (otherHeadingToUs || otherForOurEnd)
                {
                    // Debounce for 15 real seconds so a fleeting manual Turn Back / double-click
                    // on the partner doesn't make the waiting train bolt out of its end station.
                    float realNow = Time.realtimeSinceStartup;
                    if (!_opposeBreak.TryGetValue(loco.id, out float firstSeen))
                    {
                        _opposeBreak[loco.id] = firstSeen = realNow;
                    }
                    if (realNow - firstSeen < 15f)
                    {
                        if (!plan.OpposeReady)
                            plan.OpposeReady = true;
                        plan.Status = $"At {stop.DisplayName}: waiting for {other.DisplayName} to reach {farEnd}";
                        return true;
                    }
                    _opposeBreak.Remove(loco.id);
                    plan.OpposeReady = false;
                    plan.OpposeClearedAt = "";
                    string why = otherForOurEnd
                        ? (otherPlan.Phase == Phase.AtStation || otherPlan.Phase == Phase.Turning
                            ? $"also at {stop.DisplayName}"
                            : $"heading for {stop.DisplayName}")
                        : $"already heading toward {stop.DisplayName}";
                    Journal.Info($"Conductor: {loco.DisplayName} leaving {stop.DisplayName} without waiting: opposing train {other.DisplayName} is {why}.");
                    return false;
                }
                _opposeBreak.Remove(loco.id);
            }

            if (!plan.OpposeReady)
            {
                plan.OpposeReady = true;
                Journal.Info($"Conductor: {loco.DisplayName} ready at {stop.DisplayName}; waiting for opposing train {other.DisplayName} to reach {farEnd}.");
            }
            plan.Status = $"At {stop.DisplayName}: waiting for {other.DisplayName} to reach {farEnd}";
            return true;
        }

        private static Station FarEnd(List<Station> otherRoute, string ourStopId, int ourDir)
        {
            if (otherRoute == null || otherRoute.Count < 2)
                return null;
            if (otherRoute[0].Id == ourStopId)
                return otherRoute[otherRoute.Count - 1];
            if (otherRoute[otherRoute.Count - 1].Id == ourStopId)
                return otherRoute[0];
            return ourDir > 0 ? otherRoute[otherRoute.Count - 1] : otherRoute[0];
        }

        // Another Conductor locomotive currently turning on the wye at this station (or returning to the
        // platform right after turning), so two trains never enter the same wye at the same time.
        private static BaseLocomotive OtherTurningAt(BaseLocomotive loco, string stopId)
        {
            if (string.IsNullOrEmpty(stopId) || TrainController.Shared == null)
                return null;
            foreach (BaseLocomotive other in TrainController.Shared.Cars.OfType<BaseLocomotive>())
            {
                if (other == loco || other.IsInBardo)
                    continue;
                var p = new Plan(other);
                if (p.Running && p.Enabled && p.Station == stopId
                    && (p.Phase == Phase.Turning || (p.Phase == Phase.ToStation && p.TurnBeforeBoard)))
                    return other;
            }
            return null;
        }

        // After unloading at an end station, turn empty before pulling back in to board.
        private static void TryTurnBeforeBoard(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            PassengerStop here = route.FirstOrDefault(s => s.Id == plan.Station)?.Stop;
            PassengerStop next = Next(plan, route, plan.Station);
            if (here == null || next == null)
            {
                plan.TurnBeforeBoard = false;
                plan.Turned = true;
                return;
            }
            // Don't send a second Conductor train onto the same station's wye while another is already turning there.
            BaseLocomotive turningHere = OtherTurningAt(loco, here.identifier);
            if (turningHere != null)
            {
                plan.Status = $"At {here.DisplayName}: waiting for {turningHere.DisplayName} to finish turning";
                return;
            }
            plan.Turned = true;
            string note = StartTurn(loco, plan, next, out bool noWyeHere);
            Journal.Info($"Conductor: {loco.DisplayName} pre-boarding wye check at {here.DisplayName}: {(note == null ? "turning" : noWyeHere ? "no wye here, turn pending" : note.Length == 0 ? "no turn needed" : note)}.");
            if (note == null)
            {
                plan.TurnPending = false;
                return;
            }
            plan.TurnBeforeBoard = false;
            plan.Parked = false;
            if (noWyeHere)
            {
                if (!plan.TurnPending)
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} has no wye at {here.DisplayName}; it'll turn at the next station that has one.");
                plan.TurnPending = true;
            }
            else
            {
                plan.TurnPending = false;
                if (note.Length > 0)
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} {note}");
            }
            if (AtStation(loco, here))
            {
                plan.Since = TimeWeather.Now.TotalSeconds;
                SetDestinations(loco, Ahead(plan, route, here.identifier));
                plan.Status = $"At {here.DisplayName}";
            }
            else
            {
                plan.TurnBeforeBoard = true;
                Head(loco, plan, here);
            }
        }

        // Done at a station: refuel first if the engine is low, then on to the next station.
        private void Leave(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";
            PassengerStop next = Next(plan, route, plan.Station);
            int at = route.FindIndex(s => s.Id == plan.Station);
            bool atEnd = at == 0 || at == route.Count - 1;
            string here = at >= 0 ? route[at].Name : plan.Station;
            Journal.Info($"Conductor: {loco.DisplayName} wye check at {here}: turn on wyes {plan.TurnOnWyes}, end of line {atEnd}, turn pending {plan.TurnPending}, already turned {plan.Turned}.");
            bool pushingNow = plan.TurnOnWyes && IsPushing(loco, next);
            if (plan.TurnOnWyes && ((!plan.Turned && (atEnd || plan.TurnPending)) || pushingNow))
            {
                BaseLocomotive turningHere = OtherTurningAt(loco, plan.Station);
                if (turningHere != null)
                {
                    plan.Status = $"At {here}: waiting for {turningHere.DisplayName} to finish turning";
                    return;
                }
                bool wasPending = plan.TurnPending;
                plan.Turned = true;
                string note = StartTurn(loco, plan, next, out bool noWyeHere, out bool pushing);
                Journal.Info($"Conductor: {loco.DisplayName} wye check at {here}: {(note == null ? "turning" : noWyeHere ? "no wye here, turn pending" : note.Length == 0 ? "no turn needed" : note)}.");
                if (note == null)
                {
                    plan.TurnPending = false;
                    return;
                }
                if (noWyeHere)
                {
                    // Run on with the engine at the back and turn at the next station with a wye.
                    if (atEnd && !plan.TurnPending)
                        Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} has no wye at {route[at].Name}; it'll turn at the next station that has one.");
                    plan.TurnPending = true;
                }
                else if (pushing)
                {
                    // Put right at the next station whose wye takes the whole train.
                    if (!wasPending && note.Length > 0)
                        Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} {note}");
                    plan.TurnPending = true;
                }
                else
                {
                    plan.TurnPending = false;
                    if (note.Length > 0)
                        Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} {note}");
                }
            }
            PassengerStop leaving = at >= 0 ? route[at].Stop : StationStop(plan);
            AnnounceDeparture(loco, plan, leaving);
            CarLoadTargetLoader fuel = FuelNeeded(loco, plan, null);
            if (fuel != null)
            {
                plan.Station = next.identifier;
                plan.FuelPurpose = FuelPurposeMidRun;
                GoFuel(loco, plan, fuel);
                return;
            }
            Head(loco, plan, next);
        }

        // How early, on time, or late a timetable train is departing `stopId`, matching Railroader's
        // Auto Engineer phrasing ("on time", "3 minutes late", "1 minute early"), or null outside
        // Timetable Mode / when the stop has no scheduled departure time.
        private static string DepartureTiming(Plan plan, string stopId)
        {
            if (!plan.Timetable || string.IsNullOrEmpty(stopId))
                return null;
            double? dep = Timetables.Departure(plan, stopId);
            if (!dep.HasValue)
                return null;
            int nowMin = (int)Math.Floor(TimeWeather.Now.TotalSeconds / 60.0);
            int depMin = (int)Math.Floor(dep.Value / 60.0);
            int offset = nowMin - depMin;
            if (offset == 0)
                return "on time";
            return offset > 0
                ? $"{offset.Pluralize("minute")} late"
                : $"{(-offset).Pluralize("minute")} early";
        }

        private static void AnnounceDeparture(BaseLocomotive loco, Plan plan, PassengerStop stop)
        {
            if (!plan.AnnounceDepartures || stop == null)
                return;
            string timing = DepartureTiming(plan, stop.identifier);
            if (timing != null)
            {
                TT.Train train = Timetables.Find(plan.TimetableTrain);
                string asTrain = train != null ? $" (train {train.DisplayStringShort})" : "";
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)}{asTrain} departing {Hyperlink.To(stop)} {timing}.");
            }
            else
            {
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} departing {Hyperlink.To(stop)}.");
            }
        }

        // Turns the train so the engine leads for the next leg: the whole train on this station's
        // wye when it fits the tail, otherwise the engine on its own (see Turns). Returns null when a
        // turn has started, "" when none is needed (or noWyeHere), or why it can't.
        // The engine faces the next station but is at the back of the train, with a baggage or
        // observation car that's now in the wrong place.
        private static bool IsPushing(BaseLocomotive loco, PassengerStop next)
        {
            try
            {
                Location? platform = next != null ? Platform(next, loco) : null;
                if (platform == null)
                    return false;
                Graph graph = Graph.Shared;
                Vector3 toward = graph.GetPosition(platform.Value);
                List<Car> train = loco.EnumerateCoupled().ToList();
                if (!Turns.HasPlacedCars(train))
                    return false;
                Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
                Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
                Vector3 front = graph.GetPosition(loco.LocationF), back = graph.GetPosition(loco.LocationR);
                Vector3 farEnd = Fuel.Flat(endA, front) > Fuel.Flat(endB, front) ? endA : endB;
                bool atFront = Fuel.Flat(front, toward) < Fuel.Flat(farEnd, toward);
                bool facing = Fuel.Flat(front, toward) < Fuel.Flat(back, toward);
                return facing && !atFront;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string StartTurn(BaseLocomotive loco, Plan plan, PassengerStop next, out bool noWyeHere)
            => StartTurn(loco, plan, next, out noWyeHere, out _);

        private static string StartTurn(BaseLocomotive loco, Plan plan, PassengerStop next, out bool noWyeHere, out bool pushing)
        {
            noWyeHere = false;
            pushing = false;
            Graph graph = Graph.Shared;
            Location? platform = Platform(next, loco);
            if (platform == null)
            {
                Journal.Info($"Conductor: {loco.DisplayName} wye check: no platform found at {next?.DisplayName}, so no turn.");
                return "";
            }
            Vector3 toward = graph.GetPosition(platform.Value);
            List<Car> train = loco.EnumerateCoupled().ToList();
            Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            Vector3 front = graph.GetPosition(loco.LocationF), back = graph.GetPosition(loco.LocationR);
            Vector3 farEnd = Fuel.Flat(endA, front) > Fuel.Flat(endB, front) ? endA : endB;
            bool atFront = Fuel.Flat(front, toward) < Fuel.Flat(farEnd, toward);
            bool facing = Fuel.Flat(front, toward) < Fuel.Flat(back, toward);
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            // Only this station's own wye, not one out past the next station.
            string stationId = plan.Station;
            float wyeRange = plan.LayingUp ? 5000f : 3000f;
            Wye wye = Wyes.All().Where(w => w.StopId == stationId && Fuel.Flat(w.Center, front) < wyeRange).OrderBy(w => Fuel.Flat(w.Center, front)).FirstOrDefault();
            string wyes = string.Join(", ", Wyes.All().Select(w => $"{w.Name} ({w.StopId}, {Fuel.Flat(w.Center, front):0} m off, tail {w.TailRoom:0} m)"));
            Journal.Info($"Conductor: {loco.DisplayName} wye check at {stationId} for {next.DisplayName}: engine front {Fuel.Flat(front, toward):0} m and back {Fuel.Flat(back, toward):0} m from the next platform (facing {facing}), "
                + $"engine end {Fuel.Flat(front, toward):0} m vs far end {Fuel.Flat(farEnd, toward):0} m (engine at front {atFront}), train {length:0} m; "
                + $"this station's wye: {(wye != null ? wye.Name : "none")}; all wyes: {(wyes.Length > 0 ? wyes : "none")}.");
            if (atFront && facing)
                return "";
            bool needTurn = !facing;
            if (needTurn && wye == null)
            {
                noWyeHere = true;
                return "";
            }
            List<string> steps;
            OrderWaypoint? preplanned = null;
            PassengerStop here = PassengerStop.FindAll().FirstOrDefault(s => s.identifier == stationId);
            if (needTurn && !atFront && (length <= wye.TailRoom || wye.Loop != null))
            {
                if (FrontOutermost(loco) && TryPosedWholeTurn(loco, plan, here, next, wye, length, true, toward, out string posedStep, out OrderWaypoint posedOrder))
                {
                    steps = new List<string> { posedStep };
                    preplanned = posedOrder;
                }
                else if (length <= wye.TailRoom)
                {
                    // Fallback: in by one leg, all the way into the tail, out by the other leg.
                    steps = Turns.WyeSteps(graph, wye, length, toward, "the train");
                }
                else
                {
                    // Fallback: too long for the tail, round the loop off the tail.
                    steps = Turns.LoopSteps(graph, wye, length, "the train");
                }
            }
            else if (!needTurn && !atFront && Turns.HasPlacedCars(train))
            {
                // Pushing: the engine faces the right way but is at the back, so the baggage car is at the
                // rear and the observation car leads. Running round would leave them in the wrong places.
                // Instead the whole train goes through the wye (engine to the front, facing back), then
                // the engine turns on its own: engine, baggage car, coaches, observation car.
                if (wye == null || (length > wye.TailRoom && wye.Loop == null))
                {
                    pushing = true;
                    return wye == null ? "" : $"is pushing its train; the wye at {wye.Name} is too short to turn the whole train ({wye.TailRoom:0} m of tail for {length:0} m), so it'll put it right at the next wye that fits.";
                }
                if (RearOutermost(loco) && TryPosedWholeTurn(loco, plan, here, next, wye, length, false, toward, out string posedStep, out OrderWaypoint posedOrder))
                {
                    steps = new List<string> { posedStep, "again" };
                    preplanned = posedOrder;
                }
                else
                {
                    steps = length <= wye.TailRoom ? Turns.WyeSteps(graph, wye, length, toward, "the train").ToList() : Turns.LoopSteps(graph, wye, length, "the train");
                    steps.Add("again");
                }
            }
            else
            {
                steps = Turns.PlanEngine(loco, wye, toward, needTurn, atFront, plan.Parked, out string why);
                if (steps == null)
                {
                    Journal.Info($"Conductor: {loco.DisplayName} wye check: engine-only turn not possible: {why}");
                    return why;
                }
            }
            Journal.Info($"Conductor: {loco.DisplayName} wye check: turn planned, {steps.Count} steps: {string.Join(" / ", steps)}");
            plan.TurnMoves = steps.ToArray();
            plan.TurnHold = false;
            plan.TurnStep = 0;
            plan.Tries = 0;
            plan.Phase = Phase.Turning;
            IssueStep(loco, plan, steps[0], preplanned);
            return null;
        }

        // True when no coaches sit ahead of the locomotive's front pilot (normal lead or double-header).
        private static bool FrontOutermost(BaseLocomotive loco)
        {
            Car.LogicalEnd front = loco.EndToLogical(Car.End.F);
            return loco.EnumerateCoupled(front).TakeWhile(c => c != loco).All(c => c.CarType.IsLocomotive || c.CarType.IsTender);
        }

        // True when no coaches sit behind the locomotive's rear coupler (e.g. pushing from the tail).
        private static bool RearOutermost(BaseLocomotive loco)
        {
            Car.LogicalEnd rear = loco.EndToLogical(Car.End.R);
            return loco.EnumerateCoupled(rear).TakeWhile(c => c != loco).All(c => c.CarType.IsLocomotive || c.CarType.IsTender);
        }

        // Plans a single Railroader posed waypoint so Auto Engineer routes smoothly through the local
        // wye or turning loop without intermediate stops or premature `via` braking. Prefers returning
        // straight onto `here`'s departing platform spot when turning before boarding, else exits past
        // the wye/loop facing `next`. Rejects distant detours beyond `maxDist` so StartTurn falls back.
        private static bool TryPosedWholeTurn(BaseLocomotive loco, Plan plan, PassengerStop here, PassengerStop next,
            Wye wye, float length, bool frontEnd, Vector3 toward, out string step, out OrderWaypoint order)
        {
            step = null;
            order = default;
            try
            {
                Graph graph = Graph.Shared;
                float approach = Fuel.Flat(graph.GetPosition(loco.LocationF), wye.Center);
                float expected = 2f * approach + (wye.Loop != null ? Mathf.Max(wye.Size, wye.LoopLength) : wye.Size + 2f * length);
                float maxDist = Mathf.Max(4500f, expected + 2500f);

                ConsistEnd front = PosedWaypoint.FrontEnd(loco);
                ConsistEnd wantEnd = frontEnd ? front : (front == ConsistEnd.A ? ConsistEnd.B : ConsistEnd.A);
                WaypointEnd arrivingEnd = PosedWaypoint.ToWaypointEnd(wantEnd);

                var candidates = new List<(Location mark, BodyToward body, List<JunctionTurn> turns, string note, string label)>();
                if ((plan.TurnBeforeBoard || plan.LayingUp) && here != null && frontEnd
                    && Platforms.TryDepartingSpot(here, next, loco, plan.PreferSidings, plan.TrackFor(here.identifier),
                        front, out Location platMark, out BodyToward platBody, out bool platSiding, out List<JunctionTurn> platTurns))
                {
                    candidates.Add((platMark, platBody, platTurns,
                        $"Turning the train at {wye.Name}{(platSiding ? " (to siding)" : "")}", "platform"));
                }

                if (length <= wye.TailRoom)
                {
                    Location outA = Wyes.AlongRoute(graph, wye.MainA, wye.MainAOut, length + Wyes.Clearance);
                    Location outB = Wyes.AlongRoute(graph, wye.MainB, wye.MainBOut, length + Wyes.Clearance);
                    Location exit = Fuel.Flat(graph.GetPosition(outA), toward) < Fuel.Flat(graph.GetPosition(outB), toward) ? outA : outB;
                    BodyToward exitBody = WaypointPose.ToBodyToward(exit.end);
                    List<JunctionTurn> exitTurns = Platforms.BuildBodyTurns(graph, exit, exitBody, length, null);
                    candidates.Add((exit, exitBody, exitTurns, $"Turning the train on the wye at {wye.Name}", "wye exit"));
                }
                else if (wye.Loop != null)
                {
                    Location exit = Wyes.AlongRoute(graph, wye.LoopEnd, wye.LoopExit, length + Wyes.Clearance);
                    BodyToward exitBody = WaypointPose.ToBodyToward(exit.end);
                    List<JunctionTurn> exitTurns = Platforms.BuildBodyTurns(graph, exit, exitBody, length, null);
                    candidates.Add((exit, exitBody, exitTurns, $"Turning the train round the loop at {wye.Name}", "loop exit"));
                }

                foreach (var c in candidates)
                {
                    if (PlanPose(loco, c.mark, arrivingEnd, c.body, c.turns, out OrderWaypoint planned, out float dist, out string msg))
                    {
                        if (dist <= maxDist)
                        {
                            Journal.Info($"Conductor: {loco.DisplayName} posed turn planned via {c.label} ({dist:0} m <= {maxDist:0} m): {planned}");
                            step = Turns.Pose(c.mark, frontEnd, c.body, c.note);
                            order = planned;
                            return true;
                        }
                        Journal.Info($"Conductor: {loco.DisplayName} posed turn via {c.label} rejected: route too long ({dist:0} m > {maxDist:0} m).");
                    }
                    else
                    {
                        Journal.Info($"Conductor: {loco.DisplayName} posed turn via {c.label} unavailable: {msg}");
                    }
                }
            }
            catch (Exception ex)
            {
                Journal.Warning($"Conductor: {loco.DisplayName} posed turn planning failed: {ex.Message}");
            }
            return false;
        }

        // Plans a posed OrderWaypoint with `preferredTurns` tried first (keeping the trailing consist
        // on the platform/main line even if a switch behind is currently lined to a spur), falling
        // back to Railroader's default PosedWaypoint.Plan.
        private static bool PlanPose(BaseLocomotive loco, Location mark, WaypointEnd arrivingEnd, BodyToward bodyToward,
            List<JunctionTurn> preferredTurns, out OrderWaypoint order, out float routeDistance, out string message)
        {
            order = default;
            routeDistance = 0f;
            message = null;
            LogRouteRefusals.Suppress = true;
            try
            {
                Graph graph = Graph.Shared;
                List<Car> cars = loco.EnumerateCoupled().ToList();
                float length = AutoEngineerPlanner.CalculateTotalLength(cars);
                bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
                if (preferredTurns != null && preferredTurns.Count > 0)
                {
                    Location start = WaypointPose.IntoBody(mark, bodyToward);
                    var recorded = new List<JunctionTurn>();
                    PlacementResult placement = TrackPlacement.Walk(graph, start, length, preferredTurns, null, recorded);
                    if (placement.IsComplete)
                    {
                        OrderWaypoint candidate = PosedWaypoint.FromPlacement(mark, arrivingEnd, bodyToward, placement, recorded);
                        if (AutoEngineerPlanner.TryPlanRoute(loco, cars, length, forward, candidate, graph,
                                out _, out _, out message, out routeDistance, out _))
                        {
                            order = candidate;
                            return true;
                        }
                    }
                }
                PlacementPlan pp = PosedWaypoint.Plan(loco, graph, mark, null, arrivingEnd, bodyToward, preferredTurns);
                message = pp.Message;
                routeDistance = pp.RouteDistance;
                if (pp.IsPlanned && pp.Waypoint.HasValue)
                {
                    order = pp.Waypoint.Value;
                    return true;
                }
                return false;
            }
            finally
            {
                LogRouteRefusals.Suppress = false;
            }
        }

        // Through switches, into wye tails and up to coaches at yard speed.
        private static int TurnMph(Plan plan) => Math.Min(10, plan.SpeedMph);
        // Through wyes and around trains: the Turn Speed setting.
        private static int MoveMph(Plan plan) => Math.Min(plan.TurnSpeedMph, plan.SpeedMph);

        // A "via" waypoint only steers the train through the right switch (halfway along a wye leg, or
        // along the far track of a run-around). The train doesn't stop there: within this many meters of
        // it, the next move is given and the train runs straight on.
        private const float ViaReach = 30f;

        private static bool IsMove(string step) => StepKind(step) == "go" || StepKind(step) == "via" || StepKind(step) == "couple" || StepKind(step) == "pose";

        private static bool NearVia(BaseLocomotive loco, string step)
        {
            string[] p = step.Split(Turns.Sep);
            Graph graph = Graph.Shared;
            Vector3 via = graph.GetPosition(graph.ResolveLocationString(p[1]));
            List<Car> train = loco.EnumerateCoupled().ToList();
            Vector3 a = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 b = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            return Mathf.Min(Fuel.Flat(a, via), Fuel.Flat(b, via)) < ViaReach;
        }

        // How often a held turn move is tried again, and a move under way checked for a detour, in game seconds.
        private const double TurnRetry = 20, TurnRecheck = 10;

        private void Turning(BaseLocomotive loco, Plan plan, AutoEngineerOrdersHelper ae, List<Station> route)
        {
            string[] steps = plan.TurnMoves;
            int current = plan.TurnStep;
            double now = TimeWeather.Now.TotalSeconds;
            if (plan.TurnHold)
            {
                if (current < steps.Length && now - plan.Since >= TurnRetry)
                    IssueStep(loco, plan, steps[current]);
                return;
            }
            // Something moved into the way after the move began: the Auto Engineer would go round by
            // reversing (through the wye's tail, say), which spoils the turn. Stop and wait instead.
            if (current < steps.Length && IsMove(steps[current]) && StepKind(steps[current]) != "pose" && ae.Orders.Waypoint.HasValue && now - plan.TurnChecked >= TurnRecheck)
            {
                plan.TurnChecked = now;
                if (!StraightRoute(loco, steps[current], out string why))
                {
                    ae.ClearWaypoint();
                    Hold(loco, plan, why);
                    return;
                }
            }
            if (current + 1 < steps.Length && StepKind(steps[current]) == "via" && IsMove(steps[current + 1]) && !loco.IsStopped(2f))
            {
                bool near;
                try { near = NearVia(loco, steps[current]); }
                catch (Exception) { near = false; }
                if (near)
                {
                    plan.TurnStep = current + 1;
                    plan.Tries = 0;
                    IssueStep(loco, plan, steps[current + 1]);
                    return;
                }
            }
            if (!loco.IsStopped(2f) || ae.Orders.Waypoint.HasValue)
                return;
            if (current < steps.Length)
            {
                string problem = FinishStep(loco, plan, steps[current]);
                if (problem == "")
                    return;
                if (problem != null)
                {
                    End(loco, "Stopped while turning: " + problem);
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} stopped while turning: {problem}");
                    return;
                }
            }
            int next = current + 1;
            if (next < steps.Length)
            {
                if (StepKind(steps[next]) == "replan" || StepKind(steps[next]) == "again")
                {
                    // "replan": in a passing siding now, plan the turn again from here. "again": the whole
                    // train has been through the wye; now turn the engine (finding a siding if need be).
                    plan.TurnMoves = null;
                    plan.Parked = StepKind(steps[next]) == "replan";
                    plan.Turned = false;
                    plan.TurnPending = true;
                    if (plan.LayingUp)
                        StartLayover(loco, plan, route.FirstOrDefault(s => s.Id == plan.Station)?.Stop ?? StationStop(plan), skipRefuel: true, skipTurn: false);
                    else if (plan.TurnBeforeBoard)
                        TryTurnBeforeBoard(loco, plan, route);
                    else
                        Leave(loco, plan, route);
                    return;
                }
                plan.TurnStep = next;
                plan.Tries = 0;
                IssueStep(loco, plan, steps[next]);
                return;
            }
            plan.TurnMoves = null;
            PassengerStop after = NextForLayup(plan, route, route.FirstOrDefault(s => s.Id == plan.Station)?.Stop ?? StationStop(plan)) ?? Next(plan, route, plan.Station);
            Location? platform = after != null ? Platform(after, loco) : null;
            if (platform != null)
            {
                Vector3 toward = Graph.Shared.GetPosition(platform.Value);
                bool facing = Fuel.Flat(Graph.Shared.GetPosition(loco.LocationF), toward) < Fuel.Flat(Graph.Shared.GetPosition(loco.LocationR), toward);
                Journal.Info($"Conductor: {loco.DisplayName} turn done; engine {(facing ? "faces" : "does NOT face")} {after.DisplayName}.");
            }
            if (plan.LayingUp)
            {
                PassengerStop here = route.FirstOrDefault(s => s.Id == plan.Station)?.Stop ?? StationStop(plan);
                StartLayover(loco, plan, here, skipRefuel: true, skipTurn: true);
                return;
            }
            if (plan.TurnBeforeBoard)
            {
                PassengerStop here = route.FirstOrDefault(s => s.Id == plan.Station)?.Stop;
                if (here != null)
                {
                    if (AtStation(loco, here))
                        Arrive(loco, plan, here);
                    else
                        Head(loco, plan, here);
                    return;
                }
                plan.TurnBeforeBoard = false;
            }
            Leave(loco, plan, route);
        }

        private static string StepKind(string step) => step.IndexOf(Turns.Sep) < 0 ? (step == "replan" || step == "again" ? step : "go") : step.Substring(0, step.IndexOf(Turns.Sep));

        // Starts a turn step: a move, a posed turn, a coupling, a cut, or brakes off.
        private static void IssueStep(BaseLocomotive loco, Plan plan, string step, OrderWaypoint? preplanned = null)
        {
            plan.Since = TimeWeather.Now.TotalSeconds;
            string[] p = step.Split(Turns.Sep);
            string kind = StepKind(step);
            if (IsMove(step) && kind != "pose" && !StraightRoute(loco, step, out string why))
            {
                Hold(loco, plan, why);
                return;
            }
            if (kind == "pose")
            {
                OrderWaypoint poseOrder;
                if (preplanned.HasValue)
                {
                    poseOrder = preplanned.Value;
                }
                else
                {
                    Location mark = Graph.Shared.ResolveLocationString(p[1]);
                    ConsistEnd front = PosedWaypoint.FrontEnd(loco);
                    ConsistEnd wantEnd = p[2] == "R" ? (front == ConsistEnd.A ? ConsistEnd.B : ConsistEnd.A) : front;
                    WaypointEnd arrivingEnd = PosedWaypoint.ToWaypointEnd(wantEnd);
                    BodyToward bodyToward = p[3] == "A" ? BodyToward.SegmentEndA : BodyToward.SegmentEndB;
                    float length = AutoEngineerPlanner.CalculateTotalLength(loco.EnumerateCoupled().ToList());
                    List<JunctionTurn> preferred = Platforms.BuildBodyTurns(Graph.Shared, mark, bodyToward, length, null);
                    if (!PlanPose(loco, mark, arrivingEnd, bodyToward, preferred, out poseOrder, out _, out string msg))
                    {
                        if (msg != null && msg.IndexOf("Already positioned", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            plan.TurnHold = false;
                            Journal.Info($"Conductor: {loco.DisplayName} already positioned at posed turn target {p[1]}; finishing turn.");
                            return;
                        }
                        Hold(loco, plan, string.IsNullOrEmpty(msg) ? "there's no way through." : msg.Replace(loco.DisplayName, "").Trim());
                        return;
                    }
                }
                if (plan.TurnHold)
                    Journal.Info($"Conductor: {loco.DisplayName} way is clear again.");
                plan.TurnHold = false;
                plan.TurnChecked = plan.Since;
                Journal.Info($"Conductor: {loco.DisplayName} turn step {plan.TurnStep + 1} of {plan.TurnMoves.Length}: {step}");
                Order(loco, plan, poseOrder, MoveMph(plan));
                if (p.Length > 4)
                    plan.Status = p[4];
                return;
            }
            if (plan.TurnHold)
                Journal.Info($"Conductor: {loco.DisplayName} way is clear again.");
            plan.TurnHold = false;
            plan.TurnChecked = plan.Since;
            Journal.Info($"Conductor: {loco.DisplayName} turn step {plan.TurnStep + 1} of {plan.TurnMoves.Length}: {step}");
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            switch (kind)
            {
                case "go":
                case "via":
                    // A bare location is a turn saved by an older version.
                    Order(loco, plan, new OrderWaypoint(p.Length > 1 ? p[1] : p[0], null), MoveMph(plan));
                    if (p.Length > 2)
                        plan.Status = p[2];
                    break;
                case "couple":
                    Order(loco, plan, new OrderWaypoint(p[1], p[2]), TurnMph(plan));
                    plan.Status = p[3];
                    break;
                case "cut":
                    Turns.CutCar(loco, p[1], p[2] == "loco");
                    plan.Status = p[3];
                    break;
                case "release":
                    Turns.Release(loco);
                    plan.Status = p[1];
                    break;
            }
        }

        private static void Hold(BaseLocomotive loco, Plan plan, string why)
        {
            if (!plan.TurnHold)
            {
                Journal.Info($"Conductor: {loco.DisplayName} holding turn step {plan.TurnStep + 1}: {why}");
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is waiting to turn: {why}");
            }
            plan.TurnHold = true;
            plan.Since = TimeWeather.Now.TotalSeconds;
            plan.Status = "Turning: waiting for the track to clear. " + why;
        }

        // Whether the Auto Engineer can make a turn move without reversing on the way. Its route search
        // counts reversing as free, so with the direct way blocked (cars on the main, another train) it
        // goes round by a wye's tail or a siding instead, which turns the train when it shouldn't.
        private static bool StraightRoute(BaseLocomotive loco, string step, out string why)
        {
            why = null;
            try
            {
                string[] p = step.Split(Turns.Sep);
                bool couple = StepKind(step) == "couple";
                string target = p.Length > 1 ? p[1] : p[0];
                var waypoint = new OrderWaypoint(target, couple ? p[2] : null);
                var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                List<Car> cars = loco.EnumerateCoupled().ToList();
                float length = AutoEngineerPlanner.CalculateTotalLength(cars);
                if (!AutoEngineerPlanner.TryPlanRoute(loco, cars, length, ae.Orders.Forward, waypoint, Graph.Shared,
                        out _, out List<RouteSearch.Step> route, out string message, out _, out _))
                {
                    why = string.IsNullOrEmpty(message) ? "there's no way through." : message.Replace(loco.DisplayName, "").Trim();
                    return false;
                }
                // Some moves reverse by design (pull past a switch, then back into the leg). Only a reversal
                // the empty-track route doesn't make is a detour round something in the way.
                int withCars = Reversals(route), clear = withCars;
                bool stopped = loco.IsStopped();
                bool fwd = stopped ? ae.Orders.Forward : loco.velocity >= 0f;
                Location start;
                ConsistEnd startEnd;
                if (loco.EndToLogical(fwd ? Car.End.F : Car.End.R) == Car.LogicalEnd.A)
                {
                    start = loco.EnumerateCoupled().First().WheelBoundsA;
                    startEnd = ConsistEnd.A;
                }
                else
                {
                    start = loco.EnumerateCoupled(Car.LogicalEnd.B).First().WheelBoundsB.Flipped();
                    startEnd = ConsistEnd.B;
                }
                var free = new List<RouteSearch.Step>();
                Location end = Graph.Shared.ResolveLocationString(target);
                // "Clear track" means no other cars, but the train's own coaches, left standing while
                // the engine turns, are still there: an engine can't run through them, so a route
                // that would isn't the direct way.
                HashSet<Car> ignore = OthersThanOwnCoaches(loco, new Plan(loco), out HashSet<Car> ownCoaches);
                // With car checking on, the search needs both sets: the cars it may pass through
                // (everything else) and the ones it can't (the coaches).
                if (Graph.Shared.FindRoute(start, end, HeuristicCosts.AutoEngineer, free, out _, ownCoaches != null, length, 0f, 5000,
                        ignore, ownCoaches ?? new HashSet<Car>(), null, false, startEnd))
                    clear = Reversals(free);
                if (withCars > clear)
                {
                    why = "the direct way is blocked, and it would have to back up on the way.";
                    Journal.Info($"Conductor: {loco.DisplayName} route to {target} reverses {withCars}x, {clear}x on clear track. With cars: {Describe(route)} / clear: {Describe(free)}");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                // Can't tell: go ahead as before.
                Journal.Warning($"Conductor: couldn't check the route for {loco.DisplayName}: {ex.Message}");
                return true;
            }
        }

        // Every car except the train's own coaches, when the engine is cut off from them for a turn
        // (found from the car the turn couples back onto); null when they're still coupled.
        private static HashSet<Car> OthersThanOwnCoaches(BaseLocomotive loco, Plan plan, out HashSet<Car> own)
        {
            own = null;
            string coachId = plan.TurnMoves.Where(m => StepKind(m) == "couple").Select(m => m.Split(Turns.Sep))
                .Where(p => p.Length > 2).Select(p => p[2]).LastOrDefault();
            if (string.IsNullOrEmpty(coachId) || !TrainController.Shared.TryGetCarForId(coachId, out Car coach))
                return null;
            var mine = new HashSet<Car>(loco.EnumerateCoupled());
            if (mine.Contains(coach))
                return null;
            own = new HashSet<Car>(coach.EnumerateCoupled());
            HashSet<Car> coaches = own;
            return new HashSet<Car>(TrainController.Shared.Cars.Where(c => c != null && !coaches.Contains(c)));
        }

        // Changes of direction along a route, not counting one right at the start (setting back after a stop).
        private static int Reversals(List<RouteSearch.Step> route)
        {
            int n = 0;
            ConsistEnd? lead = null;
            float gone = 0f;
            foreach (RouteSearch.Step s in route)
            {
                if (lead.HasValue && s.LeadingEnd != lead.Value && gone > 2f)
                    n++;
                lead = s.LeadingEnd;
                gone += Mathf.Abs(s.Distance);
            }
            return n;
        }

        private static string Describe(List<RouteSearch.Step> route) =>
            string.Join(" ", route.Select(s => $"{s.Location.segment?.id}:{s.LeadingEnd}:{s.Distance:0}"));

        // Whether a step is done: null when it is, "" to wait, otherwise what went wrong.
        private static string FinishStep(BaseLocomotive loco, Plan plan, string step)
        {
            string[] p = step.Split(Turns.Sep);
            switch (StepKind(step))
            {
                case "couple":
                    Car car = loco.EnumerateCoupled().FirstOrDefault(c => c.id == p[2]);
                    if (car != null)
                    {
                        Turns.ConnectAir(car);
                        Turns.UpdateCars(loco);
                        return null;
                    }
                    if (++plan.Tries <= 1)
                    {
                        IssueStep(loco, plan, step);
                        return "";
                    }
                    string name = TrainController.Shared.TryGetCarForId(p[2], out Car target) ? target.DisplayName : "the train";
                    return $"couldn't couple to {name}. Its coaches are standing with their handbrakes on.";
                case "cut":
                    // Give the Auto Engineer a moment to see the shorter train.
                    return TimeWeather.Now.TotalSeconds - plan.Since < 3 ? "" : null;
                case "pose":
                    try
                    {
                        Graph graph = Graph.Shared;
                        Vector3 targetPos = graph.GetPosition(graph.ResolveLocationString(p[1]));
                        ConsistEnd front = PosedWaypoint.FrontEnd(loco);
                        ConsistEnd wantEnd = p[2] == "R" ? (front == ConsistEnd.A ? ConsistEnd.B : ConsistEnd.A) : front;
                        Car.LogicalEnd logEnd = wantEnd == ConsistEnd.A ? Car.LogicalEnd.A : Car.LogicalEnd.B;
                        Car leadCar = loco.EnumerateCoupled(logEnd).First();
                        Vector3 leadPos = graph.GetPosition(leadCar.LocationFor(logEnd));
                        if (Fuel.Flat(leadPos, targetPos) < 8f)
                            return null;
                        Journal.Warning($"Conductor: {loco.DisplayName} posed turn stopped {Fuel.Flat(leadPos, targetPos):0.0} m short of {p[1]} (try {plan.Tries + 1}).");
                        if (++plan.Tries <= 2)
                        {
                            IssueStep(loco, plan, step);
                            return "";
                        }
                        return "couldn't finish turning on the wye. Check the switches and track ahead.";
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                default:
                    return null;
            }
        }

        // Off to park for the night, or staying put at the station.
        private static void StartLayover(BaseLocomotive loco, Plan plan, PassengerStop stop, bool skipRefuel = false, bool skipTurn = false)
        {
            if (!skipRefuel && plan.RefuelBeforeLayup && stop != null)
            {
                CarLoadTargetLoader fuel = FuelNeeded(loco, plan, null, 0.95f);
                if (fuel != null)
                {
                    plan.Station = stop.identifier;
                    plan.LayingUp = true;
                    plan.OpposeReady = false;
                    plan.OpposeClearedAt = "";
                    plan.FuelPurpose = FuelPurposeBeforeLayup;
                    Journal.Info($"Conductor: {loco.DisplayName} topping up fuel before laying up for the night.");
                    GoFuel(loco, plan, fuel, 95);
                    return;
                }
            }
            if (stop != null)
                plan.Station = stop.identifier;
            plan.LayingUp = true;
            plan.OpposeReady = false;
            plan.OpposeClearedAt = "";

            if (WaypointQueueGuard.HasPlusApi && !string.IsNullOrEmpty(plan.LayupRouteId))
            {
                plan.Phase = Phase.Layover;
                plan.ParkedUp = true;
                plan.ParkSpot = "";
                plan.ParkedAt = "via Waypoint Queue Plus route";
                plan.Since = TimeWeather.Now.TotalSeconds;
                plan.Status = "Running layup route in Waypoint Queue Plus";
                if (WaypointQueueGuard.StartRouteForConductor(loco, plan.LayupRouteId, resumeWhenDone: true))
                {
                    Journal.Info($"Conductor: {loco.DisplayName} handed off to Waypoint Queue Plus layup route {plan.LayupRouteId}.");
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is running its Waypoint Queue Plus layup route until {ResumeText(plan)}.");
                    return;
                }
                plan.ParkedUp = false;
            }

            List<Station> route = Route(plan);
            string where = "where it stands";
            BodyToward bodyToward = BodyToward.Unspecified;
            HashSet<TrackSegment> trackSegs = null;
            Location? spot = stop != null ? Layover.FindSpot(loco, stop, out where, out bodyToward, out trackSegs) : null;
            if (spot.HasValue)
            {
                if (TryPlanPosedLayover(loco, plan, stop, route, spot.Value, bodyToward, trackSegs, out OrderWaypoint posedOrder, out bool alreadyPositioned, out bool turnsOnWay))
                {
                    plan.Phase = Phase.Layover;
                    plan.Since = TimeWeather.Now.TotalSeconds;
                    plan.ParkedAt = where;
                    if (alreadyPositioned)
                    {
                        plan.ParkedUp = true;
                        plan.ParkSpot = "";
                        plan.Status = $"Laid up {where} until {ResumeText(plan)}";
                        Journal.Info($"Conductor: {loco.DisplayName} already parked {where} facing ready for morning service.");
                        Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is done for the night and laid up {where} until {ResumeText(plan)}.");
                        return;
                    }
                    plan.ParkedUp = false;
                    plan.ParkSpot = Graph.LocationToString(spot.Value);
                    Order(loco, plan, posedOrder, plan.SpeedMph);
                    plan.Status = turnsOnWay ? $"Turning and going to park for the night {where}" : $"Going to park for the night {where}";
                    Journal.Info($"Conductor: {loco.DisplayName} laying up for the night {where}{(turnsOnWay ? " (turning on the way)" : "")}.");
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is done for the night and will lay up {where} until {ResumeText(plan)}.");
                    return;
                }
                // Whole-train posed layover wasn't available (e.g. train too long for the wye tail,
                // or pushing): turn first at the local wye, then park in the turned orientation.
                if (!skipTurn && plan.TurnOnWyes && stop != null && NeedsEndTurn(loco, plan, stop, route, ignoreLayingUp: true)
                    && OtherTurningAt(loco, stop.identifier) == null)
                {
                    PassengerStop next = NextForLayup(plan, route, stop);
                    if (next != null)
                    {
                        plan.TurnBeforeBoard = false;
                        plan.Turned = true;
                        string note = StartTurn(loco, plan, next, out _);
                        if (note == null)
                        {
                            Journal.Info($"Conductor: {loco.DisplayName} turning at {stop.DisplayName} before laying up {where}.");
                            return;
                        }
                    }
                }
            }
            else if (!skipTurn && plan.TurnOnWyes && stop != null && NeedsEndTurn(loco, plan, stop, route, ignoreLayingUp: true)
                && OtherTurningAt(loco, stop.identifier) == null)
            {
                PassengerStop next = NextForLayup(plan, route, stop);
                if (next != null)
                {
                    plan.TurnBeforeBoard = false;
                    plan.Turned = true;
                    string note = StartTurn(loco, plan, next, out _);
                    if (note == null)
                    {
                        Journal.Info($"Conductor: {loco.DisplayName} turning at {stop.DisplayName} before laying up for the night.");
                        return;
                    }
                }
            }

            plan.Phase = Phase.Layover;
            plan.ParkedUp = false;
            plan.Since = TimeWeather.Now.TotalSeconds;
            plan.ParkedAt = where;
            if (spot.HasValue)
            {
                plan.ParkSpot = Graph.LocationToString(spot.Value);
                Send(loco, plan, spot.Value);
            }
            else if (stop != null && !AtStation(loco, stop))
            {
                Location? backToStop = Platform(stop, loco);
                if (backToStop.HasValue)
                {
                    plan.ParkSpot = Graph.LocationToString(backToStop.Value);
                    Send(loco, plan, backToStop.Value);
                }
                else
                {
                    plan.ParkSpot = "";
                    plan.ParkedUp = true;
                }
            }
            else
            {
                plan.ParkSpot = "";
                plan.ParkedUp = true;
            }
            plan.Status = plan.ParkedUp ? $"Laid up {where} until {ResumeText(plan)}" : $"Going to park for the night {where}";
            Journal.Info($"Conductor: {loco.DisplayName} laying up for the night {where}.");
            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is done for the night and will lay up {where} until {ResumeText(plan)}.");
        }

        // Issues a layover parking waypoint, using a posed waypoint when Turn on Wyes is enabled so
        // the train parks facing the right way for morning service (and won't un-turn through a wye).
        private static void IssueLayoverWaypoint(BaseLocomotive loco, Plan plan, PassengerStop stop, List<Station> route,
            Location spot, BodyToward bodyToward, HashSet<TrackSegment> trackSegs, string where)
        {
            if (TryPlanPosedLayover(loco, plan, stop, route, spot, bodyToward, trackSegs, out OrderWaypoint posedOrder, out bool alreadyPositioned, out bool turnsOnWay))
            {
                if (alreadyPositioned)
                {
                    plan.ParkedUp = true;
                    plan.ParkSpot = "";
                    plan.Status = $"Laid up {where} until {ResumeText(plan)}";
                    return;
                }
                Order(loco, plan, posedOrder, plan.SpeedMph);
                plan.Status = turnsOnWay ? $"Turning and going to park for the night {where}" : $"Going to park for the night {where}";
                return;
            }
            Send(loco, plan, spot);
            plan.Status = $"Going to park for the night {where}";
        }

        // Plans a posed waypoint onto the overnight parking spot so that when the train wakes up and
        // heads to `stop` in the morning, the engine leads and faces the next station on the run.
        private static bool TryPlanPosedLayover(BaseLocomotive loco, Plan plan, PassengerStop stop, List<Station> route,
            Location spot, BodyToward bodyToward, HashSet<TrackSegment> trackSegs,
            out OrderWaypoint posedOrder, out bool alreadyPositioned, out bool turnsOnWay)
        {
            posedOrder = default;
            alreadyPositioned = false;
            turnsOnWay = false;
            if (!plan.TurnOnWyes || stop == null || bodyToward == BodyToward.Unspecified || !FrontOutermost(loco))
                return false;
            PassengerStop next = NextForLayup(plan, route, stop);
            if (next == null)
                return false;
            try
            {
                Graph graph = Graph.Shared;
                List<Car> train = loco.EnumerateCoupled().ToList();
                float length = AutoEngineerPlanner.CalculateTotalLength(train);
                bool? wantFrontAtSpot = DesiredLayoverEnd(graph, loco, plan, stop, next, spot, bodyToward, trackSegs, length);
                if (!wantFrontAtSpot.HasValue)
                    return false;
                ConsistEnd front = PosedWaypoint.FrontEnd(loco);
                ConsistEnd wantEnd = wantFrontAtSpot.Value ? front : (front == ConsistEnd.A ? ConsistEnd.B : ConsistEnd.A);
                WaypointEnd arrivingEnd = PosedWaypoint.ToWaypointEnd(wantEnd);

                float plainDist = 0f;
                bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
                LogRouteRefusals.Suppress = true;
                try
                {
                    AutoEngineerPlanner.TryPlanRoute(loco, train, length, forward,
                        new OrderWaypoint(Graph.LocationToString(spot), null), graph,
                        out _, out _, out _, out plainDist, out _);
                }
                finally
                {
                    LogRouteRefusals.Suppress = false;
                }

                Vector3 locoPos = graph.GetPosition(loco.LocationF);
                Vector3 spotPos = graph.GetPosition(spot);
                Wye nearWye = Wyes.All()
                    .Where(w => w.StopId == stop.identifier || Fuel.Flat(w.Center, spotPos) < 1500f)
                    .OrderBy(w => Fuel.Flat(w.Center, locoPos))
                    .FirstOrDefault();
                float maxDist;
                if (nearWye != null)
                {
                    float wyeExtra = nearWye.Loop != null ? Mathf.Max(nearWye.Size, nearWye.LoopLength) : nearWye.Size + 2f * length;
                    maxDist = Mathf.Max(plainDist + 2500f, Fuel.Flat(locoPos, nearWye.Center) + Fuel.Flat(nearWye.Center, spotPos) + wyeExtra + 2500f);
                }
                else
                {
                    // No local wye: preserve orientation if directly reachable, don't detour miles away.
                    maxDist = plainDist > 0f ? plainDist + 500f : 3000f;
                }

                List<JunctionTurn> preferred = Platforms.BuildBodyTurns(graph, spot, bodyToward, length, trackSegs);
                if (!PlanPose(loco, spot, arrivingEnd, bodyToward, preferred, out OrderWaypoint planned, out float poseDist, out string msg))
                {
                    if (msg != null && msg.IndexOf("Already positioned", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        alreadyPositioned = true;
                        return true;
                    }
                    Journal.Info($"Conductor: {loco.DisplayName} posed layover unavailable: {msg}");
                    return false;
                }
                if (poseDist > maxDist)
                {
                    Journal.Info($"Conductor: {loco.DisplayName} posed layover rejected: route too long ({poseDist:0} m > {maxDist:0} m).");
                    return false;
                }
                turnsOnWay = plainDist > 0f && poseDist > plainDist + 100f;
                posedOrder = planned;
                Journal.Info($"Conductor: {loco.DisplayName} posed layover planned ({poseDist:0} m <= {maxDist:0} m, plain {plainDist:0} m, frontAtSpot {wantFrontAtSpot.Value}): {planned}");
                return true;
            }
            catch (Exception ex)
            {
                Journal.Warning($"Conductor: {loco.DisplayName} posed layover planning failed: {ex.Message}");
                return false;
            }
        }

        // Simulates the morning move from the parked consist `[onMark .. atFarEnd]` to `startStop` to
        // determine whether the locomotive's front end should be placed at `spot` (`true`) or at the
        // opposite end of the parked consist (`false`) so the engine leads facing `nextStop` in the morning.
        private static bool? DesiredLayoverEnd(Graph graph, BaseLocomotive loco, Plan plan,
            PassengerStop startStop, PassengerStop nextStop, Location spot, BodyToward bodyToward,
            HashSet<TrackSegment> trackSegs, float length)
        {
            TrackSegment.End bodySide = WaypointPose.ToSegmentEnd(bodyToward);
            List<JunctionTurn> preferred = Platforms.BuildBodyTurns(graph, spot, bodyToward, length, trackSegs);
            Location intoBody = WaypointPose.IntoBody(spot, bodySide);
            PlacementResult placement = TrackPlacement.Walk(graph, intoBody, length, preferred, null, null);
            if (!placement.IsComplete)
                placement = TrackPlacement.Walk(graph, intoBody, length, null, null, null);
            if (!placement.IsComplete)
                return null;

            Location startPlat;
            Vector3 departDir;
            if (Platforms.TryDepartingSpot(startStop, nextStop, loco, plan.PreferSidings, plan.TrackFor(startStop.identifier),
                ConsistEnd.A, out Location platMark, out BodyToward platBody, out _, out _))
            {
                startPlat = platMark;
                Vector3 markPos = graph.GetPosition(platMark);
                Vector3 bodyPos = graph.GetPosition(graph.LocationByMoving(WaypointPose.IntoBody(platMark, platBody), 5f, false, true));
                departDir = markPos - bodyPos;
            }
            else
            {
                Location? fallback = Platform(startStop, loco);
                if (!fallback.HasValue)
                    return null;
                startPlat = fallback.Value;
                departDir = Center(nextStop) - Center(startStop);
            }
            departDir.y = 0f;
            if (departDir.sqrMagnitude < 1e-4f)
                return null;

            // Hypothetical consist with ConsistEnd.A at `spot` (`onMark`) and ConsistEnd.B at `placement.FarEnd`.
            Location onMark = spot.WithEnd(bodySide);
            Location atFarEnd = placement.FarEnd;
            var stepsA = new List<RouteSearch.Step>();
            var stepsB = new List<RouteSearch.Step>();
            bool okA = graph.FindRoute(onMark, startPlat, HeuristicCosts.AutoEngineer, stepsA, out _, false, length, 0f, 5000, null, null, null, false, ConsistEnd.A) && stepsA.Count >= 2;
            bool okB = graph.FindRoute(atFarEnd, startPlat, HeuristicCosts.AutoEngineer, stepsB, out _, false, length, 0f, 5000, null, null, null, false, ConsistEnd.B) && stepsB.Count >= 2;
            if (!okA && !okB)
                return null;
            List<RouteSearch.Step> chosen;
            if (okA && okB)
                chosen = stepsA.Sum(s => Mathf.Abs(s.Distance)) <= stepsB.Sum(s => Mathf.Abs(s.Distance)) ? stepsA : stepsB;
            else
                chosen = okA ? stepsA : stepsB;

            RouteSearch.Step last = chosen[chosen.Count - 1];
            Vector3 arrivalDir = Vector3.zero;
            for (int j = chosen.Count - 2; j >= 0; j--)
            {
                if (chosen[j].LeadingEnd != last.LeadingEnd)
                    break;
                Vector3 diff = last.Position - chosen[j].Position;
                diff.y = 0f;
                if (diff.sqrMagnitude > 0.25f)
                {
                    arrivalDir = diff;
                    break;
                }
            }
            if (arrivalDir.sqrMagnitude < 1e-4f)
                return null;
            float dot = arrivalDir.x * departDir.x + arrivalDir.z * departDir.z;
            if (Mathf.Abs(dot) < 1e-3f)
                return null;
            // If dot > 0, `last.LeadingEnd` arrives facing `departDir` (so it must be the locomotive front);
            // otherwise `last.LeadingEnd.Flipped()` arrives facing `departDir`.
            ConsistEnd frontEnd = dot > 0f ? last.LeadingEnd : last.LeadingEnd.Flipped();
            return frontEnd == ConsistEnd.A;
        }

        // Parked for the night; in the morning, back to the station to pick up passengers.
        private void LaidUp(BaseLocomotive loco, Plan plan, AutoEngineerOrdersHelper ae, List<Station> route)
        {
            if (!plan.ParkedUp)
            {
                if (ae.Orders.Waypoint.HasValue && TryBypassBlocker(loco, ae))
                    return;
                if (ae.Orders.Waypoint.HasValue && loco.IsStopped(2f))
                {
                    double now = TimeWeather.Now.TotalSeconds;
                    if (!_layoverBlocked.TryGetValue(loco.id, out double blockedAt))
                        _layoverBlocked[loco.id] = blockedAt = now;
                    // Blocked on the way into a repair track or siding (e.g. another train on the
                    // yard lead): back out and pick an alternate unblocked spot instead of sitting
                    // frozen fouling the main-line switch.
                    if (now - blockedAt > 60.0)
                    {
                        _layoverBlocked.Remove(loco.id);
                        PassengerStop stop = StationStop(plan) ?? (route.Count > 0 ? route[0].Stop : null);
                        string wasWhere = plan.ParkedAt;
                        string altWhere = null;
                        BodyToward altBody = BodyToward.Unspecified;
                        HashSet<TrackSegment> altSegs = null;
                        Location? alt = stop != null ? Layover.FindSpot(loco, stop, out altWhere, out altBody, out altSegs, excludeSpot: plan.ParkSpot) : null;
                        if (alt.HasValue)
                        {
                            plan.ParkSpot = Graph.LocationToString(alt.Value);
                            plan.ParkedAt = altWhere;
                            IssueLayoverWaypoint(loco, plan, stop, route, alt.Value, altBody, altSegs, altWhere);
                            Journal.Info($"Conductor: {loco.DisplayName} blocked heading to {wasWhere}; parking {altWhere} instead.");
                            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} couldn't get into {wasWhere} (blocked); parking {altWhere} instead.");
                            return;
                        }
                        Location? backToStop = stop != null && !AtStation(loco, stop) ? Platform(stop, loco) : null;
                        if (backToStop.HasValue)
                        {
                            plan.ParkSpot = Graph.LocationToString(backToStop.Value);
                            plan.ParkedAt = "at " + stop.DisplayName;
                            Send(loco, plan, backToStop.Value);
                            plan.Status = $"Going to park for the night at {stop.DisplayName}";
                            Journal.Info($"Conductor: {loco.DisplayName} blocked heading to {wasWhere}; returning to park at {stop.DisplayName}.");
                            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} couldn't get into {wasWhere} (blocked); parking at {stop.DisplayName} instead.");
                            return;
                        }
                    }
                    return;
                }
                _layoverBlocked.Remove(loco.id);
                if (!loco.IsStopped(2f) || ae.Orders.Waypoint.HasValue)
                    return;
                plan.ParkedUp = true;
            }
            string until = null;
            if (plan.Timetable ? TimetableLaidUp(plan, out until) : Layover.IsNight(plan))
            {
                plan.Status = $"Laid up {plan.ParkedAt} until {until ?? Layover.Clock(plan.ResumeMinutes)}";
                return;
            }
            // If both opposing trains wound up laid up at the same end station (e.g. both at Dillsboro
            // for Sylva), stagger morning wakeup so the first train pulls into the station, turns, and
            // departs before the second train enters — keeping them separated at opposite ends.
            if (!plan.Timetable && !string.IsNullOrEmpty(plan.OpposeId))
            {
                BaseLocomotive other = FindLocomotive(plan.OpposeId);
                if (other != null && other != loco)
                {
                    var otherPlan = new Plan(other);
                    if (otherPlan.Running && otherPlan.OpposeId == loco.id && !otherPlan.Timetable
                        && otherPlan.Station == plan.Station && !string.IsNullOrEmpty(plan.Station))
                    {
                        bool otherGoesFirst = otherPlan.Phase != Phase.Layover
                            || string.CompareOrdinal(other.id, loco.id) < 0;
                        if (otherGoesFirst)
                        {
                            plan.Status = $"Laid up {plan.ParkedAt}: waiting for {other.DisplayName} to clear {Name(route, plan.Station)}";
                            return;
                        }
                    }
                }
            }
            plan.LayingUp = false;
            plan.ParkedUp = false;
            plan.ParkSpot = "";

            if (WaypointQueueGuard.HasPlusApi && !string.IsNullOrEmpty(plan.StartupRouteId))
            {
                plan.Phase = Phase.AtStation;
                plan.Status = "Running startup route in Waypoint Queue Plus";
                if (WaypointQueueGuard.StartRouteForConductor(loco, plan.StartupRouteId, resumeWhenDone: true))
                {
                    Journal.Info($"Conductor: {loco.DisplayName} handed off to Waypoint Queue Plus startup route {plan.StartupRouteId}.");
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is running its Waypoint Queue Plus startup route to begin the day's service.");
                    return;
                }
            }

            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is starting the day's service.");
            Station station = route.FirstOrDefault(s => s.Id == plan.Station);
            PassengerStop startStop = station != null ? station.Stop : route[plan.Direction > 0 ? 0 : route.Count - 1].Stop;
            int si = route.FindIndex(s => s.Id == startStop.identifier);
            if (!plan.Timetable && (si == 0 || si == route.Count - 1))
                plan.Direction = si == 0 ? -1 : 1;
            Head(loco, plan, startStop);
        }

        // Every few seconds while running on a waypoint: if another train/car is blocking our
        // stale cached Auto Engineer route ahead (e.g. an MOW train that backed into a siding area
        // and stopped on our track) and a clear bypass route exists around it via an open parallel
        // track, force the Auto Engineer to rebuild its route smoothly onto the open track.
        private static readonly System.Reflection.MethodInfo RebuildRouteMethod =
            HarmonyLib.AccessTools.Method(typeof(AutoEngineerPlanner), "UpdateWaypointRouteIfNeeded", new[] { typeof(bool), typeof(float) });

        private bool TryBypassBlocker(BaseLocomotive loco, AutoEngineerOrdersHelper ae)
        {
            if (!ae.Orders.Waypoint.HasValue || loco.AutoEngineerPlanner == null)
                return false;
            float now = Time.realtimeSinceStartup;
            if (_bypassAt.TryGetValue(loco.id, out float rebuiltAt) && now - rebuiltAt < 15f)
                return false;
            if (_bypassCheck.TryGetValue(loco.id, out float lastCheck) && now - lastCheck < LookEvery)
                return false;
            _bypassCheck[loco.id] = now;
            if (!Meets.HasBypassRoute(loco, ae.Orders.Waypoint.Value, out string blocker))
                return false;
            _bypassAt[loco.id] = now;
            Journal.Info($"Conductor: {loco.DisplayName}'s cached route is blocked by {blocker}; rerouting around it.");
            if (RebuildRouteMethod != null)
            {
                RebuildRouteMethod.Invoke(loco.AutoEngineerPlanner, new object[] { true, 0f });
            }
            else
            {
                OrderWaypoint wpt = ae.Orders.Waypoint.Value;
                int mph = ae.Orders.MaxSpeedMph;
                ae.ClearWaypoint();
                HarmonyLib.AccessTools.Method(typeof(AutoEngineerPlanner), "ClearRoute")?.Invoke(loco.AutoEngineerPlanner, null);
                ae.SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, wpt);
            }
            return true;
        }

        // Every few seconds on the way to a station: a train coming the other way? Then into a passing
        // siding to wait for it. True when a meet has started.
        private bool LookAhead(BaseLocomotive loco, Plan plan)
        {
            float now = Time.realtimeSinceStartup;
            if (_lookedAhead.TryGetValue(loco.id, out float last) && now - last < LookEvery)
                return false;
            _lookedAhead[loco.id] = now;
            Meet meet = Meets.Find(loco, plan.SpeedMph, out BaseLocomotive other, out string why);
            if (meet != null && _meetSkip.TryGetValue(loco.id, out (string other, double until) skip)
                && skip.other == other.id && TimeWeather.Now.TotalSeconds < skip.until)
                return false;
            if (meet == null)
            {
                if (other != null && why != null && plan.MeetWarned != other.id)
                {
                    plan.MeetWarned = other.id;
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} sees {Hyperlink.To(other)} coming the other way, but {why}; carrying on.");
                }
                return false;
            }
            // If a fresh car-aware route to our destination is ALREADY clear of `other` (e.g. a
            // parallel track on a dual mainline is open and only our stale cached route conflicted),
            // reroute onto the clear track instead of entering a meet that would immediately clear.
            PassengerStop destStop = StationStop(plan);
            Location? destSpot = destStop != null ? Platform(destStop, loco) : null;
            if (destSpot.HasValue && Meets.LineClearAhead(loco, other, destSpot, meet.Siding, out _))
            {
                Journal.Info($"Conductor: {loco.DisplayName} clear path around {other.DisplayName} to {destStop.DisplayName} is already open; rerouting instead of backing/meeting.");
                _meetSkip[loco.id] = (other.id, TimeWeather.Now.TotalSeconds + 15.0);
                var aeClear = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                if (aeClear.Mode == AutoEngineerMode.Waypoint && aeClear.Orders.Waypoint.HasValue)
                    aeClear.ClearWaypoint();
                if (loco.AutoEngineerPlanner != null)
                    HarmonyLib.AccessTools.Method(typeof(AutoEngineerPlanner), "ClearRoute")?.Invoke(loco.AutoEngineerPlanner, null);
                Head(loco, plan, destStop);
                return false;
            }
            _meetGap.Remove(loco.id);
            _meetCheck.Remove(loco.id);
            _meetBlocked.Remove(loco.id);
            _meetRouteBlocked.Remove(loco.id);
            _meetBlockNoted.Remove(loco.id);
            plan.Phase = Phase.Meeting;
            plan.MeetWith = other.id;
            plan.MeetSiding = string.Join(";", meet.Siding.Select(s => s.id));
            plan.MeetSpot = meet.Spot.HasValue ? Graph.LocationToString(meet.Spot.Value) : "";
            plan.MeetWaiting = false;
            plan.Since = TimeWeather.Now.TotalSeconds;
            if (meet.Spot.HasValue)
            {
                Send(loco, plan, meet.Spot.Value);
                plan.Status = $"Taking the {(meet.OnSiding ? "siding" : "main")} at {meet.Where} to meet {other.DisplayName}";
            }
            else
            {
                var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                if (ae.Orders.Waypoint.HasValue)
                    ae.ClearWaypoint();
                plan.Status = $"Holding at {meet.Where} to meet {other.DisplayName}";
            }
            if (!string.IsNullOrEmpty(meet.Detail))
                Journal.Info($"Conductor: {loco.DisplayName} meeting {other.DisplayName} at {meet.Where} ({(meet.OnSiding ? "siding" : "main")}): {meet.Detail}.");
            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} will meet {Hyperlink.To(other)} at {meet.Where}, on the {(meet.OnSiding ? "siding" : "main")}.");
            return true;
        }

        // Into the siding, then waiting until the line ahead is clear of the other train.
        private void Meeting(BaseLocomotive loco, Plan plan, AutoEngineerOrdersHelper ae, List<Station> route)
        {
            TrainController.Shared.TryGetCarForId(plan.MeetWith, out Car found);
            var other = found as BaseLocomotive;
            var siding = new HashSet<TrackSegment>(plan.MeetSiding.Split(';').Where(id => id.Length > 0)
                .Select(id => Graph.Shared.GetSegment(id)).Where(s => s != null));
            bool stopped = loco.IsStopped(2f) && !ae.Orders.Waypoint.HasValue;
            if (stopped && !plan.MeetWaiting)
            {
                plan.MeetWaiting = true;
                plan.Since = TimeWeather.Now.TotalSeconds;
            }
            if (plan.MeetWaiting)
                plan.Status = $"Waiting for {(other != null ? other.DisplayName : "a train")} to clear the line";
            bool clear = other == null || other.IsInBardo;
            bool physicallyBlocked = !_meetRouteBlocked.TryGetValue(loco.id, out bool cachedBlocked) || cachedBlocked;
            if (!clear)
            {
                float realNow = Time.realtimeSinceStartup;
                if (!_meetCheck.TryGetValue(loco.id, out float lastCheck) || realNow - lastCheck >= MeetCheckEvery)
                {
                    _meetCheck[loco.id] = realNow;
                    Station dest = route.FirstOrDefault(s => s.Id == plan.Station);
                    PassengerStop destStop = dest != null ? dest.Stop : StationStop(plan);
                    Location? targetSpot = destStop != null ? Platform(destStop, loco) : null;
                    clear = Meets.LineClearAhead(loco, other, targetSpot, siding, out physicallyBlocked);
                    _meetRouteBlocked[loco.id] = physicallyBlocked;
                }
            }
            double now = TimeWeather.Now.TotalSeconds;
            // If blocked on the way to the meet siding (e.g. the oncoming train beat us past the
            // siding switch and is now nose-to-nose with us), abort this unreachable meet siding
            // so LookAhead immediately re-evaluates and backs the nearer train into a siding behind.
            if (!plan.MeetWaiting && ae.Orders.Waypoint.HasValue && loco.IsStopped(2f) && !Meets.HasRoute(loco))
            {
                if (!_meetBlocked.TryGetValue(loco.id, out double blockedAt))
                    _meetBlocked[loco.id] = blockedAt = now;
                if (now - blockedAt > 10.0)
                {
                    _meetBlocked.Remove(loco.id);
                    _meetGap.Remove(loco.id);
                    _meetCheck.Remove(loco.id);
                    _meetRouteBlocked.Remove(loco.id);
                    _meetBlockNoted.Remove(loco.id);
                    Journal.Info($"Conductor: {loco.DisplayName} blocked on the way to its meet siding for {(other != null ? other.DisplayName : "a train")}; re-evaluating meet.");
                    plan.MeetWith = "";
                    plan.MeetSiding = "";
                    plan.MeetSpot = "";
                    plan.MeetWaiting = false;
                    plan.Phase = Phase.ToStation;
                    _lookedAhead.Remove(loco.id);
                    Station st = route.FirstOrDefault(s => s.Id == plan.Station);
                    Head(loco, plan, st != null ? st.Stop : Next(plan, route, plan.Station));
                    return;
                }
            }
            else
            {
                _meetBlocked.Remove(loco.id);
            }
            // Only give up on stall/timeout when our physical route ahead is actually open: if the
            // other train is still physically blocking the single track ahead, leaving the siding
            // would just drive straight back into a head-on deadlock.
            bool tired = plan.MeetWaiting && !physicallyBlocked && now - plan.Since > MeetPatience;
            // A train that isn't getting any closer (switching a yard, say, or parked off our route) isn't coming.
            bool stalled = false;
            if (plan.MeetWaiting && other != null && !clear)
            {
                float gap = Fuel.Flat(Graph.Shared.GetPosition(loco.LocationF), Graph.Shared.GetPosition(other.LocationF));
                if (!_meetGap.TryGetValue(loco.id, out (float gap, double at) best) || gap < best.gap - MeetCloser)
                    _meetGap[loco.id] = best = (gap, now);
                if (now - best.at > MeetStall)
                {
                    if (physicallyBlocked)
                    {
                        plan.Status = $"Waiting for {other.DisplayName}: blocking the line ahead";
                        if (_meetBlockNoted.Add(loco.id))
                        {
                            Journal.Info($"Conductor: {loco.DisplayName} still holding in the siding; {other.DisplayName} is physically blocking the line ahead.");
                            Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} is still holding in the siding; {Hyperlink.To(other)} is blocking the line ahead.");
                        }
                    }
                    else
                    {
                        stalled = true;
                    }
                }
            }
            if (!clear && !tired && !stalled)
                return;
            _meetGap.Remove(loco.id);
            _meetCheck.Remove(loco.id);
            _meetBlocked.Remove(loco.id);
            _meetRouteBlocked.Remove(loco.id);
            _meetBlockNoted.Remove(loco.id);
            if (!clear && other != null)
                _meetSkip[loco.id] = (other.id, now + MeetSkip);
            if (clear && other != null)
                Journal.Info($"Conductor: {loco.DisplayName} line ahead is clear of {other.DisplayName}; resuming toward {Name(route, plan.Station)}.");
            else if (stalled && !clear)
            {
                Journal.Info($"Conductor: {loco.DisplayName} gave up the meet with {other.DisplayName}: no closer in {MeetStall / 60:0} minutes.");
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} stopped waiting for {Hyperlink.To(other)}, which isn't getting any closer; carrying on.");
            }
            else if (tired && !clear)
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} waited half an hour for {(other != null ? Hyperlink.To(other) : "a train")}, which hasn't come; carrying on.");
            plan.MeetWith = "";
            plan.MeetSiding = "";
            plan.MeetSpot = "";
            plan.MeetWaiting = false;
            plan.Phase = Phase.ToStation;
            _lookedAhead[loco.id] = Time.realtimeSinceStartup;
            Station station = route.FirstOrDefault(s => s.Id == plan.Station);
            Head(loco, plan, station != null ? station.Stop : Next(plan, route, plan.Station));
        }

        // The fuel stop to use now, if anything's below the refuel level (or, after filling at
        // one stop, anything not full that a stop close by serves). When both coal and water
        // are needed, prefer coal first so steam engines go straight to a coal tower (which
        // usually has a water spout right beside it) instead of visiting a standalone station
        // water column first and still having to drive to the coal tower afterward.
        private static CarLoadTargetLoader FuelNeeded(BaseLocomotive loco, Plan plan, CarLoadTargetLoader justUsed, float? belowOverride = null)
        {
            float below = belowOverride ?? (plan.RefuelBelow / 100f);
            List<string> carried = Fuel.LoadsFor(loco);
            Vector3 at = Graph.Shared.GetPosition(loco.LocationF);
            CarLoadTargetLoader best = null;
            float bestDistance = float.MaxValue;
            bool bestIsCoal = false;
            HashSet<string> banned = plan.BannedFuelStops;
            List<CarLoadTargetLoader> candidates = plan.AnyFuelStop
                ? Fuel.Open(carried).Where(l => !banned.Contains(l.keyValueObject.RegisteredId)).ToList()
                : plan.FuelStops.Where(f => carried.Contains(f.LoadId)).Select(f => Fuel.Find(f.LoaderId)).Where(l => l != null).ToList();
            foreach (CarLoadTargetLoader loader in candidates)
            {
                if (loader == justUsed)
                    continue;
                if (justUsed != null && loader.load.id == justUsed.load.id)
                    continue;
                float level = Fuel.Level(loco, loader.load.id);
                if (level < 0f)
                    continue;
                bool wanted = justUsed != null
                    ? (level < 0.98f && Fuel.Flat(Fuel.Point(loader), Fuel.Point(justUsed)) <= NearbyFuel)
                        || (belowOverride.HasValue && level < belowOverride.Value)
                    : level < below;
                if (!wanted)
                    continue;
                bool isCoal = justUsed == null && loader.load.id == Fuel.Coal;
                float d = Fuel.Flat(Fuel.Point(loader), at);
                if ((isCoal && !bestIsCoal) || (isCoal == bestIsCoal && d < bestDistance))
                {
                    bestDistance = d;
                    best = loader;
                    bestIsCoal = isCoal;
                }
            }
            return best;
        }

        private static void GoFuel(BaseLocomotive loco, Plan plan, CarLoadTargetLoader loader, int? thresholdPct = null)
        {
            int pct = thresholdPct ?? plan.RefuelBelow;
            Journal.Info($"Conductor: {loco.DisplayName} heading for {Fuel.Describe(loader.load.id).ToLowerInvariant()} near {Wyes.NearestStop(Fuel.Point(loader))?.DisplayName}: {Fuel.Describe(loader.load.id)} at {Fuel.Level(loco, loader.load.id):P0}, refuel below {pct}%.");
            plan.Loader = loader.keyValueObject.RegisteredId;
            plan.Tries = 0;
            plan.Phase = Phase.ToFuel;
            plan.Since = TimeWeather.Now.TotalSeconds;
            SendToFuel(loco, plan, loader);
        }

        private static void SendToFuel(BaseLocomotive loco, Plan plan, CarLoadTargetLoader loader)
        {
            string what = Fuel.Describe(loader.load.id).ToLowerInvariant();
            if (!Fuel.TryApproach(loco, loader, out Location target, out bool clearing, out string why))
            {
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} skipped taking {what}: {why}.");
                AfterFuel(loco, plan, Route(plan));
                return;
            }
            Send(loco, plan, target);
            plan.Status = clearing ? $"Backing clear to take {what}" : $"Pulling up for {what}";
        }

        private void ToFuel(BaseLocomotive loco, Plan plan, AutoEngineerOrdersHelper ae, List<Station> route)
        {
            CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
            if (loader == null)
            {
                AfterFuel(loco, plan, route);
                return;
            }
            if (!loco.IsStopped(2f) || ae.Orders.Waypoint.HasValue)
            {
                if (ae.Orders.Waypoint.HasValue)
                    TryBypassBlocker(loco, ae);
                return;
            }
            string what = Fuel.Describe(loader.load.id).ToLowerInvariant();
            if (Fuel.LinedUp(loco, loader))
            {
                if (!Fuel.SetLoading(loader, true))
                {
                    Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} couldn't work the {what} spout; carrying on.");
                    AfterFuel(loco, plan, route);
                    return;
                }
                plan.Phase = Phase.Fueling;
                plan.Since = TimeWeather.Now.TotalSeconds;
                _filling.Remove(loco.id);
                plan.Status = $"Taking {what}";
                Journal.Info($"Conductor: {loco.DisplayName} taking {what}, starting at {Fuel.Level(loco, loader.load.id):P0}.");
                return;
            }
            // A pull-up that missed teaches the next one. Backing clear of the spout counts as a
            // move too, so the limit allows three pull-ups each with a back-up between.
            if (Fuel.PulledUp(loco))
                Fuel.NoteMiss(loco, loader);
            if (++plan.Tries > MaxFuelMoves)
            {
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} couldn't line up for {what} (off by {Fuel.Miss(loco, loader):0.0} m); carrying on.");
                AfterFuel(loco, plan, route);
                return;
            }
            SendToFuel(loco, plan, loader);
        }

        private void Fueling(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            CarLoadTargetLoader loader = Fuel.Find(plan.Loader);
            if (loader == null)
            {
                AfterFuel(loco, plan, route);
                return;
            }
            double now = TimeWeather.Now.TotalSeconds;
            float level = Fuel.Level(loco, loader.load.id);
            if (!_filling.TryGetValue(loco.id, out (float level, double at) last) || level > last.level + 0.001f)
                _filling[loco.id] = last = (level, now);
            string what = Fuel.Describe(loader.load.id).ToLowerInvariant();
            plan.Status = $"Taking {what}: {level:P0}";
            bool stalled = now - last.at > FillStall;
            if (level < 0.995f && !stalled)
                return;
            Fuel.SetLoading(loader, false);
            _filling.Remove(loco.id);
            double took = now - plan.Since;
            Journal.Info($"Conductor: {loco.DisplayName} done taking {what} at {level:P0} after {took / 60:0.0} game minutes{(stalled && level < 0.995f ? ", as it stopped filling" : "")}.");
            if (stalled && level < 0.995f)
                Multiplayer.Broadcast($"Conductor: {Hyperlink.To(loco)} stopped taking {what} at {level:P0}; the stop may be empty.");
            float? followUpThreshold = plan.FuelPurpose == FuelPurposeBeforeLayup
                ? 0.95f
                : (plan.FuelPurpose == FuelPurposeEndOfLine && plan.RefuelAtEndBelow > 0
                    ? plan.RefuelAtEndBelow / 100f
                    : (float?)null);
            CarLoadTargetLoader more = FuelNeeded(loco, plan, loader, followUpThreshold);
            if (more != null)
            {
                GoFuel(loco, plan, more, followUpThreshold.HasValue ? (int)(followUpThreshold.Value * 100f) : 98);
                return;
            }
            AfterFuel(loco, plan, route);
        }

        // Continues after refueling (or skipping a fuel stop) according to why the train went for fuel:
        // overnight layup parking, returning to an end station to turn/board, or continuing mid-run.
        private static void AfterFuel(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            int purpose = plan.FuelPurpose;
            plan.Loader = "";
            plan.FuelPurpose = FuelPurposeMidRun;
            if (purpose == FuelPurposeBeforeLayup)
            {
                PassengerStop stop = StationStop(plan) ?? (route != null && route.Count > 0 ? route[0].Stop : null);
                StartLayover(loco, plan, stop, skipRefuel: true);
                return;
            }
            if (purpose == FuelPurposeEndOfLine)
            {
                PassengerStop endStop = StationStop(plan);
                if (endStop != null)
                {
                    if (route != null && route.Count >= 2 && NeedsEndTurn(loco, plan, endStop, route))
                    {
                        plan.RefuelBeforeBoard = false;
                        plan.TurnBeforeBoard = true;
                        TryTurnBeforeBoard(loco, plan, route);
                        return;
                    }
                    if (AtStation(loco, endStop))
                        Arrive(loco, plan, endStop);
                    else
                        Head(loco, plan, endStop);
                    return;
                }
                plan.RefuelBeforeBoard = false;
            }
            PassengerStop next = StationStop(plan) ?? (route != null && route.Count >= 2 ? NextFromHere(loco, plan, route) : null);
            Head(loco, plan, next);
        }

        // The next station from wherever the train is now, as it may have been driven by hand while
        // Conductor was off: the station ahead of it on the stretch of line it's on, the way it's
        // moving (or the way the run was going, when it's stopped).
        private static PassengerStop NextFromHere(BaseLocomotive loco, Plan plan, List<Station> route)
        {
            // Standing at one of the stations: make the stop there.
            Station here = route.FirstOrDefault(st => AtStation(loco, st.Stop));
            if (here != null)
            {
                Journal.Info($"Conductor: {loco.DisplayName} back on at {here.Name}: stopping there (was heading for {plan.Station}).");
                return here.Stop;
            }
            if (plan.Timetable)
                return StationStop(plan) ?? route[0].Stop;
            Graph graph = Graph.Shared;
            Vector3 front = graph.GetPosition(loco.LocationF), back = graph.GetPosition(loco.LocationR);
            int best = StretchOf(loco, route);
            if (best < 0)
                return StationStop(plan) ?? Next(plan, route, plan.Station);
            Vector3 from = Center(route[best].Stop), to = Center(route[best + 1].Stop);
            if (Mathf.Abs(loco.velocity) > 0.5f)
            {
                Vector3 heading = (front - back) * Mathf.Sign(loco.velocity);
                plan.Direction = Vector3.Dot(heading, to - from) >= 0f ? 1 : -1;
            }
            PassengerStop next = route[plan.Direction > 0 ? best + 1 : best].Stop;
            Journal.Info($"Conductor: {loco.DisplayName} back on between {route[best].Name} and {route[best + 1].Name}, "
                + $"going {(plan.Direction > 0 ? "toward " + route[route.Count - 1].Name : "toward " + route[0].Name)}: heading for {next.DisplayName} (was {plan.Station}).");
            return next;
        }

        // Which adjacent pair of stations (route[i] .. route[i + 1]) the train is closest to being between.
        private static int StretchOf(BaseLocomotive loco, List<Station> route)
        {
            if (route.Count < 2)
                return -1;
            Vector3 front = Graph.Shared.GetPosition(loco.LocationF);
            int best = -1;
            float bestOff = float.MaxValue;
            for (int i = 0; i + 1 < route.Count; i++)
            {
                Vector3 a = Center(route[i].Stop), b = Center(route[i + 1].Stop);
                float off = Fuel.Flat(front, a) + Fuel.Flat(front, b) - Fuel.Flat(a, b);
                if (off < bestOff)
                {
                    bestOff = off;
                    best = i;
                }
            }
            return best;
        }

        // Whether a train near an end station (0 or route.Count - 1) should pull into that end first
        // instead of skipping it: true within 1 km or on the yard/far side, unless already moving away.
        private static bool ShouldCallAtEnd(BaseLocomotive loco, List<Station> route, int endIndex)
        {
            Vector3 at = Graph.Shared.GetPosition(loco.LocationF);
            Vector3 endPos = Center(route[endIndex].Stop);
            int neighbor = endIndex == 0 ? 1 : route.Count - 2;
            Vector3 towardLine = Center(route[neighbor].Stop) - endPos;
            bool beyondEnd = Vector3.Dot(at - endPos, towardLine) < 0f;
            bool close = Fuel.Flat(at, endPos) < 1000f;
            if (!beyondEnd && !close)
                return false;
            if (Mathf.Abs(loco.velocity) > 0.5f)
            {
                Vector3 heading = (at - Graph.Shared.GetPosition(loco.LocationR)) * Mathf.Sign(loco.velocity);
                if (!beyondEnd && Vector3.Dot(heading, towardLine) > 0f)
                    return false;
            }
            return true;
        }

        // Puts the Auto Engineer on waypoints, as Conductor drives by them, if it was in manual,
        // road or yard. A train standing at a station stays put until it's sent somewhere.
        private static void WaypointMode(BaseLocomotive loco, Plan plan)
        {
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            if (ae.Mode != AutoEngineerMode.Waypoint)
                ae.SetOrdersValue(AutoEngineerMode.Waypoint, null, plan.SpeedMph);
        }

        // Gives the Auto Engineer a waypoint, noting it as Conductor's own. Calls SetOrdersValue
        // directly (rather than SetWaypointOrder/SetWaypoint) so waypoint-queue mods don't intercept
        // Conductor's orders into their own queue.
        private static void Order(BaseLocomotive loco, Plan plan, OrderWaypoint waypoint, int mph)
        {
            plan.Sent = waypoint.LocationString;
            new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject))
                .SetOrdersValue(AutoEngineerMode.Waypoint, null, mph, null, waypoint);
        }

        // Whether the Auto Engineer's waypoint is still the one Conductor gave it (within a couple of
        // meters, should the game tidy the location up).
        internal static bool OurWaypoint(Plan plan, string current)
        {
            string sent = plan.Sent;
            if (string.IsNullOrEmpty(sent) || current == sent)
                return true;
            try
            {
                Graph graph = Graph.Shared;
                return Vector3.Distance(graph.GetPosition(graph.ResolveLocationString(current)), graph.GetPosition(graph.ResolveLocationString(sent))) < 2f;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Passengers in a coach who get off at a station: those going there, and, as the game has it,
        // any going somewhere the coach is no longer set to go.
        private static int GettingOff(Car coach, string stopId)
        {
            PassengerMarker marker = coach.GetPassengerMarker() ?? PassengerMarker.Empty();
            HashSet<string> going = marker.Destinations ?? new HashSet<string>();
            return marker.Groups.Where(g => g.Destination == stopId || !going.Contains(g.Destination)).Sum(g => g.Count);
        }

        // Which way a train is going along the list from a station partway along it: the way it's
        // moving, or when it's stopped, the way the engine faces.
        private static int WayGoing(BaseLocomotive loco, List<Station> route, int at)
        {
            Graph graph = Graph.Shared;
            Vector3 heading = graph.GetPosition(loco.LocationF) - graph.GetPosition(loco.LocationR);
            if (Mathf.Abs(loco.velocity) > 0.5f)
                heading *= Mathf.Sign(loco.velocity);
            Vector3 down = Center(route[at + 1].Stop) - Center(route[at - 1].Stop);
            return Vector3.Dot(heading, down) >= 0f ? 1 : -1;
        }

        // The station a fuel stop was on the way to.
        private static PassengerStop StationStop(Plan plan)
        {
            string id = plan.Station;
            return PassengerStop.FindAll().FirstOrDefault(s => s.identifier == id);
        }

        private static void Head(BaseLocomotive loco, Plan plan, PassengerStop stop)
        {
            if (stop == null)
            {
                End(loco, "Stopped: lost track of the next station.");
                return;
            }
            Location? platform = Platform(stop, loco);
            if (platform == null)
            {
                End(loco, $"Stopped: {stop.DisplayName} has no platform track.");
                return;
            }
            if (plan.Phase != Phase.ToStation || plan.Station != stop.identifier)
                plan.Tries = 0;
            plan.Phase = Phase.ToStation;
            plan.Station = stop.identifier;
            plan.Since = TimeWeather.Now.TotalSeconds;
            // If reaching the platform requires reversing through a switch (e.g. exiting a parallel
            // siding like Ela Gold Mine that rejoins past the depot), pull clear past that switch as
            // its own first waypoint so Railroader's 1 m 3D IsUnderTrain check can't falsely complete
            // the platform waypoint while passing alongside it on the converging track.
            Location? pullPast = ReversalPoint(loco, platform.Value);
            if (pullPast.HasValue)
            {
                plan.Aimed = true;
                Send(loco, plan, pullPast.Value);
                plan.Status = $"Pulling past switch for {stop.DisplayName}";
                Journal.Info($"Conductor: {loco.DisplayName} pulling past switch to {Graph.LocationToString(pullPast.Value)} before reversing into {stop.DisplayName}.");
                return;
            }
            plan.Aimed = false;
            Send(loco, plan, platform.Value);
            plan.Status = (plan.TurnBeforeBoard || plan.RefuelBeforeBoard)
                ? $"Returning to {stop.DisplayName} to board{(Platforms.LastWasSiding ? " (siding)" : "")}"
                : $"Heading for {stop.DisplayName}{(Platforms.LastWasSiding ? " (siding)" : "")}";
        }

        // If Auto Engineer's planned route to spot reverses direction mid-route AND passes within 3 m
        // sideways of spot on another track before reversing (which would trigger Railroader's 1 m 3D
        // IsUnderTrain false arrival, e.g. Ela Gold Mine converging beside Ela's platform), returns a
        // verified-routable pull-past waypoint beyond that switch; otherwise returns null.
        private static Location? ReversalPoint(BaseLocomotive loco, Location spot)
        {
            LogRouteRefusals.Suppress = true;
            try
            {
                Graph graph = Graph.Shared;
                List<Car> train = loco.EnumerateCoupled().ToList();
                float length = AutoEngineerPlanner.CalculateTotalLength(train);
                var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                var waypoint = new OrderWaypoint(Graph.LocationToString(spot), null);
                if (!AutoEngineerPlanner.TryPlanRoute(loco, train, length, ae.Orders.Forward, waypoint, graph,
                        out _, out List<RouteSearch.Step> route, out _, out _, out _)
                    || route == null || route.Count < 3)
                    return null;
                Vector3 spotPos = graph.GetPosition(spot);
                bool passesNearSpot = train.Any(c =>
                    c.LocationF.segment != spot.segment && c.LocationR.segment != spot.segment
                    && PointToSegmentDist(spotPos, graph.GetPosition(c.LocationF), graph.GetPosition(c.LocationR)) < 3f);
                float dist = 0f;
                for (int i = 1; i < route.Count - 1; i++)
                {
                    if (!passesNearSpot && route[i].Location.segment != spot.segment
                        && PointToSegmentDist(spotPos, route[i - 1].Position, route[i].Position) < 3f)
                        passesNearSpot = true;
                    dist += Mathf.Abs(route[i].Distance);
                    if (route[i + 1].Direction != route[i].Direction && dist > 5f)
                    {
                        if (!passesNearSpot)
                            return null;
                        Location rawRev = route[i].Location;
                        if (rawRev.segment == null)
                            return null;
                        var candidates = new List<Location>();
                        // Prefer 3 m further (matching Railroader's ChangeDirectionPadding) when open track allows.
                        try
                        {
                            Location nudged = graph.LocationByMoving(rawRev, 3f, false, true);
                            if (Vector3.Distance(graph.GetPosition(nudged), graph.GetPosition(rawRev)) >= 2.5f)
                                candidates.Add(nudged);
                        }
                        catch (Exception) { }
                        candidates.Add(rawRev);
                        Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
                        Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
                        foreach (Location cand in candidates)
                        {
                            Vector3 targetPos = graph.GetPosition(cand);
                            if (Vector3.Distance(endA, targetPos) <= 4f || Vector3.Distance(endB, targetPos) <= 4f)
                                continue;
                            var testWpt = new OrderWaypoint(Graph.LocationToString(cand), null);
                            if (AutoEngineerPlanner.TryPlanRoute(loco, train, length, ae.Orders.Forward, testWpt, graph,
                                    out _, out _, out _, out _, out _))
                                return cand;
                        }
                        return null;
                    }
                }
                return null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                LogRouteRefusals.Suppress = false;
            }
        }

        private static float PointToSegmentDist(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 1e-6f)
                return Vector3.Distance(p, a);
            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSq);
            return Vector3.Distance(p, a + ab * t);
        }

        private static void Send(BaseLocomotive loco, Plan plan, Location location, int? mph = null)
        {
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            Order(loco, plan, new OrderWaypoint(Graph.LocationToString(location), null), mph ?? plan.SpeedMph);
        }

        // Where to stop at a station: near the far end of its longest platform track, so the
        // whole train pulls in along it.
        // Where to stop at a station: see Platforms.
        public static Location? Platform(PassengerStop stop, BaseLocomotive loco)
        {
            var plan = new Plan(loco);
            PassengerStop next = Next(plan, Route(plan), stop.identifier);
            return Platforms.StopAt(stop, loco, plan.PreferSidings, plan.TrackFor(stop.identifier), next);
        }

        private static Vector3 Center(PassengerStop stop)
        {
            TrackSpan span = stop.TrackSpans.FirstOrDefault(t => t != null);
            return span != null ? span.GetCenterPoint() : Vector3.zero;
        }

        // Whether a waypoint is under the train, which is where the Auto Engineer counts it reached.
        private static bool OverSpot(BaseLocomotive loco, string sent)
        {
            try
            {
                Graph graph = Graph.Shared;
                Location target = graph.ResolveLocationString(sent);
                Vector3 spot = graph.GetPosition(target);
                return loco.EnumerateCoupled().Any(c =>
                    (c.LocationF.segment == target.segment || c.LocationR.segment == target.segment)
                    && Fuel.Flat(graph.GetPosition(c.LocationF), spot) + Fuel.Flat(graph.GetPosition(c.LocationR), spot) < c.carLength + 2f);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Whether the train is in at the station: a coach on the platform track, as the station
        // only boards coaches there (or any car, for a train with no coaches).
        private static bool AtStation(BaseLocomotive loco, PassengerStop stop)
        {
            List<Car> cars = loco.EnumerateCoupled().ToList();
            bool anyCoach = cars.Any(c => c.IsPassengerCar());
            var train = new HashSet<Car>(cars.Where(c => !anyCoach || c.IsPassengerCar()));
            var onSpan = new List<Car>();
            foreach (TrackSpan span in stop.TrackSpans)
            {
                if (span == null)
                    continue;
                onSpan.Clear();
                TrainController.Shared.GetCarsOnSpan(span, onSpan);
                if (onSpan.Any(train.Contains))
                    return true;
            }
            return false;
        }

        // The next station after this one in the direction of travel, turning back at the ends.
        private static PassengerStop Next(Plan plan, List<Station> route, string fromId)
        {
            int i = route.FindIndex(s => s.Id == fromId);
            if (i < 0)
                return route[plan.Direction > 0 ? 0 : route.Count - 1].Stop;
            int n = i + plan.Direction;
            if (n < 0 || n >= route.Count)
            {
                plan.Direction = -plan.Direction;
                n = i + plan.Direction;
            }
            return route[n].Stop;
        }

        // The stations still to come on this leg, from a station, as the train will leave it.
        private static List<string> Ahead(Plan plan, List<Station> route, string fromId)
        {
            int i = route.FindIndex(s => s.Id == fromId);
            if (i < 0)
                return route.Select(s => s.Id).Where(id => id != fromId).ToList();
            int dir = plan.Direction;
            if (i + dir < 0 || i + dir >= route.Count)
                dir = -dir;
            var ids = new List<string>();
            for (int n = i + dir; n >= 0 && n < route.Count; n += dir)
                ids.Add(route[n].Id);
            return ids;
        }

        // Who the coaches take on: passengers for these stations only.
        private static void SetDestinations(BaseLocomotive loco, List<string> stations)
        {
            foreach (Car coach in loco.EnumerateCoupled().Where(c => c.IsPassengerCar()))
            {
                PassengerMarker marker = coach.GetPassengerMarker() ?? PassengerMarker.Empty();
                var wanted = new HashSet<string>(stations);
                if (!marker.AutoDestinationsFromTimetable && marker.Destinations.SetEquals(wanted))
                    continue;
                marker.Destinations = wanted;
                marker.AutoDestinationsFromTimetable = false;
                coach.SetPassengerMarker(marker);
            }
        }

        // Seats in a coach: its passenger capacity, as the station boards it.
        private static int Seats(Car coach)
        {
            Load passengers = CarLoadLibrary.GetLoad("rr/passengers");
            LoadSlot slot = coach.Definition.LoadSlots.FirstOrDefault(s => s.LoadRequirementsMatch(passengers));
            return slot == null ? 0 : (int)slot.MaximumCapacity;
        }

        private static bool Full(Car coach)
        {
            Load passengers = CarLoadLibrary.GetLoad("rr/passengers");
            LoadSlot slot = coach.Definition.LoadSlots.FirstOrDefault(s => s.LoadRequirementsMatch(passengers));
            if (slot == null)
                return true;
            return (coach.GetPassengerMarker() ?? PassengerMarker.Empty()).TotalPassengers >= (int)slot.MaximumCapacity;
        }
    }
}
