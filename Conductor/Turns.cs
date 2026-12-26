using System.Collections.Generic;
using System.Linq;
using Game.State;
using HarmonyLib;
using Model;
using Model.AI;
using Track;
using Track.Search;
using UnityEngine;

namespace Conductor
{
    // A passing loop: the track a train stands on between two switches, X and Y, and another way
    // round from Y back to X for the engine to run around it. Either may have other switches along it.
    internal sealed class Loop
    {
        public TrackNode X, Y;
        // Each switch's outward track (away from the loop).
        public TrackSegment XOut, YOut;
        // For pulling a train in: the standing track's ordered segments from X to Y, its total length,
        // how much train it holds clear of both switches, and its route priority (a siding's is lower).
        public List<(TrackNode from, TrackSegment segment)> TrackSteps;
        public float TrackLength;
        public HashSet<TrackSegment> Track;
        public float Room;
        public int Priority;
        // The way round, from Y to X: each segment with the node it's entered from.
        public List<(TrackNode from, TrackSegment segment)> Around;
        public float AroundLength;

        public Vector3 Center => (X.Position + Y.Position) / 2f;
        public float AroundRoom(Graph graph) => AroundLength - Wyes.ClearanceAt(graph, X) - Wyes.ClearanceAt(graph, Y);

        // Centered stopping point inside the loop for a train of this length heading toward X (xFar) or Y.
        public Location ParkSpot(Graph graph, bool xFar, float length)
        {
            float clearX = Wyes.ClearanceAt(graph, X);
            float clearY = Wyes.ClearanceAt(graph, Y);
            float spare = Mathf.Max(0f, TrackLength - clearX - clearY - length);
            return xFar
                ? Wyes.AlongFront(TrackSteps, clearX + spare * 0.5f)
                : Wyes.AlongBack(TrackSteps, clearY + spare * 0.5f);
        }

        // Halfway round, where the engine stops before going on out past the far switch.
        public Location AroundMiddle(Graph graph)
        {
            float half = AroundLength / 2f, before = 0f;
            foreach ((TrackNode from, TrackSegment segment) in Around)
            {
                float length = segment.GetLength();
                if (before + length >= half)
                    return Wyes.Along(graph, from, segment, half - before);
                before += length;
            }
            return Wyes.Along(graph, Around[0].from, Around[0].segment, 1f);
        }
    }

    // Turning a train too long for a wye's tail: it stands in a passing loop, and the engine turns on
    // its own and runs around it. An observation car on the rear goes through the wye with the engine
    // and is set back on the other end, platform outward, as the game pays its bonus only for that.
    //
    // A turn is a list of steps, run one at a time: "go>where>note" (a waypoint), "couple>where>car>note",
    // "cut>car>loco|train>note" (uncouple a car from its engine side or its train side), "release>note"
    // (handbrakes off, air through) and "replan" (the train has moved into a loop; plan again from there).
    internal static class Turns
    {
        public const char Sep = '>';
        // The game's car type for an observation car.
        private const string Observation = "PBO";
        // And for a baggage car, which goes first behind the engine.
        private const string Baggage = "CBS";
        // How far from a station to look for a passing loop to turn the train in, in meters.
        private const float LoopSearch = 2500f;

        public static string Go(Location where, string note) => "go" + Sep + Graph.LocationToString(where) + Sep + note;
        // A waypoint the train runs through without stopping (it only picks the route).
        public static string Via(Location where, string note) => "via" + Sep + Graph.LocationToString(where) + Sep + note;
        // A posed waypoint: Railroader's pathfinder routes smoothly through any nearby wye or turning
        // loop to place the train at `where` with its front ("F") or rear ("R") consist end on the mark
        // and its body trailing toward `bodyToward` ("A" or "B").
        public static string Pose(Location where, bool frontEnd, BodyToward bodyToward, string note) =>
            "pose" + Sep + Graph.LocationToString(where) + Sep + (frontEnd ? "F" : "R") + Sep
            + (bodyToward == BodyToward.SegmentEndA ? "A" : "B") + Sep + note;
        private static string Couple(Location where, Car car, string note) => "couple" + Sep + Graph.LocationToString(where) + Sep + car.id + Sep + note;
        private static string Cut(Car car, bool fromLoco, string note) => "cut" + Sep + car.id + Sep + (fromLoco ? "loco" : "train") + Sep + note;

