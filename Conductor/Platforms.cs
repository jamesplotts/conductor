using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Helpers;
using Model;
using Model.AI;
using Model.Ops;
using Track;
using Track.Search;
using UI.EngineControls;
using UnityEngine;

namespace Conductor
{
    // Where a train should stop at a station. Deducing from the track graph (never hardcoded per map):
    // - Which end of the platform is the entry vs far end (dead ends and actual route, not straight line)
    // - Which end of the train leads on arrival (even after curves or switchbacks)
    // - How far past the platform end the engine may safely run, staying clear of dead-end bumpers
    //   and facing switch points while running through trailing switches
    // - Where a station has a passing siding beside the main line, taking the siding only when the
    //   whole train fits clear of both switches AND at least one coach sits on the platform track.
    internal static class Platforms
    {
        // Keep this far short of a dead-end bumper so the Auto Engineer never gets an unreachable
        // 0 m bumper waypoint.
        private const float BumperClearance = 5f;
        // Keep this far short of a facing switch's points past the platform.
        private const float FacingSwitchClearance = 4f;

        // Whether the last StopAt chose a siding, for the status line.
        public static bool LastWasSiding;
        // How the last StopAt chose its spot, for the log while chasing stops that miss the platform.
        public static string LastWhy = "";
        private static string P(Graph g, Location l) { Vector3 v = g.GetPosition(l); return $"{l.segment?.id}|{l.end}|{l.distance:0.0} ({v.x:0},{v.z:0})"; }

        public static void Forget()
        {
            Agents.Clear();
            _agentsAt = -999f;
        }

        public static Location? StopAt(PassengerStop stop, BaseLocomotive loco, bool preferSiding, string chosenSpanId = null, PassengerStop nextStop = null)
        {
            LastWasSiding = false;
            LastWhy = "";
            List<TrackSpan> spans = stop.TrackSpans.Where(s => s != null && s.lower.HasValue && s.upper.HasValue).ToList();
            if (spans.Count == 0)
                return null;
            Graph graph = Graph.Shared;
            List<Car> train = loco.EnumerateCoupled().ToList();
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            List<TrackSpan> ordered = spans.Count == 1 ? spans : OrderMainFirst(graph, stop, spans);
            var scores = spans.ToDictionary(s => s, s => TrackScore(graph, s));

            if (!string.IsNullOrEmpty(chosenSpanId))
            {
                TrackSpan picked = spans.FirstOrDefault(s => s.id == chosenSpanId);
                if (picked != null)
                {
                    bool isSiding = picked != ordered[0] && scores[picked] >= scores[ordered[0]];
                    LastWhy = $"{spans.Count} platform track(s); picked {picked.id} ({P(graph, picked.lower.Value)} to {P(graph, picked.upper.Value)}, {picked.Length:0} m); "
                        + $"train {length:0} m, ends {P(graph, train[0].LocationFor(Car.LogicalEnd.A))} and {P(graph, train[train.Count - 1].LocationFor(Car.LogicalEnd.B))}; ";
                    if (isSiding)
                    {
                        SidingInfo siding = Siding(graph, picked);
                        if (siding != null && siding.Room >= length)
                        {
                            Location? spot = InSiding(graph, stop, picked, siding, loco, train, length);
                            if (spot.HasValue)
                            {
                                LastWasSiding = true;
                                return spot;
                            }
                        }
                    }
                    LastWasSiding = isSiding;
                    return StopOnSpan(graph, stop, picked, loco, train, length);
                }
            }

            // At junction stations (such as Alarka Junction) where different platform tracks lead to
            // different lines, keep only the tracks that allow a direct non-reversing through-route
            // from the train onward to the next stop.
            List<TrackSpan> candidates = spans;
            if (spans.Count > 1)
            {
                var trainSegs = new HashSet<TrackSegment>();
                foreach (Car c in train)
                {
                    if (c.LocationF.segment != null) trainSegs.Add(c.LocationF.segment);
                    if (c.LocationR.segment != null) trainSegs.Add(c.LocationR.segment);
                }
                var nextSegs = new HashSet<TrackSegment>();
                if (nextStop != null && nextStop.identifier != stop.identifier)
                {
                    foreach (TrackSpan ns in nextStop.TrackSpans.Where(s => s != null))
                    {
                        foreach (TrackSegment seg in ns.GetSegments().Where(seg => seg != null))
                            nextSegs.Add(seg);
                    }
                }
                var through = spans.ToDictionary(s => s, s => ThroughScore(graph, s, trainSegs, nextSegs));
                int bestThrough = through.Values.Max();
                if (bestThrough > 0 && through.Values.Any(v => v < bestThrough))
                {
                    candidates = spans.Where(s => through[s] == bestThrough).ToList();
                    ordered = ordered.Where(s => through[s] == bestThrough).ToList();
                }
            }

            var candidatesList = new List<(TrackSpan span, Location spot, bool isSiding, string why)>();
            var addedSpans = new HashSet<TrackSpan>();
            if (preferSiding && candidates.Count > 1)
            {
                var sidings = candidates.Select(s => (span: s, siding: Siding(graph, s)))
                    .Where(x => x.siding != null && x.siding.Room >= length)
                    .OrderByDescending(x => x.siding.Score).ThenByDescending(x => x.span.Length).ToList();
                // Only when another candidate platform track is more main-line-like, so there's a main to keep clear.
                foreach (var candidate in sidings)
                {
                    if (!candidates.Any(s => s != candidate.span && scores[s] < candidate.siding.Score))
                        continue;
                    LastWhy = "";
                    Location? spot = InSiding(graph, stop, candidate.span, candidate.siding, loco, train, length);
                    if (spot.HasValue)
                    {
                        candidatesList.Add((candidate.span, spot.Value, true, LastWhy));
                        addedSpans.Add(candidate.span);
                    }
                }
            }
            // Main line first, then any other candidate platform tracks as fallback when the preferred track is occupied.
            foreach (TrackSpan span in ordered)
            {
                if (addedSpans.Contains(span))
                    continue;
                LastWhy = $"{spans.Count} platform track(s); using {P(graph, span.lower.Value)} to {P(graph, span.upper.Value)}, {span.Length:0} m; "
                    + $"train {length:0} m, ends {P(graph, train[0].LocationFor(Car.LogicalEnd.A))} and {P(graph, train[train.Count - 1].LocationFor(Car.LogicalEnd.B))}; ";
                Location spot = StopOnSpan(graph, stop, span, loco, train, length);
                bool isSiding = span != ordered[0] && scores[span] > scores[ordered[0]];
                candidatesList.Add((span, spot, isSiding, LastWhy));
                addedSpans.Add(span);
            }
            if (candidatesList.Count == 0)
                return null;

            var chosenCand = candidatesList[0];
            if (candidatesList.Count > 1)
            {
                var mine = new HashSet<Car>(train);
                int freeRoutable = -1, freeAny = -1;
                for (int ci = 0; ci < candidatesList.Count; ci++)
                {
                    var c = candidatesList[ci];
                    if (TrackOccupied(graph, c.span, c.spot, mine))
                        continue;
                    if (freeAny < 0)
                        freeAny = ci;
                    if (CanRouteTo(loco, train, length, c.spot))
                    {
                        freeRoutable = ci;
                        break;
                    }
                }
                int pick = freeRoutable >= 0 ? freeRoutable : freeAny >= 0 ? freeAny : 0;
                chosenCand = candidatesList[pick];
                if (pick > 0)
                    chosenCand.why += " (avoided occupied/blocked preferred track)";
            }
            LastWasSiding = chosenCand.isSiding;
            LastWhy = chosenCand.why;
            return chosenCand.spot;
        }

