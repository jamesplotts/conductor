using System.Collections.Generic;
using System.Linq;
using Game.Messages;
using HarmonyLib;
using Model;
using Model.AI;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;

namespace Conductor
{
    // A train coming the other way, and where to wait for it.
    internal sealed class Meet
    {
        public BaseLocomotive Other;
        // Where to stop, in a passing siding: the far clear point of the track to wait on. Null to
        // stop where the train is (it's in the siding already).
        public Location? Spot;
        // Every segment of the passing siding, both tracks: the other train has passed once it's
        // off them and its way on doesn't come back over them.
        public HashSet<TrackSegment> Siding;
        public string Where;
        // Waiting on the siding (rather than the main).
        public bool OnSiding;
        // Diagnostic note for the log: switches, clearances, siding length, and spot.
        public string Detail;
    }

    // Meets: a Conductor train looks a few miles down its route for a train coming the other way and
    // waits for it in a passing siding, on whichever track the other train's route doesn't take.
    internal static class Meets
    {
        // How far ahead to look, in meters (about three miles).
        private const float LookAhead = 5000f;
        // How far to follow a train's way on when it has no route to read, in meters.
        private const float FollowAhead = 3000f;
        // How much sooner than the other train this one must be in the siding, in seconds.
        private const float Margin = 60f;
        // A train farther than this along its way from our route, in meters (about two miles), isn't met yet.
        private const float NearEnough = 3200f;

        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, List<RouteSearch.Step>> RouteField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, List<RouteSearch.Step>>("_route");
        private static readonly AccessTools.FieldRef<AutoEngineerPlanner, int> StartField =
            AccessTools.FieldRefAccess<AutoEngineerPlanner, int>("_startStepIndex");

        // One segment of a train's way on, the node it leaves the segment by (null when it stops on
        // it), and how far along the way it begins.
        internal struct Leg
        {
            public TrackSegment Segment;
            public TrackNode Exit;
            public float At;
        }

        // Looks for a train coming the other way and somewhere to meet it. Null when there's none,
        // or when there's no siding to meet it in (then why says so).
        public static Meet Find(BaseLocomotive loco, float mph, out BaseLocomotive oncoming, out string why)
        {
            why = null;
            oncoming = null;
            Graph graph = Graph.Shared;
            List<Car> train = loco.EnumerateCoupled().ToList();
            List<Leg> ours = PlannedRouteOf(loco, train, LookAhead);
            if (ours == null || ours.Count == 0)
                return null;
            var mine = new HashSet<Car>(train);
            var seen = new HashSet<Car>(mine);
            foreach (BaseLocomotive other in TrainController.Shared.Cars.OfType<BaseLocomotive>().ToList())
            {
                if (seen.Contains(other) || other.IsInBardo)
                    continue;
                List<Car> theirs = other.EnumerateCoupled().ToList();
                seen.UnionWith(theirs);
                // A Conductor train only goes in the siding when the other one isn't already meeting us.
                // If it's in a meet with a third train (e.g. holding the main for a freight), we still
                // must see it and take a siding around it instead of heading straight into it.
                var theirPlan = new Plan(other);
                bool theyRun = theirPlan.Running && theirPlan.Enabled;
                if (theyRun && theirPlan.Phase == Phase.Meeting && theirPlan.MeetWith == loco.id)
                    continue;
                // A Waypoint Queue Plus freight already yielding for us takes the siding; we hold the main.
                if (WaypointQueueGuard.IsYieldingToConductor(other))
                    continue;
                // Two Conductor trains: the one whose id sorts first looks for the siding ahead.
                bool deferring = theyRun && theirPlan.MeetTrains && theirPlan.Phase == Phase.ToStation && string.CompareOrdinal(loco.id, other.id) > 0;
                List<Leg> path = PathOf(other, theirs);
                if (path == null && theyRun && theirPlan.Phase == Phase.Meeting)
                    path = OccupiedPath(ours, theirs);
                if (path == null || !Opposing(ours, path))
                    continue;
                // Far off (switching up a branch, say): not coming yet. Look again as it gets closer.
                var ourSegments = new HashSet<TrackSegment>(ours.Select(l => l.Segment));
                Leg first = path.FirstOrDefault(l => ourSegments.Contains(l.Segment));
                if (first.Segment != null && first.At > NearEnough)
                    continue;
                oncoming = other;
                if (deferring)
                {
                    // Leave it to them, unless they've no siding ahead either: then whichever is
                    // nearer a siding behind it backs into it.
                    List<Leg> theirRoute = PlannedRouteOf(other, theirs, LookAhead);
                    List<Leg> ourPath = PathOf(loco, train);
                    if (theirRoute != null && ourPath != null
                        && Choose(graph, other, theirs, theirRoute, loco, train, ourPath, theirPlan.SpeedMph, out _) != null)
                        return null;
                    return BackInto(graph, loco, train, ours, other, theirs, path, theyRun, out why);
                }
                Meet ahead = Choose(graph, loco, train, ours, other, theirs, path, mph, out why);
                if (ahead != null)
                    return ahead;
                return BackInto(graph, loco, train, ours, other, theirs, path, theyRun, out why);
            }
            return null;
        }

        // Whether a train coming the other way has gone by a siding: it's off the siding, and its way
        // on doesn't cross it.
        public static bool Passed(BaseLocomotive other, HashSet<TrackSegment> siding)
        {
            if (other == null || other.IsInBardo)
                return true;
            List<Car> theirs = other.EnumerateCoupled().ToList();
            if (theirs.Any(c => siding.Contains(c.LocationF.segment) || siding.Contains(c.LocationR.segment)))
                return false;
            List<Leg> path = PathOf(other, theirs);
            return path == null || !path.Any(l => siding.Contains(l.Segment));
        }