        // A wye turn, as steps: out onto the main past the switch it goes in by, into that leg, all the
        // way into the tail, back out into the other leg, and out onto the main past that leg's switch,
        // on the side toward a point. Each waypoint leaves the Auto Engineer only one sensible way to it,
        // so it can't reach a leg the short way round through the tail switch and undo the turn.
        public static List<string> WyeSteps(Graph graph, Wye wye, float length, Vector3 exitToward, string what)
        {
            float outward = length + Wyes.Clearance;
            Location outA = Wyes.AlongRoute(graph, wye.MainA, wye.MainAOut, outward);
            Location outB = Wyes.AlongRoute(graph, wye.MainB, wye.MainBOut, outward);
            bool leaveByA = Fuel.Flat(graph.GetPosition(outA), exitToward) < Fuel.Flat(graph.GetPosition(outB), exitToward);
            Location legA = Wyes.AlongLeg(graph, wye.LegA, wye.LegA.Length / 2f);
            Location legB = Wyes.AlongLeg(graph, wye.LegB, wye.LegB.Length / 2f);
            Location inTail = Wyes.AlongRoute(graph, wye.Tail, wye.TailOut, outward);
            return new List<string>
            {
                Go(leaveByA ? outB : outA, $"Turning {what} on the wye at {wye.Name}"),
                Via(leaveByA ? legB : legA, $"Turning {what}: into the wye"),
                Go(inTail, $"Turning {what}: into the wye's tail"),
                Via(leaveByA ? legA : legB, $"Turning {what}: back out of the tail"),
                Go(leaveByA ? outA : outB, $"Turning {what}: out onto the main"),
            };
        }

        // A whole train round a turning loop off a wye's tail: in through a leg and the tail, round the
        // loop (via points along it so the Auto Engineer goes round it, not back the way it came), and out
        // past the switch where it rejoins, clear of it.
        public static List<string> LoopSteps(Graph graph, Wye wye, float length, string what)
        {
            var steps = new List<string>();
            foreach (float part in new[] { 0.25f, 0.5f, 0.75f })
                steps.Add(Via(Wyes.AlongFront(wye.Loop, wye.LoopLength * part), $"Turning {what} round the loop at {wye.Name}"));
            steps.Add(Go(Wyes.AlongRoute(graph, wye.LoopEnd, wye.LoopExit, length + Wyes.Clearance), $"Turning {what}: out of the loop at {wye.Name}"));
            return steps;
        }