        // Whether any car outside `mine` stands on `span`, on `spot.segment`, or on the plain track
        // extending from either end of `span` to its bounding switches.
        private static bool TrackOccupied(Graph graph, TrackSpan span, Location spot, HashSet<Car> mine)
        {
            if (TrainController.Shared == null)
                return false;
            var segs = new HashSet<TrackSegment>(span.GetSegments().Where(s => s != null));
            if (spot.segment != null)
                segs.Add(spot.segment);
            SpanChain chain = SpanChain.Build(graph, span);
            if (chain != null)
            {
                PlainWalk back = WalkPlainToSwitch(graph, chain.First.Enter, chain.First.Segment, chain.First.StartDist);
                PlainWalk fwd = WalkPlainToSwitch(graph, chain.Last.Exit, chain.Last.Segment, chain.Last.Segment.GetLength() - chain.Last.EndDist);
                segs.UnionWith(back.SegmentsBeyond);
                segs.UnionWith(fwd.SegmentsBeyond);
            }
            return TrainController.Shared.Cars.Any(c => !mine.Contains(c) && !c.IsInBardo
                && ((c.LocationF.segment != null && segs.Contains(c.LocationF.segment))
                    || (c.LocationR.segment != null && segs.Contains(c.LocationR.segment))));
        }

        private static bool CanRouteTo(BaseLocomotive loco, List<Car> train, float length, Location spot)
        {
            LogRouteRefusals.Suppress = true;
            try
            {
                bool forward = new AutoEngineerPersistence(loco.KeyValueObject).Orders.Forward;
                return AutoEngineerPlanner.TryPlanRoute(loco, train, length, forward,
                    new OrderWaypoint(Graph.LocationToString(spot), null), Graph.Shared,
                    out _, out _, out _, out _, out _);
            }
            catch (System.Exception)
            {
                return true;
            }
            finally
            {
                LogRouteRefusals.Suppress = false;
            }
        }

        // Choices for a station with more than one platform track, ordered main-first.
        public static List<(string id, string label)> DescribeTracks(PassengerStop stop)
        {
            var result = new List<(string, string)>();
            if (stop == null)
                return result;
            Graph graph = Graph.Shared;
            if (graph == null)
                return result;
            List<TrackSpan> spans = stop.TrackSpans.Where(s => s != null && s.lower.HasValue && s.upper.HasValue).ToList();
            if (spans.Count < 2)
                return result;
            List<TrackSpan> ordered = OrderMainFirst(graph, stop, spans);
            Vector3? building = BuildingPoint(stop);
            float[] dists = ordered.Select(s => DepotDistance(s, building)).ToArray();
            bool distinctDist = building.HasValue && dists.Max() - dists.Min() > 1.5f;
            int nearestIdx = 0, farthestIdx = 0;
            for (int i = 1; i < dists.Length; i++)
            {
                if (dists[i] < dists[nearestIdx]) nearestIdx = i;
                if (dists[i] > dists[farthestIdx]) farthestIdx = i;
            }
            int mainScore = TrackScore(graph, ordered[0]);
            for (int i = 0; i < ordered.Count; i++)
            {
                TrackSpan s = ordered[i];
                string kind = i == 0 ? "Main" : (TrackScore(graph, s) > mainScore ? "Siding" : $"Track {i + 1}");
                string where = "";
                if (distinctDist)
                    where = i == nearestIdx ? "by depot, " : (i == farthestIdx ? "away from depot, " : $"{dists[i]:0} m from depot, ");
                string label = ordered.Count == 2
                    ? $"{kind} ({where}{s.Length:0} m)"
                    : $"Track {i + 1} — {kind} ({where}{s.Length:0} m)";
                result.Add((s.id, label));
            }
            return result;
        }

        // Near the far end of a track span (e.g. an overnight repair track), seen along the track from
        // the train, staying clear of any dead-end bumper or facing switch. Also reports the usable
        // distance from the span's entry end to that stopping point.
        public static Location FarEndFor(TrackSpan span, BaseLocomotive loco, out float usable)
        {
            Graph graph = Graph.Shared;
            List<Car> train = loco.EnumerateCoupled().ToList();
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            SpanChain chain = SpanChain.Build(graph, span);
            if (chain == null)
            {
                usable = 0f;
                return span.lower.Value;
            }
            Approach approach = DeduceApproach(graph, chain, loco, train, length);
            if (!approach.UpperFar)
                chain = chain.Reversed();
            OutwardPath past = WalkOutward(graph, chain, BumperClearance);
            float total = chain.Length;
            float inset = Mathf.Min(1f, total / 4f);
            float minBackoff = -Mathf.Min(BumperClearance, total / 2f);
            float target = Mathf.Clamp(Mathf.Min(total - inset, total + Mathf.Max(minBackoff, past.Limit)), 0f, total);
            usable = target;
            return PointAt(chain, past, target);
        }

        // Departing spot on `here`'s platform facing `next` with `leadingEnd` at the front: returns
        // the nose location `mark` (oriented in the departing direction), the trailing `bodyToward`,
        // whether a siding was chosen, and preferred body junction turns along the span / main line.
        public static bool TryDepartingSpot(PassengerStop here, PassengerStop next, BaseLocomotive loco,
            bool preferSiding, string chosenSpanId, ConsistEnd leadingEnd,
            out Location mark, out BodyToward bodyToward, out bool isSiding, out List<JunctionTurn> preferredTurns)
        {
            mark = default;
            bodyToward = BodyToward.Unspecified;
            isSiding = false;
            preferredTurns = null;
            if (here == null || next == null || loco == null || Graph.Shared == null)
                return false;
            List<TrackSpan> spans = here.TrackSpans.Where(s => s != null && s.lower.HasValue && s.upper.HasValue).ToList();
            if (spans.Count == 0)
                return false;
            Graph graph = Graph.Shared;
            List<Car> train = loco.EnumerateCoupled().ToList();
            float length = AutoEngineerPlanner.CalculateTotalLength(train);
            bool hasCoaches = train.Any(c => c.IsPassengerCar());
            List<TrackSpan> ordered = spans.Count == 1 ? spans : OrderMainFirst(graph, here, spans);
            var scores = spans.ToDictionary(s => s, s => TrackScore(graph, s));

            bool TrySpan(TrackSpan span, bool trySiding, out Location spot, out bool usedSiding, out HashSet<TrackSegment> spanSegs)
            {
                spot = default;
                usedSiding = false;
                spanSegs = null;
                SpanChain chain = SpanChain.Build(graph, span);
                if (chain == null)
                    return false;
                Approach approach = DeduceDepartingApproach(graph, chain, next, loco, leadingEnd);
                if (trySiding)
                {
                    SidingInfo siding = Siding(graph, span);
                    if (siding != null && siding.Room >= length)
                    {
                        Location? sSpot = InSiding(graph, here, span, siding, loco, train, length, approach);
                        if (sSpot.HasValue)
                        {
                            spot = sSpot.Value;
                            usedSiding = true;
                            spanSegs = chain.Segments;
                            return true;
                        }
                    }
                }
                spot = StopOnSpan(graph, here, span, loco, train, length, approach, out float chosenTarget);
                if (hasCoaches && chosenTarget < approach.Overshoot + 1f)
                    return false;
                spanSegs = chain.Segments;
                return true;
            }

            Location chosenSpot;
            HashSet<TrackSegment> chosenSegs;
            if (!string.IsNullOrEmpty(chosenSpanId))
            {
                TrackSpan picked = spans.FirstOrDefault(s => s.id == chosenSpanId);
                if (picked != null)
                {
                    bool pickedSiding = picked != ordered[0] && scores[picked] >= scores[ordered[0]];
                    if (!TrySpan(picked, pickedSiding, out chosenSpot, out bool usedSiding, out chosenSegs))
                        return false;
                    mark = chosenSpot;
                    bodyToward = WaypointPose.ToBodyToward(mark.end);
                    isSiding = usedSiding || pickedSiding;
                    preferredTurns = BuildBodyTurns(graph, mark, bodyToward, length, chosenSegs);
                    return true;
                }
            }

            List<TrackSpan> candidates = spans;
            if (spans.Count > 1)
            {
                var nextSegs = new HashSet<TrackSegment>();
                if (next.identifier != here.identifier)
                {
                    foreach (TrackSpan ns in next.TrackSpans.Where(s => s != null))
                        foreach (TrackSegment seg in ns.GetSegments().Where(seg => seg != null))
                            nextSegs.Add(seg);
                }
                if (nextSegs.Count > 0)
                {
                    var empty = new HashSet<TrackSegment>();
                    var through = spans.ToDictionary(s => s, s => ThroughScore(graph, s, empty, nextSegs));
                    int bestThrough = through.Values.Max();
                    if (bestThrough > 0 && through.Values.Any(v => v < bestThrough))
                    {
                        candidates = spans.Where(s => through[s] == bestThrough).ToList();
                        ordered = ordered.Where(s => through[s] == bestThrough).ToList();
                    }
                }
            }

            var mineSet = new HashSet<Car>(train);
            if (preferSiding && candidates.Count > 1)
            {
                var sidings = candidates.Select(s => (span: s, siding: Siding(graph, s)))
                    .Where(x => x.siding != null && x.siding.Room >= length)
                    .OrderByDescending(x => x.siding.Score).ThenByDescending(x => x.span.Length).ToList();
                foreach (var candidate in sidings)
                {
                    if (!candidates.Any(s => s != candidate.span && scores[s] < candidate.siding.Score))
                        continue;
                    SpanChain chain = SpanChain.Build(graph, candidate.span);
                    if (chain == null)
                        continue;
                    Approach approach = DeduceDepartingApproach(graph, chain, next, loco, leadingEnd);
                    Location? sSpot = InSiding(graph, here, candidate.span, candidate.siding, loco, train, length, approach);
                    if (sSpot.HasValue && !TrackOccupied(graph, candidate.span, sSpot.Value, mineSet))
                    {
                        mark = sSpot.Value;
                        bodyToward = WaypointPose.ToBodyToward(mark.end);
                        isSiding = true;
                        preferredTurns = BuildBodyTurns(graph, mark, bodyToward, length, chain.Segments);
                        return true;
                    }
                }
            }

            foreach (TrackSpan span in ordered)
            {
                if (!TrySpan(span, false, out chosenSpot, out _, out chosenSegs))
                    continue;
                if (ordered.Count > 1 && TrackOccupied(graph, span, chosenSpot, mineSet))
                    continue;
                mark = chosenSpot;
                bodyToward = WaypointPose.ToBodyToward(mark.end);
                isSiding = span != ordered[0] && scores[span] > scores[ordered[0]];
                preferredTurns = BuildBodyTurns(graph, mark, bodyToward, length, chosenSegs);
                return true;
            }

            if (!TrySpan(ordered[0], false, out chosenSpot, out _, out chosenSegs))
                return false;
            mark = chosenSpot;
            bodyToward = WaypointPose.ToBodyToward(mark.end);
            isSiding = false;
            preferredTurns = BuildBodyTurns(graph, mark, bodyToward, length, chosenSegs);
            return true;
        }

