# Conductor

[![License: MITNC-1.0](https://img.shields.io/badge/License-MITNC--1.0-red.svg)](https://github.com/the-shop/mitnc/blob/main/LICENSE)

**Download:** [railroadermods.com/mod/conductor](https://railroadermods.com/mod/conductor) (virus-scanned releases), or install and keep it updated with the [Switchyard mod manager](https://github.com/jamesplotts/switchyard).

A Railroader mod for the 0.6 built-in mod loader. Download it from the [Releases](https://github.com/jamesplotts/conductor/releases) page.

Conductor runs a passenger train between the stations you pick. It drives the train with Auto Engineer waypoints, not Road mode, so it can take the train anywhere: station tracks, branches, and fuel stops.

## Using it

Couple your coaches to an engine, open the engine (click it), and on the **Car** tab press **Conductor**.

- **Timetable Mode:** instead of running back and forth, the train runs the game's own timetable (turn the timetable on in Preferences and write it in the Timetable window). Tick the passenger trains the engine runs. It calls at each train's stations in order and doesn't leave a station before that train's time there (late, it leaves as soon as passengers are done). At the end of one train it goes out as the next ticked train that leaves from that station (the first one due away after the train it just ran was due in), turning on the wye first if the engine would be at the back. **Start** picks the ticked train due away soonest from the station nearest the engine, or else the one due away soonest anywhere, and runs to its first station. With **Lay Up Overnight** on, a wait of more than 90 minutes for the next train is spent parked (as below): overnight layovers come back at **Resume At** (or 30 minutes before the first train if that's earlier), and daytime gaps come back 30 minutes before the next train; **Last Run Starts** isn't used. The game gathers passengers at each station for the timetabled trains, so they turn up when the trains are due. The **Running As** field shows which train the engine is now.
- **Stations:** every station on the map, in order along the line, with branches under their junction. Tick the ones to call at. The train runs them top to bottom and back; the first and last ticked are the ends of the line. Stations you haven't bought or built track to yet aren't listed. The list is worked out fresh each time, so stations from an expansion show up as soon as their track is open.
- **Last Run Times:** under Timetable Mode, how long the train's last run from one end of the line to the other took, each way: the total, how much of it was moving and how much standing at stations, and when it reached and left each station along the way (as time since it left the first one, like "Alarka arr 0:14 dep 0:16"). Use it to work up a timetable that the train can actually keep. A run counts from leaving one end of the line to arriving at the other; it's timed whichever mode the train is in, and kept with the save.
- **Shortest Stop:** the least time the train stands at each station, even when nobody is getting on or off (30 seconds unless you change it). Outside Timetable Mode, a train whose coaches are completely full leaves right away once everyone getting off is clear. Give it longer if another mod, such as Railside Dispatch, loads baggage or mail at stations: Conductor doesn't know when that's done.
- **Wait to Fill Up:** for each station on the line, how full the coaches should be before the train leaves (Don't wait, 25% up to 100%). The train holds there, boarding passengers as they turn up, until it's that full or it has waited as long as **Wait No Longer Than** (1 hour unless you change it).
- **Use Station Sidings:** where a station has a passing siding beside the main line, the train stops on the siding, clear of both switches, and leaves the main open (when it fits; otherwise it uses the main). On by default. Off, the train stops on the main line.
- **Avoid Oncoming Trains:** on the way to a station, the train looks about three miles down its route every few seconds for a train coming the other way. It reads the other train's Auto Engineer route when it has one (Waypoint mode), or follows the switches as they lie in the direction it's moving (Road mode, or driven by hand). If their routes cross head-on, it picks a passing siding on its route that the other train's route goes through, and waits on whichever track the other train isn't taking, stopped 100 feet clear of the switches so it doesn't foul them: the siding if the other train is on the main, the main if it's routed through the siding. It takes the farthest one it can be into in time, else the nearest. Standing in a siding already (at a station, say) with the other train routed around it, it just waits there. Once the other train is off the siding and its route no longer crosses it, the train carries on. It doesn't wait for a train still more than about two miles away along its route, and a switching move only counts up to where it reverses. It gives up if the other train hasn't come any closer in five minutes, or after half an hour of game time, and doesn't wait for that train again for fifteen minutes. Two Conductor trains don't both take the siding: one holds the main. On by default.
- **Announce Departures:** posts a console message whenever the train departs a station (with clickable engine and station links), including whether it is `on time` or how many minutes late/early in Timetable Mode (matching Railroader's Auto Engineer messages). On by default; untick per engine to silence.
- **Oppose Train:** under **Stations** (outside Timetable Mode), pair two passenger trains to oppose each other so they don't catch up. Setting it on one train automatically links both. When either train reaches an end of the line and finishes unloading, turning, and boarding, it waits there (keeping doors open for late-arriving passengers) until the other train is ready at the far end, then both depart together. If both ever end up at the same end, the earlier arrival leaves first so they separate cleanly; if the partner is stopped, disabled, or laid up for the night, the waiting train leaves immediately.
- **Fuel Stops:** set **Refuel Below** (triggers after any stop — keep it low to avoid mid-run stops unless critical) and optionally **Refuel at Ends Below** (tops up at an end of the line after unloading, while the coaches are empty, before turning and boarding). With **Use Any Open Stop** on (the default), the train uses any water spout, coal chute or diesel stand in an opened area, such as the Whittier engine shop, and later Bryson's engine house once it opens. Turn it off to pick your own with **Add Fuel Stop** (click the track beside the spout). After a station, if the engine's water, coal or diesel is below the threshold, the train pulls up at the nearest fuel stop with the tender's filler right under the spout, fills up, tops up anything else at a stop close by, and carries on.
- **Turn Around:** with **Turn on Wyes** on, at each end of the line the train turns on the nearest wye if the engine would otherwise be at the back for the trip home, at the **Turn Speed** (15 mph unless you change it, up to 45 mph; coupling up is always at 10 mph). Whole-train wye and loop turns use Railroader's native posed waypoints (`PosedWaypoint`): Conductor sets a single oriented waypoint straight back onto the departing platform (or out past the wye exit when turning mid-run) so Railroader's pathfinder routes smoothly through the local wye or turning loop in one move without intermediate stops or premature waypoint braking. When a whole-train posed route isn't available, Conductor falls back to step-by-step wye/loop waypoints. Before each step-by-step turning move (and every few seconds during it) Conductor checks the route the Auto Engineer would take: if the direct way is blocked, say by cars or another train on the main, the AE would happily go round by reversing through the tail and turn the train too early, so instead the train waits, with the reason in its status, and carries on once the way is clear. It only uses a station's own wye (the station nearest it). When the end of the line has no wye, the train leaves with the engine at the back, and turns at the next station along the way that has one. A train too long for the tail stands in a passing siding while the engine cuts off, turns on the wye by itself, runs around the train and couples on at the front. Where the train is standing counts if there's a way around it (spurs and other switches along the tracks are fine); otherwise it pulls into the nearest siding that fits, within about a mile and a half. The tail is measured along the track through any switches, so a wye whose tail runs on up a branch, like Whittier's up the Connelly Creek branch, turns the whole train. An observation car (car type PBO) on the rear, platform outward, can't stay there, since the game pays its 20% fare bonus only when it's the last car with its platform end free: the engine fetches it, takes it through the wye too, sets it on the other end of the train platform outward, then runs around once more to couple on. The standing coaches get their handbrakes on while the engine is away, and the air is connected and the brakes released before the train leaves. Without a passing siding, or with one too short for the engine, the train runs back with the engine at the rear. An engine that's already at the front but running backward is turned the same way, and one at the rear but facing the right way just runs around.
- **Overnight:** with **Lay Up Overnight** on, a train that reaches an end of the line at or after **Last Run Starts** (8:30 pm unless you change it) lets everyone off, takes nobody on, and parks for the night, so no passengers are left aboard. Optionally tick **Refuel Before Parking** to top up fuel and water before heading to park (both overnight and before long Timetable Mode daytime layups). It parks on a nearby repair track that gets the most of the train's cars onto it (even if the tail overhangs the yard lead), so the shop works on them overnight — engine, tender and coaches, since worn coaches cost the railroad passenger reputation. It looks about 2.8 miles out normally (far enough for neighboring engine service, such as Sylva down to Dillsboro) and about five miles out when any car is below 90% or needs oiling. Failing that, it parks in a passing siding nearby (the siding rather than the main); failing that, at the station. At **Resume At** (6:00 am unless you change it) it comes back to the station, boards passengers and starts the day's service. Off by default.
- **Speed:** how fast the Auto Engineer runs between stops.
- **Enabled:** whether Conductor runs this engine at all. It's off for every engine until you turn it on, so freight and work-train engines are left alone (the Car tab shows "off"); turn it on for your passenger engines. Engines already set up for a run count as on. Untick it to take a train over by hand without losing its place, for example to untangle it from another train. The train stops where it is, lets go of any spout, and Conductor leaves it alone; you can drive it or set your own waypoints. Tick it again and the train carries on with what it was doing, from wherever it is now. The Car tab shows "Conductor disabled" meanwhile.
- **Start** puts the Auto Engineer on Waypoint and begins at the nearest ticked station, or the next one ahead when the train is between stations. From partway along the line it goes first the way **First Toward** says, or by default the way the train is moving (the way the engine faces, when it's stopped). **Turn Back** sends the train back to the station it last left and runs the line the other way from there, whether it was heading for a station, pulled into a siding for a meet or going to a fuel stop. At a platform it leaves the other way; during a layover it sets the way it goes in the morning; it does nothing partway through a wye turn (press it again once the turn is done). **Stop** hands the train back to you.

At each station the train waits until everyone for that station is off, and until it's full or nobody is left waiting for the stations ahead (and as long as Shortest Stop and Wait to Fill Up say). The coaches only take on passengers for the stations still ahead on that leg. If the train leaves full with people still waiting, Conductor says so in the message log; another coach would carry them. The game log (Player.log) notes every departure with how many seats were taken.

Where the station's building is loaded, the train stops with the middle of its coaches beside it, the engine running on past so it doesn't take up the platform; the whole train stays on the platform track where it fits.

The **Log** at the bottom of the window lists what Conductor has done with that engine, newest first: arrivals and departures, meets, wye turns, fuel stops and anything it's waiting for. Scroll back to see why a train did what it did.

Taking the Auto Engineer off waypoints stops Conductor for that train.

## Good to know

- Don't run another mod that drives the same engine (Passenger Helper, say) at the same time. Waypoint Queue can stay installed. While Conductor is running an engine, Waypoint Queue can't add waypoints or apply a route to it (you get a message saying so), and any queue or looping route it already had for that engine is cleared, so it can't take the train over. Other engines are left to Waypoint Queue. While Conductor is running an engine, the Choose Waypoint button in its engine controls is greyed out and the waypoint key does nothing; untick Enabled or press Stop to pick a waypoint yourself.
- The game's own Auto Engineer station stops (the AI passenger stop setting) are switched off for engines Conductor is running, since Conductor makes the stops itself; the game's version stops short of the platform when the train is backing up. Other engines are unaffected.
- The Auto Engineer throws switches itself on the way, unless a car is standing on one or it is under dispatcher (CTC) control.
- Settings and runs are saved with the game. In multiplayer, the host runs the trains; everyone sees the window.

## Changelog

### 0.2.35 (2027-01-02)
- **Turn before overnight parking (including with Refuel Before Parking):** when **Turn on Wyes** is enabled, Conductor now simulates the morning move from the overnight repair track or siding back to the starting station and parks using a native posed waypoint oriented for the morning run — turning smoothly through the local wye on the way (e.g. Bryson wye → Bryson repair track, Sylva wye → Dillsboro repair track, or Alarka Jct → Bryson repair track) and preventing the Auto Engineer from un-turning the train while entering the yard. Trains too long for the wye tail turn at the local wye first and then park in their turned orientation, and trains staying overnight at a station turn onto the departing platform spot (and return to the station after **Refuel Before Parking**).
- **Automatic bypass rerouting around stopped work/MOW trains:** while running on a waypoint (`ToStation`, `ToFuel`, `LaidUp`), Conductor now checks every 5 seconds whether a stopped train or car is blocking or fouling a switch on its stale cached Auto Engineer route ahead and, when an open parallel bypass track exists, automatically forces a route rebuild around it instead of following a backing MOW train into a siding and stopping behind its bumper.
- **Smarter meets around spurs and interchanges:**
  - If Conductor is already standing in a passing loop (such as Whittier station) and an oncoming train is occupying the single track ahead before turning off into a spur/interchange, it now holds in place until the main line clears instead of trying to back out to a siding behind it.
  - Gated relaxed reverse-siding backup (`Behind(..., relaxed: true)`) on an actual head-on block/deadlock so a train reversing into a spur a mile ahead no longer causes Conductor to back up into a siding behind it or broadcast a false "no passing siding" warning.

### 0.2.34 (2026-12-30)
- **Take coal before water when both are needed:** when a steam engine needs both coal and water (e.g. end-of-day **Refuel Before Parking** or **Refuel at Ends Below**), Conductor now heads to the nearest **coal chute first** and then tops up water right beside it, instead of stopping at a closer standalone station water column first and still having to drive over to the coal tower afterward. Also ensures follow-up refueling before layup or at line ends still tops up the second load even if the nearest water column is more than 200 m from the coal tower.

### 0.2.33 (2026-12-27)
- **Multi-track stations automatically avoid occupied platform tracks:** in **Auto** mode at stations with more than one platform track (such as Dillsboro, Whittier, Sylva, Bryson, or dual-mainline stations), Conductor now checks whether each candidate platform track is occupied by another train or unroutable and automatically picks an open track around it (both on normal station approach and posed-waypoint return). If stopped near a multi-track station behind another train, `ToStation` rechecks every 5 seconds and switches to an open platform track.
- **Re-enabling Conductor at a platform serves the station in place:** when you disable Conductor, move a train onto an open platform track at its destination station, and re-enable Conductor, `Resume()` now calls `Arrive()` directly instead of re-issuing `Head()` and shuffling the train onto an occupied adjacent track.
- **Eliminated dual-mainline meet oscillation:** `LookAhead` now checks `Meets.LineClearAhead` before entering `Phase.Meeting`; when a fresh car-aware route around the oncoming train is already open (e.g. on a parallel dual-mainline track), Conductor clears the stale cached route and reroutes smoothly instead of repeatedly entering and clearing a backup meet.
- **Blocked-layover recovery & main-line switch clearance:**
  - If a train heading to lay up overnight gets blocked on a yard lead or repair track for more than 60 game seconds (e.g. meeting a freight nose-to-nose in an engine terminal), Conductor automatically excludes the blocked track and backs out to an alternate open repair track, nearby siding, or station — clearing both the yard lead and main-line switches.
  - `Layover.FindBestRepairTrack` now checks (`ClearsMainLine`) that any tail overhang on a short repair track stays clear of higher-priority main-line switches so overnight trains never foul the main line.
- **15-second debounce on Oppose Train early release:** a train holding at an end of the line now waits 15 real seconds before releasing early when its opposing partner appears to head toward the same end, preventing a quick **Turn Back** double-click or brief manual shuffle from breaking opposite-end sync.

### 0.2.32 (2026-12-27)
- **Never abandon a meet siding into a physically blocked track:** `Meets.LineClearAhead` now reports whether the other train is still physically blocking or fouling our route ahead (`physicallyBlocked`). While the single track ahead is physically blocked, the 5-minute stall and 30-minute patience timers no longer pull Conductor back out of the siding head-on toward the blocking train — instead Conductor stays safely in the siding, updates its status (`Waiting for <other>: blocking the line ahead`), posts a single console heads-up, and resumes immediately once the line clears.

### 0.2.31 (2026-12-27)
- **Meets wait near the exit switch ahead:** trains taking a passing siding for a meet now pull up to the fouling-clearance point near the switch ahead (`Wyes.ClearanceAt`: switch fouling distance + 15 m, minimum 30.5 m) instead of stopping halfway between the two switches. Trains backing into a siding behind similarly back in just far enough to clear the near exit switch ahead, minimizing backup distance and getting underway faster once the line clears.

### 0.2.30 (2026-12-27)
- **Meets resume as soon as the line ahead is clear:** Conductor no longer waits for another train to physically pass both tracks of the meet siding when the route ahead is already clear (such as an MoW/work train working the adjacent siding track, or an opposing train that cleared into a siding/spur or past the exit switch ahead of us). Checks our actual car-aware route forward and switch fouling clearance every 2 seconds.
- **Fixed head-on deadlocks between two Conductor trains:**
  - When two trains stop nose-to-nose and Railroader clears or truncates their cached Auto Engineer routes (`"Route to waypoint is blocked."`), Conductor now falls back to a car-ignoring route (`PlannedRouteOf`) so both trains still see each other's full intended path and symmetrically determine which train backs up.
  - `Choose()` no longer picks passing sidings located *behind* the oncoming train (`otherAtIndex <= p.EntryIndex`).
  - A train blocked for 10 s on the way to an unreachable meet siding automatically aborts that meet and re-evaluates so the nearer train immediately backs into a siding behind.
  - Reverse siding search (`Behind`) now follows the main line past thrown spur switches (up to 6 km), uses the rearmost car's outward tangent on sharp curves, and verifies reverse routability before committing.
- **Two refueling thresholds during service:** kept **Refuel Below** as the any-time/critical mid-run threshold and added **Refuel at Ends Below** (`Off`, `25%–90%`) under **Fuel Stops** to top up at line ends right after unloading while coaches are empty (before turning and boarding).
- **Refuel Before Parking:** added a toggle under **Overnight** to top up fuel and water (< 95%) before heading to the overnight / layup parking spot.

### 0.2.29 (2026-12-26)
- **Station departure console messages & timetable lateness:** Conductor now broadcasts a console message when departing each station (matching Railroader's native Auto Engineer messages, with clickable engine and station links). In Timetable Mode, messages include the train symbol and whether the train departed `on time` or how many minutes late/early (e.g. `Conductor: D&RGW 2 (train 1) departing Whittier 3 minutes late.`), and the timing is also recorded in the Conductor Log.
- Added a per-engine **Announce Departures** toggle under **Stations** (on by default) so individual trains can be silenced if desired.

### 0.2.28 (2026-12-26)
- **Smooth single-waypoint wye & loop turns using Railroader posed waypoints:** whole-train wye and turning-loop turns now issue a single Railroader 0.6 posed waypoint (`OrderWaypoint` with `ArrivingEnd`, `BodyToward`, and preferred junction turns) instead of 5–6 sequential `go`/`via` waypoints. Railroader's own pathfinder routes smoothly through the local wye or turning loop straight back onto the station platform facing the departing direction (respecting **Use Station Sidings** and per-station **Station Track** choices) — eliminating intermediate stops and premature `via`-waypoint braking.
- Enforces a local route-distance cap so posed turns never detour to a distant town's wye, handles save/load, **Reroute**, and disable/resume cleanly, and automatically falls back to step-by-step wye/loop waypoints or engine-only run-around whenever a whole-train posed turn isn't available.

### 0.2.27 (2026-12-26)
- **Fixed `ArgumentNullException` crash in `Meets.Choose`:** `Turns.StandingIn` returned a loop without `Track` populated, causing `Meets.Choose` to throw every 5 seconds when a train was stopped in a passing siding facing an oncoming train (which could abort `TickAll` for other trains). Populated `Track`/`TrackLength` in `Turns.StandingIn`, null-guarded `Meets.Choose`, and isolated each locomotive's `Tick` in `TickAll`.
- **Stronger Oppose Train separation & wye serialization:**
  - Staggered morning wakeup in `LaidUp`: if two opposing trains ever laid up for the same end station, the second stays parked until the first has entered, turned, boarded, and departed that station, automatically restoring opposite-end operation.
  - Temporarily disabling a running opposing train (unticking **Enabled** to fix a switch) no longer makes its partner immediately bolt in the same direction; stopping, unpairing, switching to Timetable Mode, or laying up still releases it.
  - Prevented two Conductor trains from entering the same station's wye simultaneously (`waiting for <other> to finish turning`).

### 0.2.26 (2026-12-23)
- **Higher Turn Speed choices:** expanded the **Turn Speed** dropdown from `10–20 mph` up to `45 mph` (`10, 15, 20, 25, 30, 35, 40, 45 mph`) for long wye tails and turning loops (still capped by the train's main **Speed** and track speed limits; coupling stays at 10 mph).
- **No pointless station trip when starting during a layup window:** clicking **Start** in Timetable Mode or shuttle mode when **Lay Up Overnight** already applies and no passengers are aboard (such as after the last service of the day) now keeps the train parked if it's already standing on a repair track, or sends it straight to park instead of driving to the station and immediately turning around back to the repair track.

### 0.2.25 (2026-12-22)
- **Timetable Mode overnight layover now honors Resume At:** fixed Timetable Mode ignoring **Resume At** and always waiting until 30 minutes before the first departure. Overnight layovers now return at **Resume At** (or 30 minutes before the first departure if that's earlier, so early trains are never missed); daytime gaps (> 90 minutes) continue to return 30 minutes before the next departure. Also hid the unused **Last Run Starts** picker in Timetable Mode and updated the Overnight/Timetable labels.
- **Full line speed to overnight layover spots:** fixed Conductor capping the Auto Engineer speed at 10 mph (`TurnMph`, the coupling speed) when heading to an overnight repair track or siding. It now uses the train's normal **Speed** setting so the Auto Engineer runs at track speed on the main line and obeys yard/siding speed limits automatically.

### 0.2.24 (2026-12-21)
- **Fixed `0.2.23` pull-past regression on distant crossovers/detours:** two-stage switchback pull-past (`ReversalPoint`) now only triggers when the train or pre-reversal route actually passes within 3 m sideways of the destination platform spot on another track (the exact condition that triggers Railroader's `< 1 m` 3D `IsUnderTrain` trap, such as Ela Gold Mine beside Ela's platform), never on distant crossovers or meet detours (such as Sylva–Whittier Dual Mainline).
- `ReversalPoint` now verifies with `AutoEngineerPlanner.TryPlanRoute` that the pull-past waypoint is actually routable before issuing it, and `ToStation` automatically clears any unroutable `"Pulling past switch"` waypoint after 10 s and re-heads directly for the station so a train can never freeze on a stale pull-past waypoint.

### 0.2.23 (2026-12-20)
- **Two-stage switchback into stations from converging sidings:** fixed trains getting hung up when approaching a station from a parallel/converging siding that rejoins the main past the depot (such as Ela Gold Mine converging beside Ela's platform): Railroader's Auto Engineer checks waypoint arrival by 3D distance (< 1 m) without checking the track segment, so it falsely declared arrival while passing alongside the platform on the adjacent track. Whenever reaching a station requires reversing through a switch mid-route, Conductor now first pulls the whole train clear past that switch (`Pulling past switch for ...`) and then reverses cleanly into the platform.
- Fixed `OverSpot` checking 2D distance without verifying the track segment, so a train stopped on an adjacent parallel track is no longer misreported as having reached the platform waypoint.

### 0.2.22 (2026-12-20)
- **Oppose Train end-station deadlock fix:** fixed a train waiting at an end station (e.g. Bryson) staying held when its opposing partner was heading for that *same* end station with the same direction flag (such as pulling into an end station from the yard or loop side). Any active partner targeting or already at our end station now releases the waiting train immediately so it clears the platform and both trains separate into opposite ends.
- **Reroute** clicked on a train holding at an end station for an opposing train now releases the oppose hold so you can dispatch it immediately if needed.

### 0.2.21 (2026-12-20)
- **Oppose Train leaves immediately when partner is heading toward our end:** fixed an opposing train waiting at an end of the line (e.g. Bryson) for its partner to reach the far end (e.g. Sylva) while the partner was actually heading toward the *same* end (Bryson). A waiting train now departs right away when its partner is heading toward its end (outside a far-end turn/boarding) or is already at the same end, letting them meet on the line and sync up at opposite ends on the next arrival.
- **Pulls out of head-on deadlocks:** when two Conductor trains meet head on and both stop with no passing siding between them that fits, the search for a siding behind used to come up empty — each train's readable way on is truncated at the other, so neither looks like it runs through the siding behind — and both just froze. It's now retried without that requirement: the train the tie-break picks (the one with the shorter reverse, or the lower id when equidistant) backs into the nearest passing siding behind and waits on the siding track, and the other train proceeds. Both trains work it out the same way, so only one backs up.
- **Sees a Conductor train held in a meet by a third train:** a Conductor train already in a meet is only skipped when it's meeting *us*; one holding the main for a third train (a freight, say) is now treated as what it is — something in the way — and a siding is taken around it instead of heading straight into it.
- **Moves over only when it's safe:** a train standing on the oncoming train's track pulls over to the other track of the loop only when that track is clear of cars, the oncoming train isn't already in the loop, and there's time to pull out past the switch and reverse in before it gets there; otherwise the log says why not.
- **Waits in sidings that are actually free:** a siding another train's cars are standing in is no longer chosen, and a train already standing in a passing siding now counts the whole loop as the meet's siding.

### 0.2.20 (2026-12-16)
- **Waypoint Queue Plus cooperation:**
  - **Coordinated meets:** When a Waypoint Queue Plus freight is yielding to an oncoming Conductor train, Conductor holds the main instead of also taking a siding; Conductor's meet look-ahead also peeks at a WQP freight's next queued waypoint when it is between moves.
  - **Custom overnight layup & morning startup routes:** Under **Lay Up Overnight** (when Waypoint Queue Plus is installed with saved routes), you can pick a **Layup Route (WQP)** to run at night and a **Startup Route (WQP)** to run at **Resume At** before Conductor resumes passenger service.

### 0.2.19 (2026-12-16)
- **Oppose Train:** pair two passenger trains under **Stations** (outside Timetable Mode) so they stay at opposite ends of the line instead of catching up with each other. Setting it on one train automatically links both. When either reaches an end of the line and finishes unloading, turning, and boarding, it holds there until its partner is also ready at the far end, then both depart together. Self-heals if both trains start at the same end (earlier arrival leaves first) and releases immediately if the partner is stopped, disabled, switched to Timetable Mode, unpaired, or laid up for the night.

### 0.2.18 (2026-12-13)
- **Overnight layover picks the repair track that fits the most cars:** trains laying up for the night no longer skip repair tracks that are shorter than the whole consist. Conductor checks every reachable, unoccupied nearby repair track, determines which end of the train enters first, and parks on the track that gets the most serviceable cars onto the repair span (breaking ties by fully-inside cars, whole-train fit, longest usable track, then nearest).
- Raised the normal repair-track search radius to 4.5 km so trains laying up at places like Sylva travel down to neighboring engine service (such as Dillsboro's repair tracks beside the roundhouse) even before cars are worn, and suppressed false route-refusal warnings in the Conductor Log while probing unroutable turntable stalls.

### 0.2.17 (2026-12-12)

- **Moves over in a passing siding it's standing in:** a train stopped at a station with a track behind it (or any passing siding), with a train coming the other way onto its own track, now moves over to the other track and waits there, instead of saying there's no siding and carrying on toward it. If the other track is too short for the train, the log says so.
- **Backs into a siding when there's none ahead:** when two trains meet head on with no passing siding between them that fits (as between Ela and Whittier), the one nearer a passing siding behind it backs into it, onto the track the other train won't use, and waits for it to pass. Both Conductor trains work it out the same way, so only one backs up; a train meeting one Conductor doesn't run backs up itself if it can.

### 0.2.16 (2026-12-11)
- **Baggage car stays up front** when the engine has to be turned on its own: with the engine at the far end of the train, it takes the baggage car (and the observation car) round the wye with it, sets the observation car back on the rear with its platform outward, and couples on with the baggage car first behind the engine. If the wye's tail is too short for all of them, it turns what fits, as before.
- **Fixed an engine-only turn putting the engine back on the wrong end** (as at Bryson, where the train then left pushing its coaches). Which end of the passing siding the train leaves by now comes from the train itself, not from which switch is nearer the next station as the crow flies.
- **Puts a pushing train right:** if the engine faces the right way but is at the back (baggage car on the rear, observation car leading), the whole train goes through the next wye that takes it, then the engine turns on its own: engine, baggage car, coaches, observation car. Where the wye is too short, it says so once and does it at the next station with a wye that fits. A train of plain coaches just has its engine run around, as before.
- **Turning loops:** if a wye's tail runs on round a loop and back into the line (such as Slightly's Bryson Loop mod), a train too long for the tail turns by running round the loop instead, whole, with no cutting off or running around. The log shows each loop found ("turning loop of … m off the tail").
- Fixed the "couldn't check the route" warning while an engine cut off from its coaches heads for the wye.

### 0.2.15 (2026-12-11)
- **Last Run Times** under Timetable Mode: how long the last end-to-end run each way took, with arrival and departure times at each station, to build a timetable from.
- Fixed an engine cut off to turn on a wye waiting forever ("the direct way is blocked") when the only way to the wye was round its own coaches, as at Bryson. The check for something in the way now counts the train's own coaches as there.

### 0.2.14 (2026-12-08)
- Updated the first-open banner in the Conductor window to point to `railroadermods.com`.

### 0.2.13 (2026-12-07)
- Added a **Reroute** button next to **Stop** and **Turn Back** in the Conductor window: clears the Auto Engineer's active waypoint and cached route, releases switches held for the stale path, and re-issues Conductor's current move so the train plans a fresh route around any train or cars that moved into its way (and releases a stalled meet if clicked while waiting in a siding).
- Updated `Info.json` `url` to the GitHub repository (`https://github.com/jamesplotts/conductor`).

### 0.2.12 (2026-12-06)
- Fixed overnight layover trying to park on purchased-but-unbuilt track or sidings across an unbuilt bridge (such as west of Ela before the Bryson bridge is repaired): wyes, run-around loops, and layover sidings now require built (`Available`) track, `Layover` verifies each candidate repair track or siding is actually routable before sending the train there, and the layover search radius covers adjacent towns like Whittier from Ela.

### 0.2.11 (2026-12-06)
- Fixed per-station **Station Track** choices reverting to `Auto` when closing the Conductor window (Railroader's `TrackSpan.id` contains `:`, which collided with the serializer delimiter). Also fixed explicit **Main** picks centering cleanly on the depot instead of applying passing-siding switch margins.
- Fixed junction stations (such as Alarka Junction) in `Auto` mode sending trains down the wrong line's platform track: Conductor now checks forward reachability to the next stop on the route and picks a platform track that leads onward without reversing (e.g. taking the Alarka branch track when heading to Cochran/Alarka instead of the Almond track).

### 0.2.10 (2026-12-03)
- At an end station with a wye (or run-around), Conductor now unloads arriving passengers first, turns the empty train, and pulls back into the platform to board outbound passengers facing the right way — picking up passengers who arrive during the wye turn and letting Timetable Mode trains depart on time instead of turning at departure time.
- Fixed mixed trains (or long head-end consists with boxcars/baggage ahead of the coaches) stopping short of short platforms with a facing switch just past the end (such as Ela): when stopping before the facing switch would keep the first coach off the platform, Conductor now crosses that switch along the open main route so the coaches reach the platform.
- Fixed main-track detection at stations with spurs branching off the siding (such as Whittier) so unticking **Use Station Sidings** keeps the train on the main track next to the depot, and added a per-station **Station Track** picker under **Stations** for any station with 2+ platform tracks (`Auto`, `Main`, `Siding`, etc.).
- Added per-engine fuel stop exclusion toggles under **Fuel Stops → Use Any Open Stop** (named by Industry or map Area), so you can untick freight-only branch fuel stops to ban an engine from climbing up them.

### 0.2.9 (2026-12-03)
- Fixed observation car run-arounds leaving the observation car's handbrake applied after coupling and cutting it off from the standing coaches (also fixed cutting off single-unit diesel/tank locomotives or tender-first power, and picking the right front coach when the engine is already on the departing end).

### 0.2.8 (2026-11-30)
- Improved switch clearance and siding centering for meets, overnight layovers, station sidings, and run-arounds: Conductor now uses each switch's actual fouling distance (at least 100 ft) and centers waiting or parked trains between both switches' clear points strictly along the chosen track.
- Refined opposing-train meet arbitration so a Conductor train only yields tie-breaking to another Conductor train that is actively running to a station with Avoid Oncoming Trains enabled, and added switch clearance and stopping-spot details to meet log entries.

### 0.2.7 (2026-11-30)
- Fixed clash with Waypoint Queue 2.2.2+ where Conductor's waypoints were intercepted or canceled before the train could move: Conductor now sends waypoints via `SetOrdersValue` directly, runs the Waypoint Queue guard before issuing the first waypoint on Start, matches all overloads of Waypoint Queue's order/cancel/controller methods across versions, bypasses Waypoint Queue's `AutoEngineerOrdersHelper` prefixes for conducted engines, and resets the guard cleanly on mod unload.

### 0.2.6 (2026-11-29)
- Timetable Mode now automatically updates the locomotive's Train Crew Timetable Symbol whenever a train starts or switches to the next train at the end of a run (so the game's UI and other mods see the new symbol right away with full turnaround time to load).
- Hardened Timetable Mode startup if a train's first station isn't open yet, and stopped outward platform track checks from walking onto purchased-but-unbuilt track or bridges.

### 0.2.5 (2026-11-29)
- Reworked station stop targeting to deduce platform geometry, dead ends, approach direction, and leading consist end directly from the track graph (works across any map):
  - Dead-end termini and repair tracks now keep a 5 m clearance before bumpers instead of placing waypoints right on the bumper node.
  - Platform ends and leading consist end are determined from the actual track route rather than straight-line distance, handling curved approaches, switchbacks, nearby wyes/sidings, and retries cleanly.
  - Outward track checks walk segment-by-segment past the platform end, passing trailing switches and stopping cleanly before facing points even across short segments.
  - Passing-siding stops now check along-track distances and fall back to the main platform track if clearing both switches can't keep a coach on the platform.
- Starting or re-enabling Conductor after moving a train by hand (including out of an overnight layover) now picks up from where the train actually is and pulls into a nearby end station instead of skipping it or heading back to yesterday's station; Turn Back reverses from the train's actual position and shuts off a fuel spout if pressed while fueling.
- Outside Timetable Mode, when all coaches are filled to capacity and nobody is still getting off, the train leaves immediately instead of waiting out Shortest Stop.

### 0.2.4 (2026-11-26)
- Fixed trains stopping with "couldn't get into" a station whose platform track is short with a switch just past it, such as Ela: the engine stopped clear of the switch with its coaches still off the platform, and Conductor kept retrying. The engine now runs on up to a switch whose points face it (not over them), and on through one it meets from a branch, so the coaches reach the platform.
- When the coaches still can't reach a platform, Conductor says so instead of "couldn't get into", and Player.log notes why the Auto Engineer refused a route, for bug reports.

### 0.2.3 (2026-11-25)
- Timetable Mode: at the end of a train, the engine takes up the next ticked train due away after that one was due in, so it works through the day's trains instead of running the first one again. Starting Conductor picks the next train due (or one up to 30 minutes late), not one that already ran.
- Use Station Sidings off now really keeps the train on the main line at stations with a passing siding (it used to take the longest platform track, which could be the siding).
- At a station the engine no longer runs on past the end of the platform track over a switch, where it could end up in a spur (a sawmill track, say) and then try to back into the station.
- Waypoint Queue: it can no longer cancel the waypoint of an engine Conductor is driving (it did whenever it tidied away an empty queue, for example with its window open on that engine, and the train then couldn't get into the next station). The "Conductor is driving" message shows at most every 30 seconds.

### 0.2.2 (2026-11-24)
- The Conductor status on an engine's Car tab is on its own line under the Conductor button, so a long status no longer runs over the button.

### 0.2.1 (2026-11-24)
- Waypoint Queue can no longer take over a Conductor train: while Conductor is running an engine, Waypoint Queue can't add waypoints or apply a route to it, and any queue or looping route it already had for the engine is cleared.

### 0.2.0 (2026-11-23)
- **Timetable Mode:** runs the game's own timetable, train by train, instead of shuttling between the ends of the line.
- **Shortest Stop** and **Wait to Fill Up** (with **Wait No Longer Than**) settings for how long the train stands at stations.
- Coaches stop centered on the station building instead of at the far end of the platform track.
- A **Log** at the bottom of the Conductor window shows that engine's Conductor messages.
- **Turn Speed** setting for wye turns and run-arounds (15 mph by default). The train no longer stops halfway along a wye leg.
- Before a turning move, the train checks the Auto Engineer's route and waits if the direct way is blocked, rather than letting the AE reverse through the tail and turn the train too early. It no longer holds a move whose reversal is part of the turn.
- Meets: trains more than about two miles away along their route are ignored, a switching train only counts up to where it reverses, and the train stops waiting for a train that hasn't come closer in five minutes (and doesn't wait for it again for fifteen).
- **Turn Back** now works whenever the train is running: on the way to a station, in a meet siding, heading for a fuel stop, at a platform or during a layover.
- The Choose Waypoint button and key are disabled for engines Conductor is running. Waypoint Queue can stay installed.
- Conductor says in the message log when a train leaves full with passengers still waiting.

### 0.1.1 (2026-11-15)
- Fuel stops learn how far the engine overshoots the spout and correct for it.

### 0.1.0 (2026-11-15)
- First release.

## Install

1. In Railroader, turn on **Preferences > Features > Experimental > Allow Unsafe DLL Mods**, then restart the game.
2. Unzip `Conductor_<version>.zip` into `Documents\Railroader\Mods\`. You should end up with `Mods\Conductor\` holding `Info.json`, `Conductor.dll` and `0Harmony.dll`.
3. On the main menu, open **Mods** and enable Conductor.

## Building

Copy `Paths.user.example` to `Paths.user` and set `GameDir` (and `ModDevDir` for test builds). Then:

- `dotnet build Conductor/Conductor.csproj` builds and copies the mod into `Documents/Railroader/ModDev/Conductor`.
- `dotnet build Conductor/Conductor.csproj -c Release` writes `bin/Conductor_<version>.zip`.

Licensed under [MIT + NO CLAUDE (MITNC-1.0)](LICENSE). Includes Harmony by Andreas Pardeike (MIT). The fuel-stop lining up, and the uncoupling, air and coupling steps of a run-around, follow the approach of Waypoint Queue by PrinceOfPluto (MIT).