        // Plans an engine-only turn. needTurn: the engine must be turned (else it only runs around).
        // Returns the steps, or null with why set.
        // atFront: the engine is already at the end of the train the train leaves by (worked out by the
        // caller from the train's own ends, which is reliable even when the next station is far off).
        public static List<string> PlanEngine(BaseLocomotive loco, Wye wye, Vector3 toward, bool needTurn, bool atFront, bool parked, out string why)
        {
            why = null;
            Graph graph = Graph.Shared;
            List<Car> cars = loco.EnumerateCoupled().ToList();
            int group = cars.TakeWhile(IsPower).Count();
            if (!cars.Take(group).Contains(loco))
            {
                cars.Reverse();
                group = cars.TakeWhile(IsPower).Count();
            }
            if (!cars.Take(group).Contains(loco) || group == cars.Count)
            {
                why = "has its engine in the middle of the train, so Conductor can't run around it.";
                return null;
            }
            List<Car> power = cars.Take(group).ToList();
            // From the engine end to the far end.
            List<Car> coaches = cars.Skip(group).ToList();
            float powerLength = AutoEngineerPlanner.CalculateTotalLength(power);

            Loop loop = StandingIn(graph, coaches);
            if (loop == null)
            {
                if (parked)
                {
                    why = "couldn't get its coaches clear in a passing siding to run around them; running on as it is.";
                    return null;
                }
                return Park(graph, loco, cars, power, powerLength, out why);
            }
            // F: the switch on the side the train leaves by. B: the other. The engine is at one end of the
            // loop; whether that's the leaving end comes from the train itself (atFront), not from which
            // switch is nearer the next station as the crow flies, which can mislead on a curving line.
            Vector3 enginePos = graph.GetPosition(loco.LocationF);
            bool engineAtX = Fuel.Flat(enginePos, loop.X.Position) < Fuel.Flat(enginePos, loop.Y.Position);
            bool xIsF = atFront ? engineAtX : !engineAtX;
            var f = new Side(loop, xIsF);
            var b = new Side(loop, !xIsF);
            Side engineSide = atFront ? f : b;
            Side wyeSide = wye == null ? null : Fuel.Flat(wye.Center, f.Node.Position) < Fuel.Flat(wye.Center, b.Node.Position) ? f : b;
            if (needTurn && wye == null)
            {
                why = "has no wye to turn its engine on; running on as it is.";
                return null;
            }

            // An observation car at the far end, platform outward, must end up at the other end, turned.
            Car obs = coaches.Last();
            bool carryObs = needTurn && engineSide == b && coaches.Count >= 2 && obs.CarType == Observation
                && !obs[obs.EndToLogical(Car.End.R)].IsCoupled;
            // A baggage car behind the engine stays with it, so it ends up first behind the engine again.
            // That needs the wye to turn it too (a run-around alone would leave it ahead of the engine).
            Car bag = coaches[0];
            bool carryBag = needTurn && engineSide == b && bag.CarType == Baggage && coaches.Count >= (carryObs ? 3 : 2);
            float bagLength = AutoEngineerPlanner.CalculateTotalLength(power.Concat(new[] { bag }).ToList());
            float allLength = AutoEngineerPlanner.CalculateTotalLength(power.Concat(new[] { bag, obs }).ToList());
            if (carryBag && wye != null && wye.TailRoom < (carryObs ? allLength : bagLength))
            {
                Journal.Info($"Conductor: {loco.DisplayName} turning at {wye.Name}: the wye's tail holds {wye.TailRoom:0} m, too short to take the baggage car round too ({(carryObs ? allLength : bagLength):0} m); it stays where it is.");
                carryBag = false;
            }
            if (carryBag && !carryObs && coaches.Last().CarType == Observation)
                carryBag = false; // the observation car would end up between the baggage car and the engine
            float moving = carryBag ? bagLength : powerLength;
            float obsLength = carryObs ? (carryBag ? allLength : AutoEngineerPlanner.CalculateTotalLength(power.Concat(new[] { obs }).ToList())) : powerLength;
            float longest = Mathf.Max(moving, obsLength);
            float aroundRoom = loop.AroundRoom(graph);
            if (aroundRoom < longest)
            {
                why = $"can't run around its train: the way around the passing siding holds {aroundRoom:0} m and the engine needs {longest:0} m; running on as it is.";
                return null;
            }
            if (needTurn && wye.TailRoom < longest)
            {
                why = $"can't turn its engine{(carryObs ? " and observation car" : "")}: the wye's tail at {wye.Name} holds {wye.TailRoom:0} m and needs {longest:0} m; running on as it is.";
                return null;
            }
            if (!f.Room(graph, longest) || !b.Room(graph, longest))
            {
                why = "can't run around its train: there's no room past one end of the passing siding; running on as it is.";
                return null;
            }

            if (carryBag)
            {
                // Engine and baggage car run around to the observation car (if any), take it through the
                // wye, set it on the far end platform outward, and run around again to couple on the front:
                // engine, baggage car, coaches, observation car.
                var withBag = new List<string> { Cut(bag, false, "Turning: cutting off the engine and baggage car") };
                List<Car> middle = coaches.Skip(1).Take(coaches.Count - (carryObs ? 2 : 1)).ToList();
                if (carryObs)
                {
                    withBag.AddRange(RunAround(graph, loop, b, f, bagLength, "fetching the observation car"));
                    withBag.Add(Couple(CouplerAt(graph, obs, f), obs, "Turning: coupling to the observation car"));
                    withBag.Add(Cut(obs, false, "Turning: cutting off the observation car"));
                    withBag.AddRange(Route(graph, loop, f, b, wyeSide, wye, true, allLength, "with the baggage and observation cars"));
                    withBag.Add(Couple(CouplerAt(graph, middle[0], b), middle[0], "Turning: setting the observation car on the rear"));
                    withBag.Add(Cut(obs, true, "Turning: cutting off the engine and baggage car"));
                    withBag.AddRange(RunAround(graph, loop, b, f, bagLength, "running around the train"));
                }
                else
                {
                    withBag.AddRange(Route(graph, loop, b, f, wyeSide, wye, true, bagLength, "with the baggage car"));
                }
                Car front = middle[middle.Count - 1];
                withBag.Add(Couple(CouplerAt(graph, front, f), front, "Turning: coupling on the front"));
                withBag.Add("release" + Sep + "Turning: brakes off");
                return withBag;
            }

            var steps = new List<string> { Cut(power.Last(), false, "Turning: cutting off the engine") };
            if (carryObs)
            {
                steps.AddRange(RunAround(graph, loop, b, f, powerLength, "fetching the observation car"));
                steps.Add(Couple(CouplerAt(graph, obs, f), obs, "Turning: coupling to the observation car"));
                steps.Add(Cut(obs, false, "Turning: cutting off the observation car"));
                steps.AddRange(Route(graph, loop, f, b, wyeSide, wye, needTurn, obsLength, "with the observation car"));
                Car newRear = coaches[0];
                steps.Add(Couple(CouplerAt(graph, newRear, b), newRear, "Turning: setting the observation car on the rear"));
                steps.Add(Cut(obs, true, "Turning: cutting off the engine"));
                steps.AddRange(RunAround(graph, loop, b, f, powerLength, "running around the train"));
                Car newFront = coaches[coaches.Count - 2];
                steps.Add(Couple(CouplerAt(graph, newFront, f), newFront, "Turning: coupling on the front"));
            }
            else
            {
                steps.AddRange(Route(graph, loop, engineSide, f, wyeSide, wye, needTurn, powerLength, "the engine"));
                Car newFront = engineSide == f ? coaches[0] : coaches.Last();
                steps.Add(Couple(CouplerAt(graph, newFront, f), newFront, "Turning: coupling on the front"));
            }
            steps.Add("release" + Sep + "Turning: brakes off");
            return steps;
        }