        // Whether the line ahead to `targetSpot` is clear of `other` so Conductor can proceed without
        // waiting for `other` to physically pass the siding (e.g. a work train working the adjacent
        // siding track, or an opposing train that ducked into a siding/spur or already cleared the
        // switch ahead of us). `physicallyBlocked` is true whenever `other` (or anything on the
        // track ahead) prevents a clear car-aware route to `targetSpot` or occupies/fouls our route
        // — in which case Conductor must stay in the siding and never give up and drive into it.
        public static bool LineClearAhead(BaseLocomotive loco, BaseLocomotive other, Location? targetSpot, HashSet<TrackSegment> siding, out bool physicallyBlocked)
        {
            physicallyBlocked = false;
            if (other == null || other.IsInBardo)
                return true;
            if (!targetSpot.HasValue)
                return Passed(other, siding);
            Graph graph = Graph.Shared;
            if (graph == null)
                return Passed(other, siding);

            List<Car> theirs = other.EnumerateCoupled().ToList();
            List<Leg> theirPath = PathOf(other, theirs);

            List<Car> mine = loco.EnumerateCoupled().ToList();
            float myLength = AutoEngineerPlanner.CalculateTotalLength(mine);
            bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
            var waypoint = new OrderWaypoint(Graph.LocationToString(targetSpot.Value), null);
            List<RouteSearch.Step> ourSteps;
            bool ok;
            LogRouteRefusals.Suppress = true;
            try
            {
                ok = AutoEngineerPlanner.TryPlanRoute(loco, mine, myLength, forward, waypoint, graph,
                    out _, out ourSteps, out _, out _, out _);
            }
            finally
            {
                LogRouteRefusals.Suppress = false;
            }
            if (!ok || ourSteps == null || ourSteps.Count < 2)
            {
                physicallyBlocked = true;
                return false;
            }

            var ourLegs = new List<Leg>();
            var ourSegments = new HashSet<TrackSegment>();
            var ourSwitches = new HashSet<TrackNode>();
            float at = 0f;
            for (int i = 1; i < ourSteps.Count && at < LookAhead; i++)
            {
                if (ourSteps[i].LeadingEnd != ourSteps[i - 1].LeadingEnd && at > 2f)
                    break;
                TrackSegment seg = ourSteps[i].Location.segment;
                if (seg == null)
                    continue;
                ourLegs.Add(new Leg { Segment = seg, Exit = ourSteps[i].Node, At = at });
                ourSegments.Add(seg);
                if (ourSteps[i].Node != null && graph.IsSwitch(ourSteps[i].Node))
                    ourSwitches.Add(ourSteps[i].Node);
                at += seg.GetLength();
            }
            if (ourLegs.Count == 0)
                return Passed(other, siding);

            // 1. None of `other`'s cars may sit on our route ahead or foul a switch along it.
            foreach (Car c in theirs)
            {
                if ((c.LocationF.segment != null && ourSegments.Contains(c.LocationF.segment))
                    || (c.LocationR.segment != null && ourSegments.Contains(c.LocationR.segment)))
                {
                    physicallyBlocked = true;
                    return false;
                }
            }
            foreach (TrackNode sw in ourSwitches)
            {
                if (FoulsSwitch(graph, sw, theirs))
                {
                    physicallyBlocked = true;
                    return false;
                }
            }

            // 2. `other`'s intended path must not enter or oppose our route ahead within NearEnough.
            if (theirPath != null && theirPath.Any(l => l.At <= NearEnough && ourSegments.Contains(l.Segment)))
                return false;

            return true;
        }

        // Whether any car of `theirs` sits on a track connected to switch `sw` within its fouling distance.
        private static bool FoulsSwitch(Graph graph, TrackNode sw, List<Car> theirs)
        {
            float foul = 15f;
            try { foul = Mathf.Max(10f, graph.CalculateFoulingDistance(sw)) + 3f; }
            catch (System.Exception) { }
            IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(sw);
            if (connected == null)
                return false;
            var nearSegs = new HashSet<TrackSegment>();
            foreach (TrackSegment s in connected)
            {
                if (s == null)
                    continue;
                nearSegs.Add(s);
                if (s.GetLength() < foul)
                {
                    TrackNode otherNode = s.GetOtherNode(sw);
                    IReadOnlyList<TrackSegment> more = otherNode != null ? graph.SegmentsConnectedTo(otherNode) : null;
                    if (more != null && more.Count == 2)
                        nearSegs.Add(more[0] == s ? more[1] : more[0]);
                }
            }
            Vector3 swPos = sw.Position;
            foreach (Car c in theirs)
            {
                if ((c.LocationF.segment != null && nearSegs.Contains(c.LocationF.segment) && Fuel.Flat(graph.GetPosition(c.LocationF), swPos) < foul)
                    || (c.LocationR.segment != null && nearSegs.Contains(c.LocationR.segment) && Fuel.Flat(graph.GetPosition(c.LocationR), swPos) < foul))
                    return true;
            }
            return false;
        }