        // Walks backwards along a posed train's trailing body from `mark` toward `bodyToward`,
        // recording preferred junction turns (staying on `preferredSegments` first, else taking the
        // main/priority branch at facing switches) so a thrown spur switch behind a platform doesn't
        // hijack or block a posed waypoint.
        public static List<JunctionTurn> BuildBodyTurns(Graph graph, Location mark, BodyToward bodyToward, float length, HashSet<TrackSegment> preferredSegments)
        {
            var turns = new List<JunctionTurn>();
            if (graph == null || mark.segment == null || bodyToward == BodyToward.Unspecified || length <= 0f)
                return turns;
            Location cursor = WaypointPose.IntoBody(mark, bodyToward);
            float covered = 0f;
            var visited = new HashSet<TrackNode>();
            var continuations = new List<TrackSegment>();
            for (int guard = 0; guard < 200 && covered < length; guard++)
            {
                TrackSegment seg = cursor.segment;
                if (seg == null)
                    break;
                float rem = cursor.DistanceUntilEnd();
                if (rem >= length - covered)
                    break;
                covered += rem;
                TrackNode node = cursor.EndIsA ? seg.b : seg.a;
                if (node == null || !visited.Add(node))
                    break;
                continuations.Clear();
                RouteWalker.GetContinuations(graph, node, seg, continuations);
                if (continuations.Count == 0)
                    break;
                TrackSegment next;
                if (continuations.Count == 1)
                {
                    next = continuations[0];
                }
                else
                {
                    next = null;
                    if (preferredSegments != null)
                        next = continuations.FirstOrDefault(s => s != null && preferredSegments.Contains(s) && s.GroupEnabled && s.Available);
                    if (next == null && graph.IsSwitch(node) && graph.DecodeSwitchAt(node, out TrackSegment enter, out _, out _) && seg == enter)
                        next = OpenOnwardFromPoints(graph, node, enter);
                    if (next == null)
                        next = continuations.FirstOrDefault(s => s != null && s.GroupEnabled && s.Available) ?? continuations[0];
                }
                if (next == null)
                    break;
                if (TrackPlacement.IsJunction(graph, node))
                    turns.Add(new JunctionTurn(node.id, seg.id, next.id));
                cursor = new Location(next, 0f, next.EndForNode(node));
            }
            return turns;
        }

        // Where to stop on a platform span: centered on the station building when loaded (keeping the
        // whole train on the platform where it fits), never past the safe limit past the far end.
        private static Location StopOnSpan(Graph graph, PassengerStop stop, TrackSpan span, BaseLocomotive loco, List<Car> train, float length) =>
            StopOnSpan(graph, stop, span, loco, train, length, null, out _);

        private static Location StopOnSpan(Graph graph, PassengerStop stop, TrackSpan span, BaseLocomotive loco, List<Car> train, float length, Approach? forcedApproach, out float chosenTarget)
        {
            chosenTarget = 0f;
            SpanChain chain = SpanChain.Build(graph, span);
            if (chain == null)
                return span.lower.Value;
            Approach approach = forcedApproach ?? DeduceApproach(graph, chain, loco, train, length);
            if (!approach.UpperFar)
                chain = chain.Reversed();
            float total = chain.Length;
            float overshoot = approach.Overshoot;
            float tailNonCoach = approach.TailNonCoach;
            OutwardPath past = WalkOutward(graph, chain, overshoot + BumperClearance);
            // If non-passenger cars ahead of the coaches (e.g. mixed train boxcars, baggage, double-header)
            // are too long to get the first coach onto the platform before a facing switch, cross that
            // switch along the open main route so the coaches can actually reach the platform.
            float minReach = overshoot > 0f ? overshoot + Mathf.Min(8f, total * 0.5f) : 0f;
            if (overshoot > 0f && total + past.Limit < minReach && past.HitFacingSwitch)
                past = WalkOutward(graph, chain, overshoot + BumperClearance, minReach - total);

            float inset = Mathf.Min(5f, total / 4f);
            float minBackoff = -Mathf.Min(BumperClearance, total / 2f);
            float farMost = overshoot > 0f
                ? total + Mathf.Clamp(past.Limit, minBackoff, overshoot)
                : Mathf.Min(total - inset, total + Mathf.Max(minBackoff, past.Limit));
            farMost = Mathf.Max(0f, farMost);

            LastWhy += $"approach ({approach.How}): near {P(graph, chain.StartLocation)}, far {P(graph, chain.EndLocation)}, "
                + $"overshoot {overshoot:0} m, past limit {past.Limit:0} m ({past.Reason}), far-most {farMost:0} m of {total:0} m; ";

            float target = farMost;
            Vector3? depot = Depot(stop);
            if (!depot.HasValue)
            {
                LastWhy += "no station building loaded, so far-most; ";
            }
            else
            {
                float best = -1f, bestGap = float.MaxValue;
                for (float d = 0f; d <= total; d += 2f)
                {
                    float gap = Fuel.Flat(graph.GetPosition(chain.LocationAt(d)), depot.Value);
                    if (gap < bestGap)
                    {
                        bestGap = gap;
                        best = d;
                    }
                }
                LastWhy += $"building ({depot.Value.x:0},{depot.Value.z:0}), nearest at {best:0} m from near end, {bestGap:0} m off; ";
                if (best >= 0f && bestGap <= 150f)
                {
                    float coaches = Mathf.Max(0f, length - overshoot - tailNonCoach);
                    float desired = Mathf.Max(best + coaches / 2f + overshoot, Mathf.Min(inset + length, farMost));
                    target = Mathf.Min(desired, farMost);
                    LastWhy += $"desired {desired:0} m -> target {target:0} m; ";
                }
                else
                {
                    LastWhy += "building too far, so far-most; ";
                }
            }
            chosenTarget = target;
            Location spot = PointAt(chain, past, target);
            LastWhy += $"spot {P(graph, spot)}";
            return spot;
        }