        // Moves the whole train into a passing loop near it, clear of both switches, and plans again there.
        private static List<string> Park(Graph graph, BaseLocomotive loco, List<Car> cars, List<Car> power, float powerLength, out string why)
        {
            why = null;
            float length = AutoEngineerPlanner.CalculateTotalLength(cars);
            Vector3 at = graph.GetPosition(loco.LocationF);
            List<Loop> choices = LoopsNear(graph, at, LoopSearch).Where(l => l.Room >= length && l.AroundRoom(graph) >= powerLength).ToList();
            if (choices.Count == 0)
            {
                why = "is too long for the wye and there's no passing siding near enough to run around it; running on with the engine at the rear.";
                return null;
            }
            // Nearest, and the siding rather than the main.
            Loop best = choices.OrderBy(l => Mathf.Round(Fuel.Flat(l.Center, at) / 100f)).ThenBy(l => l.Priority).First();
            // Center the train inside the siding so both ends sit well clear of the switches.
            bool xFar = Fuel.Flat(best.X.Position, at) > Fuel.Flat(best.Y.Position, at);
            Location stop = best.ParkSpot(graph, xFar, length);
            return new List<string> { Go(stop, "Turning: pulling into a siding to run around the train"), "replan" };
        }

        // From one end of the loop to the other, turning on the wye on the way when asked.
        private static IEnumerable<string> Route(Graph graph, Loop loop, Side from, Side to, Side wyeSide, Wye wye, bool turn, float length, string what)
        {
            var steps = new List<string>();
            Side side = from;
            if (turn)
            {
                if (side != wyeSide)
                {
                    steps.AddRange(RunAround(graph, loop, side, wyeSide, length, "heading for the wye"));
                    side = wyeSide;
                }
                steps.AddRange(WyeSteps(graph, wye, length, loop.Center, what));
            }
            if (side != to)
                steps.AddRange(RunAround(graph, loop, side, to, length, "running around the train"));
            return steps;
        }

        // Out past one switch, along the other track, and out past the far switch.
        private static IEnumerable<string> RunAround(Graph graph, Loop loop, Side from, Side to, float length, string what)
        {
            yield return Go(from.Beyond(graph, length), "Turning: " + what);
            yield return Via(loop.AroundMiddle(graph), "Turning: " + what);
            yield return Go(to.Beyond(graph, length), "Turning: " + what);
        }

        // One end of a loop.
        private sealed class Side
        {
            public readonly TrackNode Node;
            public readonly TrackSegment Out;