        // Where to wait: the farthest passing siding on this train's route that it can be into before
        // the other train gets there, and that the other train's route goes through.
        private static Meet Choose(Graph graph, BaseLocomotive loco, List<Car> train, List<Leg> ours, BaseLocomotive other, List<Car> theirCars, List<Leg> theirs, float mph, out string why)
        {
            why = null;
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            var mine = new HashSet<Car>(train);
            var theirSegments = new Dictionary<TrackSegment, float>();
            foreach (Leg leg in theirs)
            {
                if (!theirSegments.ContainsKey(leg.Segment))
                    theirSegments[leg.Segment] = leg.At;
            }
            float ourSpeed = Mathf.Max(3f, mph * 0.447f * 0.8f);
            float theirSpeed = Speed(other);

            // Already standing in a siding the other train runs around: wait here.
            Meet holdInHere = null;
            if (loco.VelocityMphAbs < 5f)
            {
                Loop here = Turns.StandingIn(graph, train);
                if (here != null)
                {
                    var standing = new HashSet<TrackSegment>(train.SelectMany(c => new[] { c.LocationF.segment, c.LocationR.segment }));
                    bool theyGoRound = here.Around.Any(a => theirSegments.ContainsKey(a.segment));
                    bool theyHitUs = standing.Any(theirSegments.ContainsKey);
                    var siding = new HashSet<TrackSegment>(standing);
                    if (here.Track != null)
                        siding.UnionWith(here.Track);
                    siding.UnionWith(here.Around.Select(a => a.segment));
                    if (theyGoRound && !theyHitUs)
                        return new Meet { Other = other, Spot = null, Siding = siding, Where = Near(here.Center), OnSiding = true };
                    // If the other train opposes us on the single track ahead but stops or turns off
                    // before reaching this loop, hold here rather than leaving into single track or
                    // backing out to a siding behind us.
                    if (!theyGoRound && !theyHitUs)
                        holdInHere = new Meet { Other = other, Spot = null, Siding = siding, Where = Near(here.Center), OnSiding = true, Detail = "holding in loop until the single track ahead clears" };
                    // They're coming onto the track this train stands on (at a station with a track
                    // behind it, say) and not the other one: move over to the other track only when
                    // the other track is clear and the oncoming train is still far enough from the loop
                    // that we can pull out past the switch and reverse in before they reach the switch.
                    float room = here.AroundRoom(graph);
                    if (theyHitUs && !theyGoRound)
                    {
                        bool theyInLoop = theirCars != null && theirCars.Any(c => siding.Contains(c.LocationF.segment) || siding.Contains(c.LocationR.segment));
                        float theirsAt = siding.Where(theirSegments.ContainsKey).Select(s => theirSegments[s]).DefaultIfEmpty(0f).Min();
                        float loopLen = here.TrackLength > 0f ? here.TrackLength : here.AroundLength;
                        float moveOverTime = (loopLen * 0.5f + length * 2f) / 5f + Margin;
                        bool aroundClear = !OccupiedTrack(here.Around.Select(a => a.segment), mine);
                        if (room >= length && !theyInLoop && aroundClear && theirsAt / theirSpeed > moveOverTime)
                        {
                            float clearX = Wyes.ClearanceAt(graph, here.X);
                            Location spot = Wyes.AlongBack(here.Around, clearX + (room - length) * 0.5f);
                            string detail = $"standing on their track; moving over to the other track of the loop between {here.X.id} and {here.Y.id} ({here.AroundLength:0} m, room {room:0} m, train {length:0} m), stop at {Graph.LocationToString(spot)}";
                            return new Meet { Other = other, Spot = spot, Siding = siding, Where = Near(here.Center), OnSiding = true, Detail = detail };
                        }
                        if (room < length)
                            Journal.Info($"Conductor: {loco.DisplayName} stands on {other.DisplayName}'s track in the loop between {here.X.id} and {here.Y.id}, but the other track holds {room:0} m and the train is {length:0} m.");
                        else if (theyInLoop || theirsAt / theirSpeed <= moveOverTime)
                            Journal.Info($"Conductor: {loco.DisplayName} stands on {other.DisplayName}'s track in the loop between {here.X.id} and {here.Y.id}, but {other.DisplayName} is too close ({theirsAt:0} m) to pull out and switch tracks safely.");
                    }
                }
            }

            // Earliest leg of `ours` occupied by `theirCars`: any passing siding whose entry switch
            // lies at or after this is *behind* `other` (unreachable without driving through it).
            int otherAtIndex = int.MaxValue;
            if (theirCars != null)
            {
                var theirCarSegs = new HashSet<TrackSegment>();
                foreach (Car c in theirCars)
                {
                    if (c.LocationF.segment != null) theirCarSegs.Add(c.LocationF.segment);
                    if (c.LocationR.segment != null) theirCarSegs.Add(c.LocationR.segment);
                }
                for (int k = 0; k < ours.Count; k++)
                {
                    if (theirCarSegs.Contains(ours[k].Segment))
                    {
                        otherAtIndex = k;
                        break;
                    }
                }
            }

            var options = new List<(Meet meet, float at, bool inTime)>();
            foreach (Passing p in PassingSidings(graph, ours))
            {
                if (otherAtIndex <= p.EntryIndex)
                    continue;
                bool theyTakeOurs = p.Track.Any(theirSegments.ContainsKey);
                bool theyTakeOther = p.Around.Any(a => theirSegments.ContainsKey(a.segment));
                if (theyTakeOurs == theyTakeOther)
                    continue;
                // Wait on whichever track they don't take (provided no third train or cars occupy it).
                bool waitOnOther = theyTakeOurs;
                if (OccupiedTrack(waitOnOther ? p.Around.Select(a => a.segment) : p.Track, mine))
                    continue;
                float trackLen = waitOnOther ? p.AroundLength : p.TrackLength;
                float clearX = Wyes.ClearanceAt(graph, p.X);
                float clearY = Wyes.ClearanceAt(graph, p.Y);
                float spare = trackLen - clearX - clearY - length;
                if (spare < 0f)
                    continue;
                // Pull up to the clearance point near the exit switch ahead (`clearY` already adds
                // fouling margin beyond the switch points), walking strictly along the chosen track.
                float fromY = clearY;
                Location spot = Wyes.AlongBack(waitOnOther ? p.Around : p.TrackSteps, fromY);
                // In time: this train in and stopped before they reach the siding.
                float theirsAt = p.Track.Concat(p.Around.Select(a => a.segment)).Where(theirSegments.ContainsKey).Select(s => theirSegments[s]).DefaultIfEmpty(0f).Min();
                bool inTime = p.YAt / ourSpeed + Margin < theirsAt / theirSpeed;
                var siding = new HashSet<TrackSegment>(p.Track);
                siding.UnionWith(p.Around.Select(a => a.segment));
                string detail = $"switches {p.X.id} (clear {clearX:0} m) to {p.Y.id} (clear {clearY:0} m), track {trackLen:0} m, train {length:0} m, stop {fromY:0} m from {p.Y.id} at {Graph.LocationToString(spot)}";
                options.Add((new Meet { Other = other, Spot = spot, Siding = siding, Where = Near((p.X.Position + p.Y.Position) / 2f), OnSiding = waitOnOther, Detail = detail }, p.YAt, inTime));
            }
            if (options.Count == 0)
            {
                if (holdInHere != null)
                    return holdInHere;
                why = "there's no passing siding between them that fits the train";
                return null;
            }
            // The farthest one it can make in time, so the other train waits least; else the nearest.
            var timely = options.Where(o => o.inTime).ToList();
            return timely.Count > 0 ? timely.OrderByDescending(o => o.at).First().meet : options.OrderBy(o => o.at).First().meet;
        }