        // In a passing siding: keep the entire train clear of both switches by Wyes.Clearance AND
        // keep at least one coach on the platform track. Returns null if both can't be met at once
        // (so StopAt falls back to the main line).
        private static Location? InSiding(Graph graph, PassengerStop stop, TrackSpan span, SidingInfo siding, BaseLocomotive loco, List<Car> train, float length, Approach? forcedApproach = null)
        {
            SpanChain chain = SpanChain.Build(graph, span);
            if (chain == null)
                return null;
            Approach approach = forcedApproach ?? DeduceApproach(graph, chain, loco, train, length);
            if (!approach.UpperFar)
                chain = chain.Reversed();

            PlainWalk back = WalkPlainToSwitch(graph, chain.First.Enter, chain.First.Segment, chain.First.StartDist);
            PlainWalk fwd = WalkPlainToSwitch(graph, chain.Last.Exit, chain.Last.Segment, chain.Last.Segment.GetLength() - chain.Last.EndDist);
            if (back.DeadEnd || fwd.DeadEnd || back.End == null || fwd.End == null || back.End == fwd.End)
                return null;
            if (!((back.End == siding.EndA && fwd.End == siding.EndB) || (back.End == siding.EndB && fwd.End == siding.EndA)))
                return null;

            float pNear = back.Length;
            float pFar = pNear + chain.Length;
            float sidingLen = pFar + fwd.Length;
            float clearLo = Wyes.ClearanceAt(graph, back.End) + length;
            float clearHi = sidingLen - Wyes.ClearanceAt(graph, fwd.End);

            float overshoot = approach.Overshoot;
            float tailNonCoach = approach.TailNonCoach;
            bool hasCoaches = train.Any(c => c.IsPassengerCar());
            float platLo = hasCoaches ? pNear + overshoot + 2f : pNear + 2f;
            float platHi = hasCoaches ? pFar + (length - tailNonCoach) - 2f : pFar + length - 2f;

            float lo = Mathf.Max(clearLo, platLo);
            float hi = Mathf.Min(clearHi, platHi);
            if (lo > hi)
            {
                LastWhy += $"siding ({sidingLen:0} m) can't clear switches [{clearLo:0}..{clearHi:0}] with coaches on platform [{platLo:0}..{platHi:0}]; ";
                return null;
            }

            float inset = Mathf.Min(5f, chain.Length / 4f);
            float desired = pFar + overshoot;
            Vector3? depot = Depot(stop);
            if (depot.HasValue)
            {
                float best = -1f, bestGap = float.MaxValue;
                for (float d = 0f; d <= chain.Length; d += 2f)
                {
                    float gap = Fuel.Flat(graph.GetPosition(chain.LocationAt(d)), depot.Value);
                    if (gap < bestGap)
                    {
                        bestGap = gap;
                        best = d;
                    }
                }
                if (best >= 0f && bestGap <= 150f)
                {
                    float coaches = Mathf.Max(0f, length - overshoot - tailNonCoach);
                    desired = Mathf.Max(pNear + best + coaches / 2f + overshoot, Mathf.Min(pNear + inset + length, hi));
                }
            }
            float chosenPos = Mathf.Clamp(desired, lo, hi);
            Location spot = SidingLocationAt(back, chain, fwd, chosenPos);
            LastWhy = $"siding ({sidingLen:0} m, platform {pNear:0}..{pFar:0} m), approach ({approach.How}), "
                + $"window [{lo:0}..{hi:0}], chosen {chosenPos:0} m -> spot {P(graph, spot)}";
            return spot;
        }

        // How a train approaches a platform span: whether upper is the far end, and how much non-coach
        // length leads (and trails) the coaches on arrival.
        private struct Approach
        {
            public bool UpperFar;
            public float Overshoot;
            public float TailNonCoach;
            public string How;
        }

        private static Approach DeduceApproach(Graph graph, SpanChain chain, BaseLocomotive loco, List<Car> train, float length)
        {
            // Check whether either end of the platform track dead-ends before reaching any switch.
            PlainWalk lowerOut = WalkPlainToSwitch(graph, chain.First.Enter, chain.First.Segment, chain.First.StartDist);
            PlainWalk upperOut = WalkPlainToSwitch(graph, chain.Last.Exit, chain.Last.Segment, chain.Last.Segment.GetLength() - chain.Last.EndDist);
            bool lowerDead = lowerOut.DeadEnd && !TrainOnSegments(train, lowerOut.SegmentsBeyond);
            bool upperDead = upperOut.DeadEnd && !TrainOnSegments(train, upperOut.SegmentsBeyond);
            bool? forcedUpperFar = lowerDead != upperDead ? (bool?)upperDead : null;

            // Probe points strictly inside the span so FindRoute never fails on a bumper endpoint.
            float probeInset = Mathf.Min(1f, chain.Length * 0.25f);
            Location lowerProbe = chain.LocationAt(probeInset);
            Location upperProbe = chain.LocationAt(chain.Length - probeInset);

            // If the train already overlaps this platform track (e.g. engine on platform, coaches still
            // short on a retry), route from a coach off the span so we don't flip direction backwards.
            if (TrainOverlaps(train, chain))
            {
                Car outside = train.FirstOrDefault(c => c.IsPassengerCar() && !CarOnChain(c, chain))
                    ?? train.FirstOrDefault(c => !CarOnChain(c, chain));
                if (outside != null)
                {
                    bool upperFar;
                    string how;
                    if (forcedUpperFar.HasValue)
                    {
                        upperFar = forcedUpperFar.Value;
                        how = "dead-end (overlapping)";
                    }
                    else
                    {
                        var rLo = new List<RouteSearch.Step>();
                        var rHi = new List<RouteSearch.Step>();
                        bool okLo = graph.FindRoute(outside.LocationF, lowerProbe, HeuristicCosts.AutoEngineer, rLo, out _, false, 0f, 0f, 5000, null, null, null, false, ConsistEnd.A);
                        bool okHi = graph.FindRoute(outside.LocationF, upperProbe, HeuristicCosts.AutoEngineer, rHi, out _, false, 0f, 0f, 5000, null, null, null, false, ConsistEnd.A);
                        if (okLo && okHi)
                        {
                            upperFar = RouteDistance(rLo) <= RouteDistance(rHi);
                            how = "coach-route (overlapping)";
                        }
                        else
                        {
                            Vector3 outPos = graph.GetPosition(outside.LocationF);
                            upperFar = Fuel.Flat(graph.GetPosition(chain.EndLocation), outPos) >= Fuel.Flat(graph.GetPosition(chain.StartLocation), outPos);
                            how = "coach-flat (overlapping)";
                        }
                    }
                    Vector3 farPos = graph.GetPosition(upperFar ? chain.EndLocation : chain.StartLocation);
                    ConsistEnd lead = LeadingEndToward(graph, train, farPos);
                    MeasureEnds(loco, lead, out float ov, out float tail);
                    return new Approach { UpperFar = upperFar, Overshoot = ov, TailNonCoach = tail, How = how };
                }
            }

            // Normal case: route from the train's actual Auto Engineer start location to both ends of the span.
            RouteStart(loco, out Location start, out ConsistEnd startEnd);
            var routeLower = new List<RouteSearch.Step>();
            var routeUpper = new List<RouteSearch.Step>();
            bool okLower = graph.FindRoute(start, lowerProbe, HeuristicCosts.AutoEngineer, routeLower, out _, false, length, 0f, 5000, null, null, null, false, startEnd);
            bool okUpper = graph.FindRoute(start, upperProbe, HeuristicCosts.AutoEngineer, routeUpper, out _, false, length, 0f, 5000, null, null, null, false, startEnd);

            if (forcedUpperFar.HasValue)
            {
                bool upperFar = forcedUpperFar.Value;
                List<RouteSearch.Step> farRoute = upperFar ? (okUpper ? routeUpper : okLower ? routeLower : null)
                                                           : (okLower ? routeLower : okUpper ? routeUpper : null);
                ConsistEnd lead = farRoute != null && farRoute.Count > 0
                    ? farRoute[farRoute.Count - 1].LeadingEnd
                    : LeadingEndToward(graph, train, graph.GetPosition(upperFar ? chain.EndLocation : chain.StartLocation));
                MeasureEnds(loco, lead, out float ov, out float tail);
                return new Approach { UpperFar = upperFar, Overshoot = ov, TailNonCoach = tail, How = farRoute != null ? "dead-end+route" : "dead-end" };
            }

            if (okLower && okUpper)
            {
                float dLo = RouteDistance(routeLower), dHi = RouteDistance(routeUpper);
                bool upperFar = dLo <= dHi;
                List<RouteSearch.Step> farRoute = upperFar ? routeUpper : routeLower;
                ConsistEnd lead = farRoute.Count > 0
                    ? farRoute[farRoute.Count - 1].LeadingEnd
                    : LeadingEndToward(graph, train, graph.GetPosition(upperFar ? chain.EndLocation : chain.StartLocation));
                MeasureEnds(loco, lead, out float ov, out float tail);
                return new Approach { UpperFar = upperFar, Overshoot = ov, TailNonCoach = tail, How = $"route ({dLo:0} vs {dHi:0} m)" };
            }

            if (okLower != okUpper)
            {
                // Only one end routable: approach toward the reachable end.
                bool upperFar = okUpper;
                List<RouteSearch.Step> r = okUpper ? routeUpper : routeLower;
                ConsistEnd lead = r.Count > 0 ? r[r.Count - 1].LeadingEnd : startEnd;
                MeasureEnds(loco, lead, out float ov, out float tail);
                return new Approach { UpperFar = upperFar, Overshoot = ov, TailNonCoach = tail, How = "single-route" };
            }

            // Fallback when FindRoute can't reach the span (e.g. disconnected track): straight-line distance.
            Vector3 center = graph.GetPosition(chain.LocationAt(chain.Length * 0.5f));
            Vector3 trailing = Trailing(graph, train, center);
            bool fallbackUpperFar = Fuel.Flat(graph.GetPosition(chain.EndLocation), trailing) >= Fuel.Flat(graph.GetPosition(chain.StartLocation), trailing);
            ConsistEnd fallbackLead = LeadingEndToward(graph, train, center);
            MeasureEnds(loco, fallbackLead, out float fOv, out float fTail);
            return new Approach { UpperFar = fallbackUpperFar, Overshoot = fOv, TailNonCoach = fTail, How = "flat-fallback" };
        }