            public Side(Loop loop, bool x)
            {
                Node = x ? loop.X : loop.Y;
                Out = x ? loop.XOut : loop.YOut;
            }

            public Location Beyond(Graph graph, float length) => Wyes.Along(graph, Node, Out, length + Wyes.Clearance);

            // Whether there's room past the switch for this much train before the track ends.
            public bool Room(Graph graph, float length)
            {
                Wyes.Run run = Wyes.Walk(graph, Node, Out);
                return !run.DeadEnd || run.Length >= length + Wyes.Clearance + 3f;
            }

            public override bool Equals(object obj) => obj is Side s && s.Node == Node;
            public override int GetHashCode() => Node.GetHashCode();
            public static bool operator ==(Side a, Side b) => ReferenceEquals(a, b) || (!ReferenceEquals(a, null) && a.Equals(b));
            public static bool operator !=(Side a, Side b) => !(a == b);
        }

        // Where to couple to a car's end facing a side of the loop.
        private static Location CouplerAt(Graph graph, Car car, Side side)
        {
            Vector3 at = side.Node.Position;
            Car.LogicalEnd end = Fuel.Flat(graph.GetPosition(car.LocationFor(Car.LogicalEnd.A)), at) < Fuel.Flat(graph.GetPosition(car.LocationFor(Car.LogicalEnd.B)), at)
                ? Car.LogicalEnd.A : Car.LogicalEnd.B;
            // As Waypoint Queue does: just past the coupler, facing into the car.
            return car.LogicalToEnd(end) == Car.End.F
                ? graph.LocationByMoving(car.LocationF, 0.5f, false, true)
                : graph.LocationByMoving(car.LocationR, -0.5f, false, true).Flipped();
        }

        // Whether the train has a baggage or observation car, whose places in the train matter.
        public static bool HasPlacedCars(IEnumerable<Car> cars) => cars.Any(c => c.CarType == Baggage || c.CarType == Observation);

        private static bool IsPower(Car car) => car.CarType.IsLocomotive || car.CarType.IsTender;

        // The passing loop the coaches stand in, if any: from each end of the coaches, out along the
        // track to a switch they're behind (entered from its branch side), and a way round between
        // the two that doesn't use the coaches' track.
        public static Loop StandingIn(Graph graph, List<Car> coaches)
        {
            Car first = coaches.First(), last = coaches.Last();
            Location endFirst = FarEnd(graph, first, last), endLast = FarEnd(graph, last, first);
            var taken = new HashSet<TrackSegment>();
            foreach (Car car in coaches)
            {
                taken.Add(car.LocationF.segment);
                taken.Add(car.LocationR.segment);
            }
            List<Behind> side1 = SwitchesBehind(graph, endFirst, graph.GetPosition(endLast), taken);
            List<Behind> side2 = SwitchesBehind(graph, endLast, graph.GetPosition(endFirst), taken);
            foreach (var pair in side1.SelectMany(x => side2.Select(y => (x, y))).OrderBy(p => p.x.Distance + p.y.Distance))
            {
                var exclude = new HashSet<TrackSegment>(taken);
                exclude.UnionWith(pair.x.Walked);
                exclude.UnionWith(pair.y.Walked);
                Loop loop = Close(graph, pair.x.Node, pair.x.Arrived, pair.y.Node, pair.y.Arrived, exclude);
                if (loop != null)
                {
                    loop.Track = exclude;
                    loop.TrackLength = loop.AroundLength;
                    return loop;
                }
            }
            return null;
        }

        // A switch out along the track from the end of a train, with the train on its branch side.
        private sealed class Behind
        {
            public TrackNode Node;
            public TrackSegment Arrived;
            public float Distance;
            public HashSet<TrackSegment> Walked;
        }

        // The end of a car away from another car.
        private static Location FarEnd(Graph graph, Car car, Car other)
        {
            Vector3 away = graph.GetPosition(other.LocationF);
            return Fuel.Flat(graph.GetPosition(car.LocationF), away) >= Fuel.Flat(graph.GetPosition(car.LocationR), away) ? car.LocationF : car.LocationR;
        }