        // No siding ahead: back into the nearest passing siding behind the train, if it's nearer one
        // than the other train is (when that's a Conductor train too, it does the same sums and the
        // nearer one goes). Null, with why, when it's the other train's to do or there's none.
        private static Meet BackInto(Graph graph, BaseLocomotive loco, List<Car> train, List<Leg> ours, BaseLocomotive other, List<Car> theirs, List<Leg> theirPath, bool theyRun, out string why)
        {
            why = null;
            Meet mine = Behind(graph, loco, train, ours, other, theirPath, out float myDist);
            bool relaxed = false;
            bool deadlocked = mine == null && IsHeadOnDeadlock(graph, loco, ours, theirs, theirPath);
            if (deadlocked)
            {
                // Head-on deadlock: stopped or close on single track facing the other train, whose
                // way on is truncated at our position so it runs through no siding behind us. Off
                // the main is the point: retry relaxed and let the nearer (or lower-id) train back up.
                mine = Behind(graph, loco, train, ours, other, theirPath, out myDist, relaxed: true);
                relaxed = mine != null;
            }
            if (theyRun)
            {
                List<Leg> theirRoute = PlannedRouteOf(other, theirs, LookAhead);
                List<Leg> ourPath = PathOf(loco, train);
                float theirDist = float.MaxValue;
                Meet theirs2 = theirRoute == null || ourPath == null ? null : Behind(graph, other, theirs, theirRoute, loco, ourPath, out theirDist);
                if (theirs2 == null && relaxed && theirRoute != null && ourPath != null)
                    theirs2 = Behind(graph, other, theirs, theirRoute, loco, ourPath, out theirDist, relaxed: true);
                if (theirs2 != null && (mine == null || theirDist < myDist || (Mathf.Approximately(theirDist, myDist) && string.CompareOrdinal(other.id, loco.id) < 0)))
                {
                    why = $"there's no passing siding between them that fits the train, and {other.DisplayName} is nearer one behind it ({theirs2.Where}), so it backs up";
                    return null;
                }
            }
            if (mine == null)
            {
                if (deadlocked)
                    why = "there's no passing siding between them, or behind it, that fits the train";
                return null;
            }
            mine.Detail = $"backing {myDist:0} m into the siding behind: {mine.Detail}";
            Journal.Info($"Conductor: {loco.DisplayName} has no siding ahead to meet {other.DisplayName}; backing into the one behind at {mine.Where}.");
            return mine;
        }

        // True when we're actually blocked/deadlocked or closing in on `other` on single track (so a
        // relaxed backup into a siding behind us is warranted), rather than `other` simply switching
        // or backing into a spur a mile ahead of us while we're rolling along.
        private static bool IsHeadOnDeadlock(Graph graph, BaseLocomotive loco, List<Leg> ours, List<Car> theirs, List<Leg> theirPath)
        {
            if (loco.IsStopped(2f))
                return true;
            if (theirs != null)
            {
                var theirCarSegs = new HashSet<TrackSegment>();
                foreach (Car c in theirs)
                {
                    if (c.LocationF.segment != null) theirCarSegs.Add(c.LocationF.segment);
                    if (c.LocationR.segment != null) theirCarSegs.Add(c.LocationR.segment);
                }
                foreach (Leg leg in ours)
                {
                    if (leg.At > 500f)
                        break;
                    if (leg.Segment != null && theirCarSegs.Contains(leg.Segment))
                        return true;
                }
            }
            if (theirPath != null && theirPath.Count > 0)
            {
                Leg last = theirPath[theirPath.Count - 1];
                Vector3 endPos = last.Exit != null ? last.Exit.Position
                    : last.Segment != null ? (last.Segment.a.Position + last.Segment.b.Position) * 0.5f : Vector3.zero;
                if (endPos != Vector3.zero && Fuel.Flat(graph.GetPosition(loco.LocationF), endPos) < 250f)
                    return true;
            }
            return false;
        }