        // Orients a platform span in the departing direction toward `next` (far end toward `next`),
        // measuring non-coach overshoot for `leadingEnd` at the front.
        private static Approach DeduceDepartingApproach(Graph graph, SpanChain chain, PassengerStop next, BaseLocomotive loco, ConsistEnd leadingEnd)
        {
            PlainWalk lowerOut = WalkPlainToSwitch(graph, chain.First.Enter, chain.First.Segment, chain.First.StartDist);
            PlainWalk upperOut = WalkPlainToSwitch(graph, chain.Last.Exit, chain.Last.Segment, chain.Last.Segment.GetLength() - chain.Last.EndDist);
            bool upperIsDeparting;
            string how;
            if (lowerOut.DeadEnd != upperOut.DeadEnd)
            {
                upperIsDeparting = lowerOut.DeadEnd;
                how = "depart-dead-end";
            }
            else
            {
                var nextSegs = new HashSet<TrackSegment>();
                Location? nextProbe = null;
                if (next != null)
                {
                    foreach (TrackSpan ns in next.TrackSpans.Where(s => s != null))
                    {
                        if (!nextProbe.HasValue && ns.lower.HasValue && ns.upper.HasValue)
                        {
                            SpanChain nc = SpanChain.Build(graph, ns);
                            if (nc != null)
                                nextProbe = nc.LocationAt(nc.Length * 0.5f);
                        }
                        foreach (TrackSegment seg in ns.GetSegments().Where(seg => seg != null))
                            nextSegs.Add(seg);
                    }
                }
                bool exitUpper = nextSegs.Count > 0 && CanWalkForward(graph, chain.Last.Segment, chain.Last.Exit, nextSegs);
                bool exitLower = nextSegs.Count > 0 && CanWalkForward(graph, chain.First.Segment, chain.First.Enter, nextSegs);
                if (exitUpper != exitLower)
                {
                    upperIsDeparting = exitUpper;
                    how = "depart-walk";
                }
                else if (nextProbe.HasValue)
                {
                    float probeInset = Mathf.Min(1f, chain.Length * 0.25f);
                    Location lowerProbe = chain.LocationAt(probeInset);
                    Location upperProbe = chain.LocationAt(chain.Length - probeInset);
                    var rLo = new List<RouteSearch.Step>();
                    var rHi = new List<RouteSearch.Step>();
                    bool okLo = graph.FindRoute(lowerProbe, nextProbe.Value, HeuristicCosts.AutoEngineer, rLo, out _, false, 0f, 0f, 5000, null, null, null, false, ConsistEnd.A);
                    bool okHi = graph.FindRoute(upperProbe, nextProbe.Value, HeuristicCosts.AutoEngineer, rHi, out _, false, 0f, 0f, 5000, null, null, null, false, ConsistEnd.A);
                    if (okLo && okHi)
                    {
                        float dLo = RouteDistance(rLo), dHi = RouteDistance(rHi);
                        upperIsDeparting = dHi <= dLo;
                        how = $"depart-route ({dLo:0} vs {dHi:0} m)";
                    }
                    else if (okLo != okHi)
                    {
                        upperIsDeparting = okHi;
                        how = "depart-single-route";
                    }
                    else
                    {
                        Vector3 nextPos = graph.GetPosition(nextProbe.Value);
                        upperIsDeparting = Fuel.Flat(graph.GetPosition(chain.EndLocation), nextPos) <= Fuel.Flat(graph.GetPosition(chain.StartLocation), nextPos);
                        how = "depart-flat";
                    }
                }
                else
                {
                    upperIsDeparting = true;
                    how = "depart-default";
                }
            }
            MeasureEnds(loco, leadingEnd, out float ov, out float tail);
            return new Approach { UpperFar = upperIsDeparting, Overshoot = ov, TailNonCoach = tail, How = how };
        }

        private static void RouteStart(BaseLocomotive loco, out Location start, out ConsistEnd startEnd)
        {
            var ae = new AutoEngineerOrdersHelper(loco, new AutoEngineerPersistence(loco.KeyValueObject));
            bool stopped = loco.IsStopped();
            bool fwd = stopped ? ae.Orders.Forward : loco.velocity >= 0f;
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
        }

        private static float RouteDistance(List<RouteSearch.Step> route)
        {
            float total = 0f;
            for (int i = 0; i < route.Count; i++)
                total += Mathf.Abs(route[i].Distance);
            return total;
        }

        private static ConsistEnd LeadingEndToward(Graph graph, List<Car> train, Vector3 toward)
        {
            Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            return Fuel.Flat(endA, toward) <= Fuel.Flat(endB, toward) ? ConsistEnd.A : ConsistEnd.B;
        }

        // Lengths of non-passenger cars ahead of the first coach (overshoot) and behind the last coach.
        private static void MeasureEnds(BaseLocomotive loco, ConsistEnd leadingEnd, out float overshoot, out float tailNonCoach)
        {
            List<Car> fromLeading = loco.EnumerateCoupled(leadingEnd == ConsistEnd.A ? Car.LogicalEnd.A : Car.LogicalEnd.B).ToList();
            List<Car> ahead = fromLeading.TakeWhile(c => !c.IsPassengerCar()).ToList();
            if (ahead.Count == fromLeading.Count)
            {
                overshoot = 0f;
                tailNonCoach = 0f;
                return;
            }
            overshoot = ahead.Count > 0 ? AutoEngineerPlanner.CalculateTotalLength(ahead) : 0f;
            List<Car> behind = Enumerable.Reverse(fromLeading).TakeWhile(c => !c.IsPassengerCar()).ToList();
            tailNonCoach = behind.Count > 0 ? AutoEngineerPlanner.CalculateTotalLength(behind) : 0f;
        }

        private static bool TrainOverlaps(List<Car> train, SpanChain chain) => train.Any(c => CarOnChain(c, chain));

        private static bool CarOnChain(Car car, SpanChain chain) =>
            chain.Segments.Contains(car.LocationF.segment) || chain.Segments.Contains(car.LocationR.segment);