        // Switches out along the track from a train's end (away from its other end), within reach.
        private static List<Behind> SwitchesBehind(Graph graph, Location end, Vector3 otherEnd, HashSet<TrackSegment> taken)
        {
            var found = new List<Behind>();
            TrackSegment segment = end.segment;
            TrackNode toward = Fuel.Flat(segment.a.Position, otherEnd) >= Fuel.Flat(segment.b.Position, otherEnd) ? segment.a : segment.b;
            var walked = new HashSet<TrackSegment>();
            float distance = Fuel.Flat(graph.GetPosition(end), toward.Position);
            for (int guard = 0; guard < 200 && distance < 1500f; guard++)
            {
                walked.Add(segment);
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(toward);
                if (connected.Count == 1)
                    break;
                TrackSegment next;
                if (graph.IsSwitch(toward) && graph.DecodeSwitchAt(toward, out TrackSegment enter, out _, out _))
                {
                    if (segment != enter)
                    {
                        // Clear of the switch, or the engine can't get past the coaches.
                        if (distance >= Wyes.ClearanceAt(graph, toward) - 3f)
                            found.Add(new Behind { Node = toward, Arrived = segment, Distance = distance, Walked = new HashSet<TrackSegment>(walked) });
                        next = enter;
                    }
                    else
                    {
                        next = Wyes.OnwardFromPoints(graph, toward, enter);
                    }
                }
                else if (connected.Count == 2)
                {
                    next = connected[0] == segment ? connected[1] : connected[0];
                }
                else
                {
                    break;
                }
                if (next == null || taken.Contains(next) && next != segment)
                    break;
                TrackNode beyond = next.GetOtherNode(toward);
                distance += next.GetLength();
                segment = next;
                toward = beyond;
            }
            return found;
        }

        // A loop from switches X and Y, each with the standing track arriving on its branch side, if
        // there's a way round from Y's other branch to X's other branch that leaves out these segments.
        private static Loop Close(Graph graph, TrackNode x, TrackSegment xArrived, TrackNode y, TrackSegment yArrived, HashSet<TrackSegment> exclude)
        {
            if (x == y || !graph.DecodeSwitchAt(x, out TrackSegment xEnter, out TrackSegment xa, out TrackSegment xb)
                || !graph.DecodeSwitchAt(y, out TrackSegment yEnter, out TrackSegment ya, out TrackSegment yb))
                return null;
            TrackSegment xOther = xArrived == xa ? xb : xArrived == xb ? xa : null;
            TrackSegment yOther = yArrived == ya ? yb : yArrived == yb ? ya : null;
            if (xOther == null || yOther == null || !Wyes.OnOpenTrack(xEnter) || !Wyes.OnOpenTrack(yEnter) || exclude.Contains(xOther) || exclude.Contains(yOther))
                return null;
            List<(TrackNode, TrackSegment)> around = WayRound(graph, y, yOther, x, xOther, exclude, out float length);
            if (around == null)
                return null;
            return new Loop { X = x, Y = y, XOut = xEnter, YOut = yEnter, Around = around, AroundLength = length };
        }

        // The shortest way along the track from a node out along a segment to another node, arriving
        // by a given segment, through switches as a train can run, leaving out some segments.
        public static List<(TrackNode from, TrackSegment segment)> WayRound(Graph graph, TrackNode from, TrackSegment first, TrackNode to, TrackSegment arriving, HashSet<TrackSegment> exclude, out float length)
        {
            length = 0f;
            const float limit = 3000f;
            var best = new Dictionary<(TrackSegment, TrackNode), float>();
            var parent = new Dictionary<(TrackSegment, TrackNode), (TrackSegment, TrackNode)?>();
            var open = new List<(TrackSegment segment, TrackNode entered, float length)> { (first, from, first.GetLength()) };
            best[(first, from)] = first.GetLength();
            parent[(first, from)] = null;
            while (open.Count > 0)
            {
                int i = 0;
                for (int j = 1; j < open.Count; j++)
                {
                    if (open[j].length < open[i].length)
                        i = j;
                }
                var (segment, entered, so) = open[i];
                open.RemoveAt(i);
                if (so > best[(segment, entered)] || so > limit)
                    continue;
                TrackNode node = segment.GetOtherNode(entered);
                if (node == to && segment == arriving)
                {
                    var path = new List<(TrackNode from, TrackSegment segment)>();
                    for ((TrackSegment, TrackNode)? at = (segment, entered); at.HasValue; at = parent[at.Value])
                        path.Add((at.Value.Item2, at.Value.Item1));
                    path.Reverse();
                    // Running straight through (no reversing), any way round leaves the engine facing as
                    // it was, even one through a wye, as it leaves Y and comes into X the same way.
                    length = so;
                    return path;
                }
                var onward = new List<TrackSegment>();
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(node);
                if (graph.IsSwitch(node) && graph.DecodeSwitchAt(node, out TrackSegment enter, out TrackSegment a, out TrackSegment b))
                {
                    if (segment == enter)
                    {
                        onward.Add(a);
                        onward.Add(b);
                    }
                    else
                    {
                        onward.Add(enter);
                    }
                }
                else if (connected.Count == 2)
                {
                    onward.Add(connected[0] == segment ? connected[1] : connected[0]);
                }
                foreach (TrackSegment next in onward)
                {
                    if (next == null || exclude.Contains(next) || !Wyes.OnOpenTrack(next))
                        continue;
                    float total = so + next.GetLength();
                    if (best.TryGetValue((next, node), out float known) && known <= total)
                        continue;
                    best[(next, node)] = total;
                    parent[(next, node)] = (segment, entered);
                    open.Add((next, node, total));
                }
            }
            return null;
        }

