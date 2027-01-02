using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Messages;
using Model;
using Model.AI;
using Model.Ops;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;

namespace Conductor
{
    // Laying a train up overnight: when it's night by the train's settings, and where to park.
    internal static class Layover
    {
        // How far from the end station to look for a passing siding, in meters.
        private const float Search = 3500f;
        // How far to look for a nearby repair track (covers neighboring-town engine service, e.g.
        // Sylva to Dillsboro), and how far to expand when cars actually need shop work.
        private const float RepairSearchNear = 4500f;
        private const float RepairSearchWorn = 8000f;
        // Skip tiny marker/degenerate spans that can't meaningfully hold a car.
        private const float MinRepairSpan = 10f;
        // A car needs the shop below this condition.
        public const float WornBelow = 0.9f;

        public static bool NeedsWork(Car car) => car.Condition < WornBelow || car.NeedsOiling || car.HasHotbox;

        // Whether a repair track works on this kind of car (an empty filter takes any).
        private static bool Serves(RepairTrack repair, Car car) => repair.carTypeFilter.IsEmpty || repair.carTypeFilter.Matches(car.CarType);

        // Night: after the last run's start time and before the resume time.
        public static bool IsNight(Plan plan)
        {
            int now = Mathf.FloorToInt(TimeWeather.Now.Hours * 60f) % (24 * 60);
            int last = plan.LastRunMinutes, resume = plan.ResumeMinutes;
            return last > resume ? now >= last || now < resume : now >= last && now < resume;
        }

        public static string Clock(int minutes)
        {
            int h = minutes / 60 % 24, m = minutes % 60;
            return $"{(h % 12 == 0 ? 12 : h % 12)}:{m:00} {(h < 12 ? "am" : "pm")}";
        }

        // Whether any car of this train is already standing on a repair track.
        public static bool OnRepairTrack(BaseLocomotive loco, out string where)
        {
            where = null;
            var mine = new HashSet<Car>(loco.EnumerateCoupled());
            var onSpan = new List<Car>();
            foreach (RepairTrack repair in OpsController.Shared.AllIndustryComponents.OfType<RepairTrack>())
            {
                Industry industry = repair.Industry;
                if (industry == null)
                    continue;
                foreach (TrackSpan span in repair.TrackSpans)
                {
                    if (span == null)
                        continue;
                    onSpan.Clear();
                    TrainController.Shared.GetCarsOnSpan(span, onSpan);
                    if (onSpan.Any(c => mine.Contains(c)))
                    {
                        where = "at " + industry.DisplayName;
                        return true;
                    }
                }
            }
            return false;
        }

        public static Location? FindSpot(BaseLocomotive loco, PassengerStop stop, out string where, string excludeSpot = null)
            => FindSpot(loco, stop, out where, out _, out _, excludeSpot);

        // Where to park for the night: on a nearby repair track that gets the most cars onto it
        // (without fouling a higher-priority main-line switch), so the shop works on them overnight;
        // else on a passing siding nearby (the siding rather than the main); else null, to stay at
        // the station. `excludeSpot` skips a previously blocked track when retrying a stuck layover.
        public static Location? FindSpot(BaseLocomotive loco, PassengerStop stop, out string where,
            out BodyToward bodyToward, out HashSet<TrackSegment> trackSegs, string excludeSpot = null)
        {
            bodyToward = BodyToward.Unspecified;
            trackSegs = null;
            Graph graph = Graph.Shared;
            List<Car> train = loco.EnumerateCoupled().ToList();
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            TrackSpan platform = stop.TrackSpans.FirstOrDefault(t => t != null);
            Vector3 at = platform != null ? platform.GetCenterPoint() : graph.GetPosition(loco.LocationF);
            TrackSegment excludeSeg = null;
            if (!string.IsNullOrEmpty(excludeSpot))
            {
                try { excludeSeg = graph.ResolveLocationString(excludeSpot).segment; }
                catch (System.Exception) { }
            }

            // Repair tracks within normal range first (e.g. local roundhouse or neighboring-town engine
            // service like Sylva -> Dillsboro); only search farther afield if cars actually need work.
            bool worn = train.Any(NeedsWork);
            Location? repairSpot = FindBestRepairTrack(graph, loco, train, length, at, RepairSearchNear, excludeSeg, out where, out trackSegs);
            if (!repairSpot.HasValue && worn)
                repairSpot = FindBestRepairTrack(graph, loco, train, length, at, RepairSearchWorn, excludeSeg, out where, out trackSegs);
            if (repairSpot.HasValue)
            {
                bodyToward = WaypointPose.ToBodyToward(repairSpot.Value.end);
                return repairSpot;
            }
            if (worn)
                Journal.Info($"Conductor: {loco.DisplayName} has cars needing repair but no reachable, open repair track is nearby.");

            Vector3 from = graph.GetPosition(loco.LocationF);
            foreach (Loop siding in Turns.LoopsNear(graph, at, Search)
                .Where(l => l.Room >= length && !Occupied(graph, l, train) && (excludeSeg == null || !l.Track.Contains(excludeSeg)))
                .OrderBy(l => l.Priority).ThenBy(l => Fuel.Flat(l.Center, at)))
            {
                bool xFar = Fuel.Flat(siding.X.Position, from) > Fuel.Flat(siding.Y.Position, from);
                Location spot = siding.ParkSpot(graph, xFar, length);
                if (!CanRouteTo(loco, train, length, spot, out _))
                    continue;
                where = "in the siding near " + stop.DisplayName;
                bodyToward = WaypointPose.ToBodyToward(spot.end.Flipped());
                trackSegs = new HashSet<TrackSegment>(siding.Track);
                return spot;
            }
            where = "at " + stop.DisplayName;
            return null;
        }