        private static bool TrainOnSegments(List<Car> train, HashSet<TrackSegment> segments) =>
            segments.Count > 0 && train.Any(c => segments.Contains(c.LocationF.segment) || segments.Contains(c.LocationR.segment));

        // Walks segment-by-segment past the far end of `chain` up to `need` meters.
        // Passes through plain joints and trailing switches; stops before dead ends (BumperClearance)
        // and facing switch points (FacingSwitchClearance).
        private sealed class OutwardPath
        {
            public readonly List<(TrackNode enter, TrackSegment segment, float startDist, float length)> Pieces =
                new List<(TrackNode, TrackSegment, float, float)>();
            // Maximum safe distance past `far` (may be negative when a bumper or facing switch is right at `far`).
            public float Limit;
            public string Reason;
            public bool HitFacingSwitch;
        }

        private static OutwardPath WalkOutward(Graph graph, SpanChain chain, float need, float crossFacingUntil = 0f)
        {
            var path = new OutwardPath { Limit = need, Reason = "open track" };
            var crossed = new List<string>();
            SpanPiece last = chain.Last;
            TrackSegment seg = last.Segment;
            TrackNode node = last.Exit;
            float rem = Mathf.Max(0f, seg.GetLength() - last.EndDist);
            if (rem > 0f)
                path.Pieces.Add((last.Enter, seg, last.EndDist, rem));
            float dist = rem;

            string WithCrossed(string reason) =>
                crossed.Count > 0 ? $"{reason}, crossed facing switch {string.Join(", ", crossed)}" : reason;

            for (int guard = 0; guard < 200; guard++)
            {
                if (dist >= need)
                {
                    path.Reason = WithCrossed(path.Reason);
                    return path;
                }
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(node);
                if (connected == null || connected.Count <= 1 || graph.NodeIsDeadEnd(node, out _))
                {
                    path.Limit = dist - BumperClearance;
                    path.Reason = WithCrossed($"bumper at {dist:0} m");
                    return path;
                }
                TrackSegment next;
                if (graph.IsSwitch(node) && graph.DecodeSwitchAt(node, out TrackSegment enter, out _, out _))
                {
                    if (seg == enter)
                    {
                        if (dist - FacingSwitchClearance < crossFacingUntil)
                        {
                            crossed.Add(node.id);
                            next = OpenOnwardFromPoints(graph, node, enter);
                        }
                        else
                        {
                            // Facing points: stop short of the switch so the engine never runs over it.
                            path.Limit = dist - FacingSwitchClearance;
                            path.HitFacingSwitch = true;
                            path.Reason = WithCrossed($"facing switch {node.id} at {dist:0} m");
                            return path;
                        }
                    }
                    else
                    {
                        // Trailing switch: only one way out (enter).
                        next = enter;
                    }
                }
                else if (connected.Count == 2)
                {
                    next = connected[0] == seg ? connected[1] : connected[0];
                }
                else
                {
                    path.Limit = dist - FacingSwitchClearance;
                    path.Reason = WithCrossed($"junction {node.id} at {dist:0} m");
                    return path;
                }
                if (next == null || !next.GroupEnabled || !next.Available)
                {
                    path.Limit = dist - BumperClearance;
                    path.Reason = WithCrossed($"closed track at {dist:0} m");
                    return path;
                }
                float nextLen = next.GetLength();
                path.Pieces.Add((node, next, 0f, nextLen));
                dist += nextLen;
                seg = next;
                node = next.GetOtherNode(node);
            }
            path.Reason = WithCrossed(path.Reason);
            return path;
        }

        // Main/priority branch out of a facing switch when open, falling back to the other branch if
        // the preferred one is on closed/unbuilt track.
        private static TrackSegment OpenOnwardFromPoints(Graph graph, TrackNode node, TrackSegment enter)
        {
            TrackSegment preferred = Wyes.OnwardFromPoints(graph, node, enter);
            if (preferred != null && preferred.GroupEnabled && preferred.Available)
                return preferred;
            graph.SegmentsReachableFrom(enter, enter.EndForNode(node), out TrackSegment normal, out TrackSegment reversed);
            TrackSegment other = preferred == normal ? reversed : normal;
            if (other != null && other.GroupEnabled && other.Available)
                return other;
            return preferred;
        }

        private static Location PointAt(SpanChain chain, OutwardPath past, float distanceFromNear)
        {
            if (distanceFromNear <= chain.Length)
                return chain.LocationAt(distanceFromNear);
            float extra = distanceFromNear - chain.Length;
            float covered = 0f;
            foreach (var p in past.Pieces)
            {
                if (covered + p.length >= extra)
                    return OnSegment(p.segment, p.enter, p.startDist + (extra - covered));
                covered += p.length;
            }
            if (past.Pieces.Count > 0)
            {
                var p = past.Pieces[past.Pieces.Count - 1];
                return OnSegment(p.segment, p.enter, p.startDist + p.length);
            }
            return chain.EndLocation;
        }

        // Walks plain track (no switches) from a point on `seg` out through `firstExitNode` until the
        // first switch or dead end, recording segments and exact distance.
        private sealed class PlainWalk
        {
            public TrackNode End;
            public bool DeadEnd;
            public float Length;
            public readonly List<(TrackNode enter, TrackSegment segment, float startDist, float length)> Pieces =
                new List<(TrackNode, TrackSegment, float, float)>();
            public readonly HashSet<TrackSegment> SegmentsBeyond = new HashSet<TrackSegment>();
        }

        private static PlainWalk WalkPlainToSwitch(Graph graph, TrackNode exitNode, TrackSegment startSeg, float remainingOnStart)
        {
            var walk = new PlainWalk();
            TrackNode enterOfStart = startSeg.GetOtherNode(exitNode);
            float segLen = startSeg.GetLength();
            float startDist = Mathf.Clamp(segLen - remainingOnStart, 0f, segLen);
            float rem = Mathf.Max(0f, remainingOnStart);
            if (rem > 0f)
                walk.Pieces.Add((enterOfStart, startSeg, startDist, rem));
            walk.Length = rem;

            TrackSegment seg = startSeg;
            TrackNode node = exitNode;
            for (int guard = 0; guard < 500; guard++)
            {
                walk.End = node;
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(node);
                if (connected == null || connected.Count <= 1 || graph.NodeIsDeadEnd(node, out _))
                {
                    walk.DeadEnd = true;
                    return walk;
                }
                if (connected.Count != 2 || graph.IsSwitch(node))
                    return walk;
                TrackSegment next = connected[0] == seg ? connected[1] : connected[0];
                if (next == null || !next.GroupEnabled || !next.Available || next == startSeg)
                {
                    walk.DeadEnd = true;
                    return walk;
                }
                float nextLen = next.GetLength();
                walk.Pieces.Add((node, next, 0f, nextLen));
                walk.SegmentsBeyond.Add(next);
                walk.Length += nextLen;
                seg = next;
                node = next.GetOtherNode(node);
            }
            return walk;
        }

        // Maps a distance measured from `nearSwitch` along `back (reversed) -> chain -> fwd` to a Location.
        private static Location SidingLocationAt(PlainWalk back, SpanChain chain, PlainWalk fwd, float fromNearSwitch)
        {
            if (fromNearSwitch <= back.Length)
            {
                // `back` walks from `near` to `nearSwitch`, so `distFromNear = back.Length - fromNearSwitch`.
                float d = Mathf.Max(0f, back.Length - fromNearSwitch);
                float covered = 0f;
                foreach (var p in back.Pieces)
                {
                    if (covered + p.length >= d)
                        return OnSegment(p.segment, p.enter, p.startDist + (d - covered)).Flipped();
                    covered += p.length;
                }
                return chain.StartLocation;
            }
            float onChain = fromNearSwitch - back.Length;
            if (onChain <= chain.Length)
                return chain.LocationAt(onChain);
            float onFwd = onChain - chain.Length;
            float fwdCovered = 0f;
            foreach (var p in fwd.Pieces)
            {
                if (fwdCovered + p.length >= onFwd)
                    return OnSegment(p.segment, p.enter, p.startDist + (onFwd - fwdCovered));
                fwdCovered += p.length;
            }
            return chain.EndLocation;
        }