        // Passing loops near a point a train could pull into whole: a plain track between two
        // switches (no switches along it) and a way round, nearest first.
        public static List<Loop> LoopsNear(Graph graph, Vector3 at, float within)
        {
            var loops = new List<Loop>();
            var seen = new HashSet<TrackSegment>();
            foreach (TrackNode x in graph.Nodes.ToList())
            {
                if (Fuel.Flat(x.Position, at) > within || !graph.IsSwitch(x) || !graph.DecodeSwitchAt(x, out _, out TrackSegment xa, out TrackSegment xb))
                    continue;
                foreach (TrackSegment branch in new[] { xa, xb })
                {
                    if (!Wyes.OnOpenTrack(branch))
                        continue;
                    Wyes.Run run = Wyes.Walk(graph, x, branch);
                    if (run.DeadEnd || run.End == null || run.End == x || !graph.IsSwitch(run.End))
                        continue;
                    // Each standing track once, whichever end it's found from.
                    if (seen.Contains(branch) || seen.Contains(run.Last))
                        continue;
                    var trackSteps = WalkSteps(graph, x, branch);
                    var track = new HashSet<TrackSegment>(trackSteps.Select(s => s.segment));
                    if (track.Any(s => !Wyes.OnOpenTrack(s)))
                        continue;
                    Loop loop = Close(graph, x, branch, run.End, run.Last, track);
                    if (loop == null)
                        continue;
                    seen.Add(branch);
                    seen.Add(run.Last);
                    loop.TrackSteps = trackSteps;
                    loop.TrackLength = run.Length;
                    loop.Track = track;
                    loop.Room = run.Length - Wyes.ClearanceAt(graph, x) - Wyes.ClearanceAt(graph, run.End);
                    loop.Priority = branch.priority;
                    loops.Add(loop);
                }
            }
            return loops.OrderBy(l => Fuel.Flat(l.Center, at)).ToList();
        }

        // The ordered segments of a plain run of track from a switch to the next.
        private static List<(TrackNode from, TrackSegment segment)> WalkSteps(Graph graph, TrackNode from, TrackSegment first)
        {
            var steps = new List<(TrackNode, TrackSegment)>();
            var seen = new HashSet<TrackSegment>();
            TrackNode at = from;
            TrackSegment segment = first;
            for (int guard = 0; guard < 500 && segment != null && seen.Add(segment); guard++)
            {
                steps.Add((at, segment));
                TrackNode next = segment.GetOtherNode(at);
                IReadOnlyList<TrackSegment> connected = graph.SegmentsConnectedTo(next);
                if (connected.Count != 2)
                    break;
                segment = connected[0] == segment ? connected[1] : connected[0];
                at = next;
            }
            return steps;
        }