        // The nearest passing siding behind the train that it fits in, with the other train's way
        // through it on one track: where to stop on the other track, and how far back it is.
        private static Meet Behind(Graph graph, BaseLocomotive loco, List<Car> train, List<Leg> ours, BaseLocomotive other, List<Leg> theirs, out float distance, bool relaxed = false)
        {
            distance = float.MaxValue;
            if (ours == null || ours.Count == 0 || theirs == null)
                return null;
            // The train's lead end is on its route's first segment; back along the track from the other end.
            Location endA = train[0].LocationFor(Car.LogicalEnd.A);
            Location endB = train[train.Count - 1].LocationFor(Car.LogicalEnd.B);
            TrackSegment ahead = ours[0].Segment;
            Vector3 aheadAt = ours[0].Exit != null ? ours[0].Exit.Position : graph.GetPosition(endA);
            bool aLeads = endA.segment == ahead && endB.segment != ahead
                || (endA.segment == ahead) == (endB.segment == ahead) && Vector3.Distance(graph.GetPosition(endA), aheadAt) < Vector3.Distance(graph.GetPosition(endB), aheadAt);
            // Use the rearmost car's own outward tangent (immune to curves bending the whole train).
            Car rearCar = aLeads ? train[train.Count - 1] : train[0];
            Location rear = aLeads ? rearCar.LocationFor(Car.LogicalEnd.B) : rearCar.LocationFor(Car.LogicalEnd.A);
            Location rearIn = aLeads ? rearCar.LocationFor(Car.LogicalEnd.A) : rearCar.LocationFor(Car.LogicalEnd.B);
            Vector3 back = graph.GetPosition(rear) - graph.GetPosition(rearIn);
            TrackSegment seg = rear.segment;
            TrackNode toward = Vector3.Dot(seg.a.Position - graph.GetPosition(rear), back) >= Vector3.Dot(seg.b.Position - graph.GetPosition(rear), back) ? seg.a : seg.b;
            // Follow the main line behind the train (not thrown spur switches) so we never miss a passing siding.
            List<Leg> behind = Follow(graph, seg, toward, 6000f, followMain: true);
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            var mine = new HashSet<Car>(train);
            var theirSegments = new HashSet<TrackSegment>(theirs.Select(l => l.Segment));
            bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
            foreach (Passing p in PassingSidings(graph, behind))
            {
                bool theyTakeTrack = p.Track.Any(theirSegments.Contains);
                bool theyTakeAround = p.Around.Any(a => theirSegments.Contains(a.segment));
                // Their way on has to come through here, on one track; wait on the other.
                // Relaxed (head-on deadlock): the other train is stopped right in front of us
                // with its way on truncated at our position, so it runs through neither track.
                // Let the train back into the siding behind anyway — off the main is the point.
                // Still skip when it's genuinely ambiguous (their way on both tracks).
                if (theyTakeTrack && theyTakeAround || !relaxed && theyTakeTrack == theyTakeAround)
                    continue;
                // Normally wait on whichever track their way on does NOT use. In the relaxed
                // case their (truncated) way on uses neither; our own reverse path runs along
                // the main line (Track), so the siding to wait in is Around.
                bool onAround = relaxed && !theyTakeTrack && !theyTakeAround || theyTakeTrack;
                if (OccupiedTrack(onAround ? p.Around.Select(a => a.segment) : p.Track, mine))
                    continue;
                float trackLen = onAround ? p.AroundLength : p.TrackLength;
                float clearX = Wyes.ClearanceAt(graph, p.X), clearY = Wyes.ClearanceAt(graph, p.Y);
                float spare = trackLen - clearX - clearY - length;
                if (spare < 0f)
                    continue;
                // Back in just far enough to put the front end at `clearX` short of the near exit
                // switch `p.X` (rear end sits `clearY + spare` short of `p.Y`), minimizing backup
                // distance and keeping the nose ready at the switch ahead.
                float fromY = clearY + spare;
                Location spot = Wyes.AlongBack(onAround ? p.Around : p.TrackSteps, fromY);
                // Verify the reverse path into this siding is actually routable (not blocked behind us).
                bool routable;
                LogRouteRefusals.Suppress = true;
                try
                {
                    routable = AutoEngineerPlanner.TryPlanRoute(loco, train, length, forward,
                        new OrderWaypoint(Graph.LocationToString(spot), null), graph, out _, out _, out _, out _, out _);
                }
                finally
                {
                    LogRouteRefusals.Suppress = false;
                }
                if (!routable)
                    continue;
                var siding = new HashSet<TrackSegment>(p.Track);
                siding.UnionWith(p.Around.Select(a => a.segment));
                distance = p.YAt;
                return new Meet
                {
                    Other = other, Spot = spot, Siding = siding, Where = Near((p.X.Position + p.Y.Position) / 2f), OnSiding = true,
                    Detail = $"switches {p.X.id} (clear {clearX:0} m) to {p.Y.id} (clear {clearY:0} m), track {trackLen:0} m, train {length:0} m, stop {fromY:0} m from {p.Y.id} at {Graph.LocationToString(spot)}",
                };
            }
            return null;
        }

        // A passing siding on this train's route: in at switch X's points, along Track, out at switch Y
        // from its branch side, with Around the other way from X to Y.
        private sealed class Passing
        {
            public TrackNode X, Y;
            public int EntryIndex;
            public List<TrackSegment> Track;
            public List<(TrackNode from, TrackSegment segment)> TrackSteps;
            public float TrackLength;
            public List<(TrackNode from, TrackSegment segment)> Around;
            public float AroundLength;
            // How far along the route the train is out past Y.
            public float YAt;
        }