        // Among all reachable, unoccupied repair tracks within maxRange whose parked overhang stays
        // clear of higher-priority main-line switches, pick the one that gets the most serviceable
        // cars onto the repair track (breaking ties by fully-inside cars, whole-train fit, longest
        // usable track, then nearest).
        private static Location? FindBestRepairTrack(Graph graph, BaseLocomotive loco, List<Car> train,
            float length, Vector3 at, float maxRange, TrackSegment excludeSeg, out string where, out HashSet<TrackSegment> spanSegs)
        {
            where = null;
            spanSegs = null;
            var candidates = new List<(TrackSpan span, Industry industry, Location spot, int onTrack, int fullOnTrack, bool fitsWhole, float usable, float d)>();
            foreach (RepairTrack repair in OpsController.Shared.AllIndustryComponents.OfType<RepairTrack>())
            {
                Industry industry = repair.Industry;
                if (industry == null || !industry.IsProgressionEnabled || !industry.IsTrackReachable)
                    continue;
                if (!train.Any(c => Serves(repair, c)))
                    continue;
                foreach (TrackSpan span in repair.TrackSpans)
                {
                    if (span == null || !span.lower.HasValue || !span.upper.HasValue || span.Length < MinRepairSpan)
                        continue;
                    if (excludeSeg != null && span.GetSegments().Contains(excludeSeg))
                        continue;
                    float d = Fuel.Flat(span.GetCenterPoint(), at);
                    if (d > maxRange || Occupied(span, train))
                        continue;
                    Location spot = Platforms.FarEndFor(span, loco, out float usable);
                    if (excludeSeg != null && spot.segment == excludeSeg)
                        continue;
                    if (usable <= 0f || !ClearsMainLine(graph, span, spot, length)
                        || !CanRouteTo(loco, train, length, spot, out List<RouteSearch.Step> route))
                        continue;
                    ConsistEnd lead = LeadingEnd(graph, train, spot, route);
                    CountCarsOnTrack(repair, loco, lead, usable, out int onTrack, out int fullOnTrack);
                    if (onTrack <= 0)
                        continue;
                    candidates.Add((span, industry, spot, onTrack, fullOnTrack, usable >= length, usable, d));
                }
            }
            if (candidates.Count == 0)
                return null;

            var best = candidates
                .OrderByDescending(c => c.onTrack)
                .ThenByDescending(c => c.fullOnTrack)
                .ThenByDescending(c => c.fitsWhole)
                .ThenByDescending(c => c.usable)
                .ThenBy(c => c.d)
                .First();
            where = "at " + best.industry.DisplayName;
            spanSegs = new HashSet<TrackSegment>(best.span.GetSegments().Where(s => s != null));
            if (best.onTrack < train.Count)
                Journal.Info($"Conductor: {loco.DisplayName}: parking on a {best.span.Length:0} m repair track at {best.industry.DisplayName} ({best.onTrack} of {train.Count} cars on track).");
            else if (!best.fitsWhole)
                Journal.Info($"Conductor: {loco.DisplayName}: parking on a {best.span.Length:0} m repair track at {best.industry.DisplayName} (all {train.Count} cars on track).");
            return best.spot;
        }