        // Uncouples a car from its neighbor on the engine side (fromLoco) or the train side, sets the
        // handbrakes on the cars left standing, and releases handbrakes on any cars staying with the
        // engine (e.g. an observation car being pulled away to turn). Returns the car it was cut from,
        // or null.
        public static Car CutCar(BaseLocomotive loco, string carId, bool fromLoco)
        {
            List<Car> train = loco.EnumerateCoupled().ToList();
            Car car = train.FirstOrDefault(c => c.id == carId);
            if (car == null || !StateManager.IsHost)
                return null;
            int i = train.IndexOf(car), l = train.IndexOf(loco);
            int n;
            if (i == l)
            {
                int prev = i - 1, next = i + 1;
                bool prevCoach = prev >= 0 && !IsPower(train[prev]);
                bool nextCoach = next < train.Count && !IsPower(train[next]);
                if (!fromLoco)
                    n = nextCoach ? next : prevCoach ? prev : -1;
                else
                    n = next < train.Count && !nextCoach ? next : prev >= 0 && !prevCoach ? prev : -1;
            }
            else
            {
                // The neighbor toward the engine, or away from it.
                int toward = l < i ? i - 1 : i + 1;
                int away = l < i ? i + 1 : i - 1;
                n = fromLoco ? toward : away;
            }
            if (n < 0 || n >= train.Count)
                return null;
            Car other = train[n];
            Car.LogicalEnd end = car.CoupledTo(Car.LogicalEnd.A) == other ? Car.LogicalEnd.A : Car.LogicalEnd.B;
            Car.LogicalEnd otherEnd = other.CoupledTo(Car.LogicalEnd.A) == car ? Car.LogicalEnd.A : Car.LogicalEnd.B;
            // As Waypoint Queue does: close the angle cocks, part the hoses, pull the cut lever.
            car.ApplyEndGearChange(end, Car.EndGearStateKey.Anglecock, 0f);
            car.ApplyEndGearChange(end, Car.EndGearStateKey.IsAirConnected, false);
            other.ApplyEndGearChange(otherEnd, Car.EndGearStateKey.CutLever, 1f);
            other.ApplyEndGearChange(otherEnd, Car.EndGearStateKey.Anglecock, 0f);
            other.ApplyEndGearChange(otherEnd, Car.EndGearStateKey.IsAirConnected, false);
            int cut = Mathf.Max(i, n);
            List<Car> left = l < cut ? train.Skip(cut).ToList() : train.Take(cut).ToList();
            List<Car> kept = l < cut ? train.Take(cut).ToList() : train.Skip(cut).ToList();
            foreach (Car c in left.Where(c => !IsPower(c)))
                c.SetHandbrake(true);
            foreach (Car c in kept.Where(c => !IsPower(c) && c.air != null && c.air.handbrakeApplied))
                c.SetHandbrake(false);
            UpdateCars(loco);
            return other;
        }

        // Air through the whole train and handbrakes off.
        public static void Release(BaseLocomotive loco)
        {
            foreach (Car car in loco.EnumerateCoupled().ToList())
            {
                ConnectAir(car);
                if (!IsPower(car) && car.air.handbrakeApplied)
                    car.SetHandbrake(false);
            }
            UpdateCars(loco);
        }

        // Hoses joined and angle cocks open to the cars either side; closed at an open end.
        public static void ConnectAir(Car car)
        {
            foreach (Car.LogicalEnd end in new[] { Car.LogicalEnd.A, Car.LogicalEnd.B })
            {
                if (car.TryGetAdjacentCar(end, out Car adjacent))
                {
                    Car.LogicalEnd facing = adjacent.CoupledTo(Car.LogicalEnd.A) == car ? Car.LogicalEnd.A : Car.LogicalEnd.B;
                    adjacent.ApplyEndGearChange(facing, Car.EndGearStateKey.IsAirConnected, true);
                    adjacent.ApplyEndGearChange(facing, Car.EndGearStateKey.Anglecock, 1f);
                    car.ApplyEndGearChange(end, Car.EndGearStateKey.IsAirConnected, true);
                    car.ApplyEndGearChange(end, Car.EndGearStateKey.Anglecock, 1f);
                }
                else
                {
                    car.ApplyEndGearChange(end, Car.EndGearStateKey.Anglecock, 0f);
                }
            }
        }

        // Tells the Auto Engineer its train has changed.
        public static void UpdateCars(BaseLocomotive loco)
        {
            var update = AccessTools.Method(typeof(AutoEngineerPlanner), "UpdateCars");
            if (update != null && loco.AutoEngineerPlanner != null)
                update.Invoke(loco.AutoEngineerPlanner, new object[1]);
        }
    }
}