        private static IEnumerable<Passing> PassingSidings(Graph graph, List<Leg> route)
        {
            for (int i = 0; i + 1 < route.Count; i++)
            {
                TrackNode x = route[i].Exit;
                if (x == null || !graph.IsSwitch(x) || !graph.DecodeSwitchAt(x, out TrackSegment xEnter, out TrackSegment xa, out TrackSegment xb) || route[i].Segment != xEnter)
                    continue;
                TrackSegment taken = route[i + 1].Segment;
                TrackSegment xOther = taken == xa ? xb : taken == xb ? xa : null;
                if (xOther == null)
                    continue;
                var track = new List<TrackSegment>();
                var trackSteps = new List<(TrackNode from, TrackSegment segment)>();
                TrackNode cur = x;
                float trackLength = 0f;
                for (int j = i + 1; j < route.Count && trackLength < 2500f; j++)
                {
                    TrackSegment seg = route[j].Segment;
                    if (seg.a != cur && seg.b != cur)
                        break;
                    track.Add(seg);
                    trackSteps.Add((cur, seg));
                    cur = seg.GetOtherNode(cur);
                    trackLength += seg.GetLength();
                    TrackNode y = route[j].Exit;
                    if (y == null || y != cur || j + 1 >= route.Count || !graph.IsSwitch(y) || !graph.DecodeSwitchAt(y, out TrackSegment yEnter, out TrackSegment ya, out TrackSegment yb))
                        continue;
                    if (route[j + 1].Segment != yEnter || (seg != ya && seg != yb))
                        continue;
                    TrackSegment yOther = seg == ya ? yb : ya;
                    var around = Turns.WayRound(graph, x, xOther, y, yOther, new HashSet<TrackSegment>(track), out float aroundLength);
                    if (around == null || aroundLength > trackLength * 2f + 300f)
                        continue;
                    yield return new Passing
                    {
                        X = x, Y = y,
                        EntryIndex = i,
                        Track = new List<TrackSegment>(track),
                        TrackSteps = new List<(TrackNode from, TrackSegment segment)>(trackSteps),
                        TrackLength = trackLength,
                        Around = around, AroundLength = aroundLength,
                        YAt = route[j + 1].At,
                    };
                    break;
                }
            }
        }

        // Segments of our route currently occupied by another train stopped in a meet with a third
        // train, returned as opposing legs so we route around it onto a free siding track.
        private static List<Leg> OccupiedPath(List<Leg> ours, List<Car> theirs)
        {
            var occupied = new HashSet<TrackSegment>();
            foreach (Car c in theirs)
            {
                if (c.LocationF.segment != null) occupied.Add(c.LocationF.segment);
                if (c.LocationR.segment != null) occupied.Add(c.LocationR.segment);
            }
            var legs = new List<Leg>();
            foreach (Leg leg in ours)
            {
                if (leg.Segment != null && leg.Exit != null && occupied.Contains(leg.Segment))
                    legs.Add(new Leg { Segment = leg.Segment, Exit = leg.Segment.GetOtherNode(leg.Exit), At = 0f });
            }
            return legs.Count > 0 ? legs : null;
        }

        // Whether any car outside this train stands on any of these track segments.
        private static bool OccupiedTrack(IEnumerable<TrackSegment> segments, HashSet<Car> mine)
        {
            var segs = new HashSet<TrackSegment>(segments);
            return TrainController.Shared.Cars.Any(c => !mine.Contains(c) && !c.IsInBardo
                && (segs.Contains(c.LocationF.segment) || segs.Contains(c.LocationR.segment)));
        }

        // Whether two ways on cross some of the same track in opposite directions.
        private static bool Opposing(List<Leg> ours, List<Leg> theirs)
        {
            var exits = new Dictionary<TrackSegment, TrackNode>();
            foreach (Leg leg in theirs)
            {
                if (leg.Exit != null && !exits.ContainsKey(leg.Segment))
                    exits[leg.Segment] = leg.Exit;
            }
            return ours.Any(l => l.Exit != null && exits.TryGetValue(l.Segment, out TrackNode exit) && exit != l.Exit);
        }

        // A train's way on: its Auto Engineer route when it has one, otherwise along the switches as
        // they lie in the direction it's moving or ordered. Null when it's standing still.
        private static List<Leg> PathOf(BaseLocomotive loco, List<Car> train)
        {
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            if (ae.Mode == AutoEngineerMode.Waypoint)
            {
                if (ae.Orders.Waypoint.HasValue)
                    return PlannedRouteOf(loco, train, LookAhead, true);
                // Waypoint Queue Plus look-ahead: if between queued waypoints, peek at the next queued target.
                string[] queued = WaypointQueueGuard.GetQueuedLocationStrings(loco, 1);
                if (queued.Length > 0)
                {
                    try
                    {
                        Location nextLoc = Graph.Shared.ResolveLocationString(queued[0]);
                        List<RouteSearch.Step> steps = Graph.Shared.Current.FindRoute(loco.LocationF, nextLoc, HeuristicCosts.AutoEngineer, false, 0f, 0f, 1500);
                        if (steps != null && steps.Count >= 2)
                        {
                            var qLegs = new List<Leg>();
                            float qAt = 0f;
                            for (int i = 1; i < steps.Count && qAt < LookAhead; i++)
                            {
                                if (steps[i].LeadingEnd != steps[i - 1].LeadingEnd && qAt > 2f)
                                    break;
                                TrackSegment seg = steps[i].Location.segment;
                                if (seg == null) continue;
                                qLegs.Add(new Leg { Segment = seg, Exit = steps[i].Node, At = qAt });
                                qAt += seg.GetLength();
                            }
                            if (qLegs.Count > 0)
                                return qLegs;
                        }
                    }
                    catch { }
                }
                return null;
            }
            float v = loco.velocity;
            if (Mathf.Abs(v) < 0.5f)
            {
                if (ae.Mode != AutoEngineerMode.Road || ae.Orders.MaxSpeedMph == 0)
                    return null;
                v = ae.Orders.Forward ? 1f : -1f;
            }
            Graph graph = Graph.Shared;
            Vector3 heading = (graph.GetPosition(loco.LocationF) - graph.GetPosition(loco.LocationR)) * Mathf.Sign(v);
            Location endA = train[0].LocationFor(Car.LogicalEnd.A);
            Location endB = train[train.Count - 1].LocationFor(Car.LogicalEnd.B);
            Location lead = Vector3.Dot(graph.GetPosition(endA), heading) >= Vector3.Dot(graph.GetPosition(endB), heading) ? endA : endB;
            TrackSegment segment = lead.segment;
            TrackNode toward = Vector3.Dot(segment.a.Position, heading) >= Vector3.Dot(segment.b.Position, heading) ? segment.a : segment.b;
            return Follow(graph, segment, toward, FollowAhead);
        }