        // One segment's slice of a TrackSpan, ordered from Enter toward Exit.
        private sealed class SpanPiece
        {
            public TrackNode Enter, Exit;
            public TrackSegment Segment;
            public float StartDist, EndDist;
            public float Length => EndDist - StartDist;
        }

        // Exact ordered chain of segments from `lower` to `upper` strictly within a TrackSpan.
        private sealed class SpanChain
        {
            public readonly List<SpanPiece> Pieces;
            public readonly HashSet<TrackSegment> Segments;
            public readonly float Length;

            public SpanPiece First => Pieces[0];
            public SpanPiece Last => Pieces[Pieces.Count - 1];
            public Location StartLocation => OnSegment(First.Segment, First.Enter, First.StartDist);
            public Location EndLocation => OnSegment(Last.Segment, Last.Enter, Last.EndDist);

            private SpanChain(List<SpanPiece> pieces)
            {
                Pieces = pieces;
                Segments = new HashSet<TrackSegment>(pieces.Select(p => p.Segment));
                Length = pieces.Sum(p => p.Length);
            }

            public SpanChain Reversed()
            {
                var rev = new List<SpanPiece>(Pieces.Count);
                for (int i = Pieces.Count - 1; i >= 0; i--)
                {
                    SpanPiece p = Pieces[i];
                    float len = p.Segment.GetLength();
                    rev.Add(new SpanPiece
                    {
                        Enter = p.Exit,
                        Exit = p.Enter,
                        Segment = p.Segment,
                        StartDist = Mathf.Clamp(len - p.EndDist, 0f, len),
                        EndDist = Mathf.Clamp(len - p.StartDist, 0f, len),
                    });
                }
                return new SpanChain(rev);
            }

            public Location LocationAt(float d)
            {
                d = Mathf.Clamp(d, 0f, Length);
                float covered = 0f;
                for (int i = 0; i < Pieces.Count; i++)
                {
                    SpanPiece p = Pieces[i];
                    if (covered + p.Length >= d || i == Pieces.Count - 1)
                        return OnSegment(p.Segment, p.Enter, p.StartDist + (d - covered));
                    covered += p.Length;
                }
                return EndLocation;
            }

            public static SpanChain Build(Graph graph, TrackSpan span)
            {
                if (span == null || !span.lower.HasValue || !span.upper.HasValue)
                    return null;
                Location lower = span.lower.Value, upper = span.upper.Value;
                if (lower.segment == null || upper.segment == null)
                    return null;
                if (lower.segment == upper.segment)
                {
                    TrackSegment seg = lower.segment;
                    float segLen = seg.GetLength();
                    float dLo = DistFromNode(seg, seg.a, lower);
                    float dUp = DistFromNode(seg, seg.a, upper);
                    if (dLo <= dUp)
                    {
                        return new SpanChain(new List<SpanPiece>
                        {
                            new SpanPiece { Enter = seg.a, Exit = seg.b, Segment = seg, StartDist = dLo, EndDist = dUp }
                        });
                    }
                    return new SpanChain(new List<SpanPiece>
                    {
                        new SpanPiece { Enter = seg.b, Exit = seg.a, Segment = seg, StartDist = segLen - dLo, EndDist = segLen - dUp }
                    });
                }

                // Multi-segment span: find the connected segment path from lower.segment to upper.segment
                // strictly within the span's own segments.
                var allowed = new HashSet<TrackSegment>(span.GetSegments().Where(s => s != null))
                {
                    lower.segment,
                    upper.segment,
                };
                var parent = new Dictionary<TrackSegment, (TrackSegment prev, TrackNode via)> { [lower.segment] = (null, null) };
                var queue = new Queue<TrackSegment>();
                queue.Enqueue(lower.segment);
                bool found = false;
                while (queue.Count > 0 && !found)
                {
                    TrackSegment cur = queue.Dequeue();
                    foreach (TrackNode node in new[] { cur.a, cur.b })
                    {
                        IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(node);
                        if (connected == null)
                            continue;
                        foreach (TrackSegment next in connected)
                        {
                            if (next == cur || !allowed.Contains(next) || parent.ContainsKey(next))
                                continue;
                            parent[next] = (cur, node);
                            if (next == upper.segment)
                            {
                                found = true;
                                break;
                            }
                            queue.Enqueue(next);
                        }
                        if (found)
                            break;
                    }
                }
                if (!found)
                    return null;

                var segs = new List<TrackSegment>();
                var joints = new List<TrackNode>();
                for (TrackSegment at = upper.segment; at != null; )
                {
                    segs.Add(at);
                    var step = parent[at];
                    if (step.via != null)
                        joints.Add(step.via);
                    at = step.prev;
                }
                segs.Reverse();
                joints.Reverse();

                var pieces = new List<SpanPiece>(segs.Count);
                for (int i = 0; i < segs.Count; i++)
                {
                    TrackSegment s = segs[i];
                    TrackNode enter = i == 0 ? s.GetOtherNode(joints[0]) : joints[i - 1];
                    TrackNode exit = s.GetOtherNode(enter);
                    float startDist = i == 0 ? DistFromNode(s, enter, lower) : 0f;
                    float endDist = i == segs.Count - 1 ? DistFromNode(s, enter, upper) : s.GetLength();
                    if (endDist < startDist)
                        endDist = startDist;
                    pieces.Add(new SpanPiece { Enter = enter, Exit = exit, Segment = s, StartDist = startDist, EndDist = endDist });
                }
                return new SpanChain(pieces);
            }
        }

        // Which TrackSegment.End puts distance 0 at `node`.
        private static TrackSegment.End OriginFor(TrackSegment seg, TrackNode node)
        {
            var fromA = new Location(seg, 0f, TrackSegment.End.A);
            var fromB = new Location(seg, 0f, TrackSegment.End.B);
            return (fromA.GetPosition() - node.Position).sqrMagnitude <= (fromB.GetPosition() - node.Position).sqrMagnitude
                ? TrackSegment.End.A : TrackSegment.End.B;
        }

        private static float DistFromNode(TrackSegment seg, TrackNode node, Location loc)
        {
            float len = seg.GetLength();
            float d = loc.end == OriginFor(seg, node) ? loc.distance : len - loc.distance;
            return Mathf.Clamp(d, 0f, len);
        }

        private static Location OnSegment(TrackSegment seg, TrackNode enter, float distFromEnter)
        {
            float len = seg.GetLength();
            return new Location(seg, Mathf.Clamp(distFromEnter, 0f, len), OriginFor(seg, enter));
        }

        private static readonly AccessTools.FieldRef<StationAgent, PassengerStop> AgentStop =
            AccessTools.FieldRefAccess<StationAgent, PassengerStop>("_passengerStop");

        private static readonly Dictionary<string, StationAgent> Agents = new Dictionary<string, StationAgent>();
        private static float _agentsAt = -999f;

        // The station building (its agent), in game coordinates, when it's loaded.
        private static Vector3? Depot(PassengerStop stop)
        {
            if ((!Agents.TryGetValue(stop.identifier, out StationAgent agent) || agent == null) && Time.realtimeSinceStartup - _agentsAt > 5f)
            {
                _agentsAt = Time.realtimeSinceStartup;
                Agents.Clear();
                foreach (StationAgent a in Object.FindObjectsByType<StationAgent>(FindObjectsSortMode.None))
                {
                    PassengerStop s = AgentStop(a);
                    if (s != null)
                        Agents[s.identifier] = a;
                }
                Agents.TryGetValue(stop.identifier, out agent);
            }
            return agent != null ? WorldTransformer.WorldToGame(agent.transform.position) : (Vector3?)null;
        }