        // Walks backwards along the train's parked body from `spot` to verify that any overhang past
        // the repair track stays clear of higher-priority (main-line) switches, so an overnight train
        // never leaves its rear car fouling the main line for other trains.
        private static bool ClearsMainLine(Graph graph, TrackSpan span, Location spot, float length)
        {
            if (graph == null || spot.segment == null || length <= 0f)
                return true;
            int repairPriority = span.GetSegments().Where(s => s != null).Select(s => s.priority).DefaultIfEmpty(0).Max();
            Location cursor = WaypointPose.IntoBody(spot, WaypointPose.ToBodyToward(spot.end));
            float covered = 0f;
            float checkLimit = length + 35f;
            var visited = new HashSet<TrackNode>();
            for (int guard = 0; guard < 200 && covered < checkLimit; guard++)
            {
                TrackSegment seg = cursor.segment;
                if (seg == null)
                    break;
                float rem = cursor.DistanceUntilEnd();
                covered += rem;
                if (covered >= checkLimit)
                    break;
                TrackNode node = cursor.EndIsA ? seg.b : seg.a;
                if (node == null || !visited.Add(node))
                    break;
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(node);
                if (connected == null || connected.Count <= 1)
                    break;
                if (graph.IsSwitch(node))
                {
                    float foul = 15f;
                    try { foul = Mathf.Max(10f, graph.CalculateFoulingDistance(node)) + 5f; }
                    catch (System.Exception) { }
                    if (covered < length + foul && connected.Any(s => s != null && s.priority > repairPriority))
                        return false;
                    if (!graph.DecodeSwitchAt(node, out TrackSegment enter, out _, out _))
                        break;
                    TrackSegment next = seg == enter ? Wyes.OnwardFromPoints(graph, node, enter) : enter;
                    if (next == null)
                        break;
                    cursor = new Location(next, 0f, next.EndForNode(node));
                }
                else if (connected.Count == 2)
                {
                    TrackSegment next = connected[0] == seg ? connected[1] : connected[0];
                    if (next == null)
                        break;
                    cursor = new Location(next, 0f, next.EndForNode(node));
                }
                else
                {
                    break;
                }
            }
            return true;
        }

        private static ConsistEnd LeadingEnd(Graph graph, List<Car> train, Location spot, List<RouteSearch.Step> route)
        {
            if (route != null && route.Count > 0)
                return route[route.Count - 1].LeadingEnd;
            Vector3 toward = graph.GetPosition(spot);
            Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            return Fuel.Flat(endA, toward) <= Fuel.Flat(endB, toward) ? ConsistEnd.A : ConsistEnd.B;
        }

        // How many serviceable cars of this train sit on the repair span (onTrack: overlapping by at
        // least 1 m, since RepairTrack services every car overlapping its span; fullOnTrack: wholly
        // inside the usable length), walking back from the end that enters first.
        private static void CountCarsOnTrack(RepairTrack repair, BaseLocomotive loco, ConsistEnd lead,
            float usable, out int onTrack, out int fullOnTrack)
        {
            onTrack = 0;
            fullOnTrack = 0;
            if (usable <= 0f)
                return;
            List<Car> fromLeading = loco.EnumerateCoupled(lead == ConsistEnd.A ? Car.LogicalEnd.A : Car.LogicalEnd.B).ToList();
            float used = 0f;
            foreach (Car car in fromLeading)
            {
                if (used + 1f >= usable)
                    break;
                if (Serves(repair, car))
                {
                    onTrack++;
                    if (used + car.carLength <= usable)
                        fullOnTrack++;
                }
                used += car.carLength;
            }
        }

        // Whether the Auto Engineer can actually route the train to this parking spot (skips tracks
        // across unbuilt bridges, turntable stalls, or disconnected expansions).
        private static bool CanRouteTo(BaseLocomotive loco, List<Car> train, float length, Location spot, out List<RouteSearch.Step> route)
        {
            route = null;
            LogRouteRefusals.Suppress = true;
            try
            {
                var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
                var waypoint = new OrderWaypoint(Graph.LocationToString(spot), null);
                return AutoEngineerPlanner.TryPlanRoute(loco, train, length, ae.Orders.Forward, waypoint, Graph.Shared,
                    out _, out route, out _, out _, out _);
            }
            catch (System.Exception)
            {
                return false;
            }
            finally
            {
                LogRouteRefusals.Suppress = false;
            }
        }

        // Whether other cars stand on a track span.
        private static bool Occupied(TrackSpan span, List<Car> train)
        {
            var cars = new List<Car>();
            TrainController.Shared.GetCarsOnSpan(span, cars);
            return cars.Any(c => !train.Contains(c));
        }

        // Whether other cars stand on a siding's track.
        private static bool Occupied(Graph graph, Loop loop, List<Car> train)
        {
            var mine = new HashSet<Car>(train);
            return TrainController.Shared.Cars.Any(c => !mine.Contains(c) && !c.IsInBardo
                && (loop.Track.Contains(c.LocationF.segment) || loop.Track.Contains(c.LocationR.segment)));
        }
    }
}