        // Along the track from a segment out by one of its nodes, through switches as they lie (or
        // along the main/priority open route when followMain is true).
        private static List<Leg> Follow(Graph graph, TrackSegment segment, TrackNode toward, float limit, bool followMain = false)
        {
            var legs = new List<Leg>();
            float at = 0f;
            for (int guard = 0; guard < 500 && segment != null && at < limit; guard++)
            {
                legs.Add(new Leg { Segment = segment, Exit = toward, At = at });
                at += segment.GetLength();
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(toward);
                TrackSegment next = null;
                if (graph.IsSwitch(toward) && graph.DecodeSwitchAt(toward, out TrackSegment enter, out _, out _))
                {
                    if (segment == enter)
                    {
                        if (followMain)
                        {
                            next = Wyes.OnwardFromPoints(graph, toward, enter);
                            if (next != null && (!next.GroupEnabled || !next.Available))
                            {
                                graph.SegmentsReachableFrom(enter, enter.EndForNode(toward), out TrackSegment normal, out TrackSegment reversed);
                                TrackSegment alt = next == normal ? reversed : normal;
                                if (alt != null && alt.GroupEnabled && alt.Available)
                                    next = alt;
                            }
                        }
                        else
                        {
                            graph.SegmentsReachableFrom(enter, enter.EndForNode(toward), out TrackSegment normal, out TrackSegment reversed);
                            next = toward.isThrown ? reversed : normal;
                        }
                    }
                    else
                    {
                        next = enter;
                    }
                }
                else if (connected.Count == 2)
                {
                    next = connected[0] == segment ? connected[1] : connected[0];
                }
                if (next == null)
                    break;
                TrackNode beyond = next.GetOtherNode(toward);
                segment = next;
                toward = beyond;
            }
            return legs;
        }

        // Whether the Auto Engineer currently holds a planned route for this locomotive.
        public static bool HasRoute(BaseLocomotive loco) => RouteOf(loco, 50f) != null;

        // Whether `loco`'s current cached Auto Engineer route has another train/car sitting on it
        // (or fouling a switch along it) within 800 m ahead, AND a fresh car-aware route to `waypoint`
        // exists that genuinely goes around those blocking cars without a wild detour. Railroader's
        // AutoEngineerPlanner does not auto-rebuild a cached route while the train is still on it,
        // so without this check a train will follow a backing MOW train into a siding area and wait
        // behind its bumper forever instead of taking the open parallel track.
        public static bool HasBypassRoute(BaseLocomotive loco, OrderWaypoint waypoint, out string blockerName)
        {
            blockerName = null;
            Graph graph = Graph.Shared;
            if (graph == null || TrainController.Shared == null)
                return false;
            List<Leg> cached = RouteOf(loco, 800f, untilReversal: false);
            if (cached == null || cached.Count == 0)
                return false;

            List<Car> mine = loco.EnumerateCoupled().ToList();
            var mineSet = new HashSet<Car>(mine);
            var cachedSegs = new HashSet<TrackSegment>();
            var cachedSwitches = new HashSet<TrackNode>();
            foreach (Leg leg in cached)
            {
                if (leg.Segment != null)
                    cachedSegs.Add(leg.Segment);
                if (leg.Exit != null && graph.IsSwitch(leg.Exit))
                    cachedSwitches.Add(leg.Exit);
            }

            bool locoStopped = loco.IsStopped(2f);
            var blockerSegs = new HashSet<TrackSegment>();
            foreach (Car c in TrainController.Shared.Cars)
            {
                if (c == null || c.IsInBardo || mineSet.Contains(c))
                    continue;
                if (!locoStopped && Mathf.Abs(c.velocity) >= 1f)
                    continue;
                bool onCached = (c.LocationF.segment != null && cachedSegs.Contains(c.LocationF.segment))
                    || (c.LocationR.segment != null && cachedSegs.Contains(c.LocationR.segment));
                bool foulsCached = !onCached && cachedSwitches.Count > 0 && cachedSwitches.Any(sw => FoulsSwitch(graph, sw, new List<Car> { c }));
                if (!onCached && !foulsCached)
                    continue;
                if (blockerName == null)
                    blockerName = c.DisplayName;
                if (c.LocationF.segment != null) blockerSegs.Add(c.LocationF.segment);
                if (c.LocationR.segment != null) blockerSegs.Add(c.LocationR.segment);
            }
            if (blockerSegs.Count == 0)
                return false;

            float cachedFullDist = FullRouteDistance(loco);
            float length = AutoEngineerPlanner.CalculateTotalLength(mine);
            bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
            List<RouteSearch.Step> freshSteps;
            float freshDist;
            bool ok;
            LogRouteRefusals.Suppress = true;
            try
            {
                ok = AutoEngineerPlanner.TryPlanRoute(loco, mine, length, forward, waypoint, graph,
                    out _, out freshSteps, out _, out freshDist, out _);
            }
            catch (System.Exception)
            {
                return false;
            }
            finally
            {
                LogRouteRefusals.Suppress = false;
            }
            if (!ok || freshSteps == null || freshSteps.Count < 2)
                return false;
            if (cachedFullDist > 0f && freshDist > cachedFullDist + 2000f)
                return false;

            // Only rebuild if the fresh route actually avoids the blocking car segments.
            for (int i = 1; i < freshSteps.Count; i++)
            {
                TrackSegment seg = freshSteps[i].Location.segment;
                if (seg != null && blockerSegs.Contains(seg))
                    return false;
            }
            return true;
        }