        // Scores how well a platform span forms a non-reversing through-route from the train onward
        // to the next station: 2 = enters forward from train AND exits forward to nextStop, 1 = one
        // side only, 0 = neither. Distinguishes branch vs main platforms at junction stations.
        private static int ThroughScore(Graph graph, TrackSpan span, HashSet<TrackSegment> trainSegs, HashSet<TrackSegment> nextSegs)
        {
            SpanChain chain = SpanChain.Build(graph, span);
            if (chain == null)
                return 0;
            bool onChain = chain.Segments.Any(trainSegs.Contains);
            bool enterFromStart = onChain || CanWalkForward(graph, chain.First.Segment, chain.First.Enter, trainSegs);
            bool exitFromEnd = nextSegs.Count > 0 && CanWalkForward(graph, chain.Last.Segment, chain.Last.Exit, nextSegs);
            int forward = (enterFromStart ? 1 : 0) + (exitFromEnd ? 1 : 0);

            bool enterFromEnd = onChain || CanWalkForward(graph, chain.Last.Segment, chain.Last.Exit, trainSegs);
            bool exitFromStart = nextSegs.Count > 0 && CanWalkForward(graph, chain.First.Segment, chain.First.Enter, nextSegs);
            int reverse = (enterFromEnd ? 1 : 0) + (exitFromStart ? 1 : 0);
            return Mathf.Max(forward, reverse);
        }

        // Whether any segment in `targets` is reachable by walking strictly forward (no reversals at
        // switches) starting from `startSeg` leaving via `exitNode`.
        private static bool CanWalkForward(Graph graph, TrackSegment startSeg, TrackNode exitNode, HashSet<TrackSegment> targets)
        {
            if (startSeg == null || exitNode == null || targets.Count == 0)
                return false;
            if (targets.Contains(startSeg))
                return true;
            var visited = new HashSet<(TrackSegment, TrackNode)> { (startSeg, exitNode) };
            var queue = new Queue<(TrackSegment seg, TrackNode exit, int hops)>();
            queue.Enqueue((startSeg, exitNode, 0));
            while (queue.Count > 0)
            {
                var (seg, exit, hops) = queue.Dequeue();
                if (hops >= 600)
                    continue;
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(exit);
                if (connected == null || connected.Count <= 1)
                    continue;
                TrackSegment next1 = null, next2 = null;
                if (graph.IsSwitch(exit) && graph.DecodeSwitchAt(exit, out TrackSegment enter, out TrackSegment a, out TrackSegment b))
                {
                    if (seg == enter)
                    {
                        next1 = a;
                        next2 = b;
                    }
                    else
                    {
                        next1 = enter;
                    }
                }
                else if (connected.Count == 2)
                {
                    next1 = connected[0] == seg ? connected[1] : connected[0];
                }
                foreach (TrackSegment next in new[] { next1, next2 })
                {
                    if (next == null || !next.GroupEnabled || !next.Available)
                        continue;
                    if (targets.Contains(next))
                        return true;
                    TrackNode beyond = next.GetOtherNode(exit);
                    if (beyond != null && visited.Add((next, beyond)))
                        queue.Enqueue((next, beyond, hops + 1));
                }
            }
            return false;
        }

        private static float SpanSpeed(TrackSpan span)
        {
            var segs = span.GetSegments().Where(s => s != null).ToList();
            return segs.Count > 0 ? segs.Max(s => s.EffectiveSpeedLimitMph) : 0f;
        }

        private static Vector3? BuildingPoint(PassengerStop stop)
        {
            Vector3? depot = Depot(stop);
            if (depot.HasValue)
                return depot;
            return stop.Industry != null ? stop.Position : (Vector3?)null;
        }

        private static float DepotDistance(TrackSpan span, Vector3? building) =>
            building.HasValue ? Fuel.Flat(span.GetCenterPoint(), building.Value) : 0f;

        private static List<TrackSpan> OrderMainFirst(Graph graph, PassengerStop stop, List<TrackSpan> spans)
        {
            Vector3? building = BuildingPoint(stop);
            return spans
                .OrderBy(s => TrackScore(graph, s))
                .ThenByDescending(s => SpanSpeed(s))
                .ThenBy(s => DepotDistance(s, building))
                .ThenByDescending(s => s.Length)
                .ToList();
        }

        // Walks from a segment through plain joints and facing switches (taking the main/priority way
        // so spur switches branching off a siding don't mask its real turnout), stopping at the first
        // trailing switch (where this track converges into another) or a dead end.
        private static (TrackNode end, TrackSegment arrived, bool deadEnd) WalkToTrailingSwitch(Graph graph, TrackNode from, TrackSegment first)
        {
            var visited = new HashSet<TrackSegment> { first };
            TrackNode at = from;
            TrackSegment seg = first;
            float dist = 0f;
            for (int guard = 0; guard < 150 && seg != null && dist < 1500f; guard++)
            {
                TrackNode next = seg.GetOtherNode(at);
                dist += seg.GetLength();
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(next);
                if (connected == null || connected.Count <= 1 || graph.NodeIsDeadEnd(next, out _))
                    return (next, seg, true);
                if (graph.IsSwitch(next) && graph.DecodeSwitchAt(next, out TrackSegment enter, out _, out _))
                {
                    if (seg != enter)
                        return (next, seg, false);
                    TrackSegment onward = OpenOnwardFromPoints(graph, next, enter);
                    if (onward == null || !visited.Add(onward))
                        return (next, seg, false);
                    seg = onward;
                    at = next;
                }
                else if (connected.Count == 2)
                {
                    TrackSegment onward = connected[0] == seg ? connected[1] : connected[0];
                    if (onward == null || !visited.Add(onward))
                        return (next, seg, false);
                    seg = onward;
                    at = next;
                }
                else
                {
                    return (next, seg, false);
                }
            }
            return (null, seg, false);
        }

        // How siding-like any platform track is (lower = more main-line-like). Works for both
        // through tracks and dead-end terminus tracks, and ignores spur switches branching off the track.
        private static int TrackScore(Graph graph, TrackSpan span)
        {
            List<TrackSegment> segs = span.GetSegments().Where(s => s != null).ToList();
            if (segs.Count == 0)
                return 0;
            TrackSegment first = segs[0];
            int priority = segs.Max(s => s.priority);
            int diverging = 0;
            foreach (var run in new[] { WalkToTrailingSwitch(graph, first.b, first), WalkToTrailingSwitch(graph, first.a, first) })
            {
                if (run.deadEnd || run.end == null || !graph.IsSwitch(run.end))
                    continue;
                if (!graph.DecodeSwitchAt(run.end, out TrackSegment enter, out _, out _) || run.arrived == enter)
                    continue;
                graph.SegmentsReachableFrom(enter, enter.EndForNode(run.end), out _, out TrackSegment reversed);
                if (run.arrived == reversed)
                    diverging++;
            }
            return diverging * 4 - priority * 2;
        }

        // A platform track between two switches.
        private sealed class SidingInfo
        {
            public TrackNode EndA, EndB;
            // Room between the switches, clear of both, in meters.
            public float Room;
            // How siding-like: reached by the diverging route at either end, and lower route priority.
            public int Score;
        }

        private static SidingInfo Siding(Graph graph, TrackSpan span)
        {
            TrackSegment segment = span.GetSegments().FirstOrDefault();
            if (segment == null)
                return null;
            Wyes.Run towardA = Wyes.Walk(graph, segment.b, segment);
            Wyes.Run towardB = Wyes.Walk(graph, segment.a, segment);
            if (towardA.DeadEnd || towardB.DeadEnd || towardA.End == null || towardB.End == null || towardA.End == towardB.End)
                return null;
            foreach (Wyes.Run run in new[] { towardA, towardB })
            {
                if (!graph.IsSwitch(run.End) || !graph.DecodeSwitchAt(run.End, out TrackSegment enter, out _, out _) || run.Last == enter)
                    return null;
            }
            return new SidingInfo
            {
                EndA = towardA.End,
                EndB = towardB.End,
                Room = towardA.Length + towardB.Length - segment.GetLength()
                    - Wyes.ClearanceAt(graph, towardA.End) - Wyes.ClearanceAt(graph, towardB.End),
                Score = TrackScore(graph, span),
            };
        }

        // The end of the train farthest from a point: fallback when FindRoute can't find a route.
        private static Vector3 Trailing(Graph graph, List<Car> train, Vector3 toward)
        {
            Vector3 endA = graph.GetPosition(train[0].LocationFor(Car.LogicalEnd.A));
            Vector3 endB = graph.GetPosition(train[train.Count - 1].LocationFor(Car.LogicalEnd.B));
            return Fuel.Flat(endA, toward) >= Fuel.Flat(endB, toward) ? endA : endB;
        }
    }
}