        private static float FullRouteDistance(BaseLocomotive loco)
        {
            AutoEngineerPlanner planner = loco.AutoEngineerPlanner;
            if (planner == null)
                return 0f;
            List<RouteSearch.Step> route = RouteField(planner);
            if (route == null || route.Count < 2)
                return 0f;
            int start = Mathf.Clamp(StartField(planner), 0, route.Count - 1);
            float total = 0f;
            for (int i = start + 1; i < route.Count; i++)
                total += Mathf.Abs(route[i].Distance);
            return total;
        }

        // A waypoint train's route ahead: uses the Auto Engineer's live cached route when present and
        // not truncated right in front of a blocker; otherwise plans a car-ignoring route to its active
        // waypoint so two trains stopped nose-to-nose on single track still see each other's full path
        // and resolve who backs into a siding.
        private static List<Leg> PlannedRouteOf(BaseLocomotive loco, List<Car> train, float limit, bool untilReversal = false)
        {
            List<Leg> live = RouteOf(loco, limit, untilReversal);
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            if (ae.Mode != AutoEngineerMode.Waypoint || !ae.Orders.Waypoint.HasValue)
                return live;
            Graph graph = Graph.Shared;
            if (graph == null)
                return live;
            Location target;
            try
            {
                target = graph.ResolveLocationString(ae.Orders.Waypoint.Value.LocationString);
            }
            catch (System.Exception)
            {
                return live;
            }
            if (live != null && live.Count > 0)
            {
                float liveDist = live[live.Count - 1].At + (live[live.Count - 1].Segment != null ? live[live.Count - 1].Segment.GetLength() : 0f);
                if (liveDist >= 300f || Fuel.Flat(graph.GetPosition(loco.LocationF), graph.GetPosition(target)) <= 350f)
                    return live;
            }
            try
            {
                bool stopped = loco.IsStopped();
                bool fwd = stopped ? ae.Orders.Forward : loco.velocity >= 0f;
                Location start;
                ConsistEnd startEnd;
                if (loco.EndToLogical(fwd ? Car.End.F : Car.End.R) == Car.LogicalEnd.A)
                {
                    start = loco.EnumerateCoupled(Car.LogicalEnd.A).First().WheelBoundsA;
                    startEnd = ConsistEnd.A;
                }
                else
                {
                    start = loco.EnumerateCoupled(Car.LogicalEnd.B).First().WheelBoundsB.Flipped();
                    startEnd = ConsistEnd.B;
                }
                var steps = new List<RouteSearch.Step>();
                float length = AutoEngineerPlanner.CalculateTotalLength(train);
                if (!graph.FindRoute(start, target, HeuristicCosts.AutoEngineer, steps, out _, false, length, 0f, 5000, null, null, null, false, startEnd)
                    || steps.Count < 2)
                    return live;
                var legs = new List<Leg>();
                float at = 0f;
                for (int i = 1; i < steps.Count && at < limit; i++)
                {
                    if (untilReversal && steps[i].LeadingEnd != steps[i - 1].LeadingEnd && at > 2f)
                        break;
                    TrackSegment seg = steps[i].Location.segment;
                    if (seg == null)
                        continue;
                    legs.Add(new Leg { Segment = seg, Exit = steps[i].Node, At = at });
                    at += seg.GetLength();
                }
                return legs.Count > 0 ? legs : live;
            }
            catch (System.Exception)
            {
                return live;
            }
        }

        // The rest of a train's Auto Engineer route, as far as this.
        // untilReversal: stop where the train changes direction (a switching move doesn't come on past it).
        private static List<Leg> RouteOf(BaseLocomotive loco, float limit, bool untilReversal = false)
        {
            AutoEngineerPlanner planner = loco.AutoEngineerPlanner;
            if (planner == null)
                return null;
            List<RouteSearch.Step> route = RouteField(planner);
            if (route == null || route.Count < 2)
                return null;
            int start = Mathf.Clamp(StartField(planner), 0, route.Count - 1);
            var legs = new List<Leg>();
            float at = 0f;
            for (int i = start + 1; i < route.Count && at < limit; i++)
            {
                if (untilReversal && route[i].LeadingEnd != route[i - 1].LeadingEnd && at > 2f)
                    break;
                TrackSegment segment = route[i].Location.segment;
                if (segment == null)
                    continue;
                legs.Add(new Leg { Segment = segment, Exit = route[i].Node, At = at });
                at += segment.GetLength();
            }
            return legs;
        }

        // How fast a train may come on, in meters a second.
        private static float Speed(BaseLocomotive loco)
        {
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            float ordered = ae.Mode != AutoEngineerMode.Off ? ae.Orders.MaxSpeedMph * 0.447f : 0f;
            return Mathf.Max(5f, Mathf.Abs(loco.velocity), ordered);
        }

        private static string Near(Vector3 at)
        {
            var stop = Wyes.NearestStop(at);
            return stop != null ? stop.DisplayName : "the siding";
        }
    }
}
