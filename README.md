# MeitouPathTelemetry

A read-only MeitouClient code mod (0.61.0 or later, API 9) that measures pathfinding and movement while you play and writes a report of what it
saw: how long path requests take, how many searches run into the search limit, how often walkers get blocked, which move orders are held or
dropped, where walkers stand on a path without getting anywhere, and when squad members fall away from their walking leader and why. Events are
grouped by place into hotspots, and a random sample of event lines covers the whole session. Since 0.4.0 it also says **who** asks: the
most repeated hopeless requests with the characters behind them and whether the goal is closed off by doors, the names in each hotspot, a
detailed look at each walker that passes its block limit or gives up, and the path queue second by second with the repath bursts that fill it. Since 0.4.2
it also shows MeitouPathfinding's walker fixes (1.3.1 and later), so one text file says whether they are on and when they acted. 0.5.0 fits MeitouClient 0.61: it shows how many requests
use the squad routes (a group sharing one plan) and which other mods patch the same code. **It changes nothing the game does.** It exists to give real numbers before
any pathfinding behaviour is changed.

On the Steam Workshop: [Pathfinding Telemetry Meitou \[dev tool\]](https://steamcommunity.com/sharedfiles/filedetails/?id=3860249113)

## What it measures

| Part | How | Where it runs |
|---|---|---|
| Path requests | Harmony prefix + finalizer on the two request entries, `NavmeshWalkability.FindPath(Vector3, Vector3, NavAgent, List)` (the 3-argument one only forwards to it and may be inlined) and `ContinueRoad` (the later legs of a road route). Time per call, class by straight-line distance (short < 1000, mid 1000-8000, long >= 8000 units), outcome (exact, provisional, unreachable, not found), polygons its searches expanded, whether a search hit the iteration limit, whether the unreachable memory answered, start, goal, radius, door rule. One request of a squad's leader can run several of these calls | the game's path threads |
| A* searches | postfix on `NavQuery.RunSearch`, one whole corridor search: since MeitouClient 0.61 it runs `NavQuery.Search` up to three times (a short first try, then along or without a plan of squares), which counts as one search here and in the game's own counters. Polygons per search (the plan's work included), searches at the limit (100,000), split by caller: inside a path request, inside the gate-code pass (`GateCodeFlood.Search` on the same thread), the path service outside both (squad followers joining the shared way, the nearest point to a goal out of reach), or other | path threads, the gate pass's pool thread |
| Searches booked twice (0.5.0) | postfix on `NavQuery.PlannedPartial`: when a plan of squares finds the goal shut off, the game puts the first search's result back with `Settle`, which also adds to `NavQuery.Stats`, so the game's own counters are higher by these. The report names how many | path threads |
| Squad routes (0.5.0) | prefix + finalizer on `PathService.Answer(PathRequest)`: the request's `SquadRoute` and its plan (leader or follower, and whether the plan let the walker search for itself), with the searches, polygons and time of the whole answer | path threads |
| Other mods' patches (0.5.0) | Harmony's own list of patched methods under `Meitou.Simulation.Navigation` and `.Movement`, read when a report is written; this mod's own are left out | report |
| Gate-code pass | prefix + finalizer on `GateCodeFlood.Search` (each connection test: time, searches) and on `NavSystem.LabelGates` (each pass: game tick it started, time, zones loaded and how many were added or dropped since the pass before, gates, connection tests asked and searched again from the game's own `GateConnectionMemo`, the pass's searches, polygons and limit runs, its thread). The game runs a pass on a pool thread after a zone's navmesh went live or zones were dropped (door changes do not start one) | the pass's pool thread |
| Walker fixes (0.4.2) | MeitouPathfinding 1.3.1's `MeitouPathfinding.Engine.Walkers.Snapshot()` (a list of stable names and numbers), read by reflection from the loaded assembly (no reference, no patch) on the first frame, once every 5 game minutes and at each report; every name it returns is kept, so a counter a later MeitouPathfinding adds shows up without a telemetry change; "not installed" when the assembly is not loaded, "not available in this version" for MeitouPathfinding 1.2.x and 1.3.0 (no `Walkers` type, or no `Snapshot()`), "unreadable" when it fails | main thread (host frame), report |
| Unreachable memory | postfix on `NavmeshWalkability.Remembered`: a request answered from the remembered unreachable goals | path threads |
| Movement events | postfixes on `MovementSystem.AsksAgainBlocked` (each blocked re-ask, and the moment `BlockedRepathLimit` 3 or `ProvisionalBlockedLimit` 5 is passed), `DropBlocked` (blocked walk given up, NPC or player), `LogHeld` (player order held), `LogDropped` (player order dropped), `NoPathFound` (walk with no path, NPC or player), `LeftUnderEnd` (walker under its path's end) | the movement phase |
| Who asks (0.4.0) | prefix on `MovementSystem.SubmitPath` (main thread, inside the movement phase): the character's name, race, squad, task (`CharacterTask`) and the AI's running task (`RunningTask`: task row, target character, site), kept per slot; prefix + finalizer on `PathService.Answer(PathRequest)` (the path thread) look the request's `Character` up there (slot and generation must match) and the path-request probe attaches it to the request | main thread (write), path threads (read) |
| Goal pocket (0.4.0) | once per repeating pair, at its second ask (limit hit or no path), at most 20 a game minute (the report gives how many and their time): the goal's polygon (`NavWorld.TryFindGoalPolygon`), its area, building and door, and a flood over the polygon neighbours and links that does not cross door polygons, capped at 300 polygons | path thread, once per pair |
| Queue and repaths (0.4.0) | `PathService.Pending` after each `SubmitPath` and at the end of each tick, per game second; prefix + postfix on `MovementSystem.Repath(World, RepathCommand)`: the walkers a repath command newly marked `NeedPath`, and which of them `SubmitPath` resubmitted | main thread |
| Block details (0.4.0) | at a block limit (`AsksAgainBlocked`) or give-up (`DropBlocked`), a copy of the walker's own state (position, goal, path cursor and the waypoints around it, held step when the game passes it, task); worked out at the end of the tick in `SlowWorld`: the step tested with `TryStand` and `Slide`, the game's `CanCut` to the current and the previous waypoint, height gap to the navmesh, characters within two radii, whether someone stands on the goal, the AI task and target, the last position on the mesh. At most one per character per game minute and 30 a minute | movement phase (copy), serial phase (read) |
| Path service | the public counters `PathService.Submitted`, `Skipped`, `Pending` and `NavQuery.Stats` (no patch) | main thread |
| Stuck walkers | a read-only tick system at the end of the tick (`SlowWorld`): every 0.5 s it looks at each live, awake character that holds a path in a zone whose navmesh is loaded; one that stays within *Least progress* (20 units) for *No progress after* (10 game seconds) is a candidate. Left out (and counted per rule): candidates in the first *Grace after loading* (20 s) of a world, any task that is not a walk or a follow (Treat, Attack, work ...), and a follower within 50 units of its aim (MeitouClient's `DirectDistance`, read from the game: standing in its slot). A walk (GoTo) with a far goal is always kept. Reported once per stretch with position, goal, race, squad, task and the game's blocked count | main thread, serial phase |
| Squad cohesion | the same tick system, every 0.5 s: for each squad whose leader is awake, has a walk or follow under way and moved more than 5 units in the last 2 s, each other awake member's distance to the leader. A member that has been within *Separated beyond* (120 units) and then stays farther for *Separated for* (8 game seconds) while the leader moves is a separation, recorded once per stretch: squad (player or NPC: a squad with a player character), leader and member (name, race, path radius and its class), the member's task, distance, both positions, whether its path is exact or provisional, its blocked count, whether it passed a block limit or gave up a walk, or found no path, in the 30 s before (from the movement probes), whether its radius is larger than the leader's or its top speed below the leader's speed, and a cause (below). When it ends: its length and farthest distance | main thread, serial phase |

Every patch is read-only: prefixes return nothing and only take a timestamp; postfixes and the finalizer read arguments and results and write
only this mod's own counters. No patch reads the `World` from a path thread. Counters are lock-free (`Interlocked`), event lines go into capped
lock-free logs (the first 100 of each kind per session by default, then only counted), the slowest-10 list takes a lock only for a new top entry, and the
hot path allocates nothing except one box per A* search (Harmony hands `NavQuery.Search`'s tuple result over as an object). A patch body that
throws catches it, counts a fault and carries on; after 5 faults that probe switches itself off and logs it once.

0.4.0's rare-event code (block details, goal hints) is compiled ahead on a background thread at install, and the sampler works out one block
detail and one goal hint for the first character it finds on a loaded navmesh and throws them away, so their first-call cost (2-8 ms measured:
compiling, string formatting, the first navmesh queries) falls at load time and not at the first block limit in play. A block detail costs about
0.6 ms of the end-of-tick serial phase after that, at most 30 a game minute.

## The report

Written to `~/.local/share/MeitouPathTelemetry/` (Windows: `%LOCALAPPDATA%\MeitouPathTelemetry\`) as `path-telemetry.txt` and
`path-telemetry.json`, every 10 minutes of real time, when the game closes, and when you press **Write report** in Mod Settings. `sessions/` keeps
a copy of each of the last 20 sessions, named by when the session started. One session is one run of the game (every world you load in it).

Sections of the text report:

- **Path requests:** per class n, mean, p50, p99, max (ms) and the outcomes; totals, requests answered by the unreachable memory, polygons, and
  requests whose search hit the limit. Mean and max are exact; percentiles come from log-spaced buckets and are within about 5 %.
- **A* searches** (every caller) and the **engine's own counters** (`NavQuery.Stats` since the session began): these two should agree, apart from the
  searches the game books twice, which the line names; they are a cross-check. "Polygons expanded in all requests" counts path requests only.
- **Where the search work went** (the first lines of the summary): searches, polygons, share of all polygons and limit runs for path requests,
  the gate-code pass and other callers. The summary also carries a line each for the squad routes, the walker fixes
  and other mods' patches.
- **A* searches by caller:** the same split with polygons per search and time: for path requests the whole `FindPath` calls (search and the rest),
  for the gate pass its connection tests (`GateCodeFlood.Search`); other callers are not timed.
- **Gate-code passes:** how many ran, total, mean and max time, the threads they ran on, and one line per pass (the first 200): game tick, session
  minute, time, zones loaded with the change since the pass before (`first pass`, `same zone set` (a mesh in it may still have changed: the tests searched again say so), or `+added -dropped`), gates, connection tests
  asked and searched again, searches, polygons, limit runs, thread.
- **Squad routes** (0.5.0): the requests the path service answered, by route: alone, on a path shared by an order to a group, as a plan's leader or
  follower, or on another plan (a shortcut); each with its searches, polygons, polygons per request, mean time, how often a plan's walker went its own way after all, and answers
  with no path.
- **Other mods' patches** (0.5.0): which mods patch which navigation and movement methods, and how (prefix, postfix, transpiler, finalizer); the
  summary names the mods. A change made without Harmony is not seen.
- **Walker fixes** (0.4.2, MeitouPathfinding 1.3.1 and later): at the session's start and now, one line each ("Walker fixes: running (tick N),
  world uses 4 of 4; acted: back-off N, off-mesh recovery N, long steps in pieces N, wall floor band N; faults F"); then whether the walkers
  system is running and at which world tick, how often the host's switches were applied and at which tick, and how many fixes the world uses (or
  which are off, or not on this game version); then one line per fix: its state (`on`, `off in the world`, `not in the world yet` while the
  host's switches have not arrived, `not running yet (no world)`, `not on this game version`), how often it acted, every other counter it
  has (waits from Provisional answers, asks held, runs ended, put back, cursors back, ...) and its faults; then every other number `Snapshot()`
  returned. Last, one small table per fix: what each counter added from one snapshot to the next (the session's start, every 5 game minutes, and
  the report), so it shows *when* each fix acted. The counters are MeitouPathfinding's own, since the game started. The state is what the world
  uses; whether an "off" is the player's switch or a host's cannot be told from the counters. At most 288 snapshots (24 game hours) are kept;
  the report's own "now" always is.
- **Path service:** requests submitted, dropped as stale (replaced before a path thread picked them up), most waiting at once; submits seen by
  `SubmitPath`, the share that came after a repath command.
- **Repeating requests** (0.4.0): requests at the search limit or with no path, grouped by start and goal rounded to 10 units, radius and door
  rule; the 30 most repeated, one entry per pair: count, limit hits, no-path, first and last game minute, spacing (median, shortest, mean seconds
  between asks), results, time and polygons per ask, share of all path time, up to 3 characters who asked (with how often; others counted), asks
  not through the path service, and the goal hint ("POCKET of N polygons joined only through door(s) X (closed now)", "island", or "no pocket").
- **Path queue timeline** (0.4.0): seconds by peak waiting, every second above 50 waiting with its submits, how many came after a repath, the
  repath commands that second and the zones and tasks the submits came from; the repath commands that marked the most walkers, with how many
  asked again.
- **Summary** (at the top, 3-5 lines): separations per game minute (player and NPC squads), the most common cause, the three worst hotspots,
  and the path, give-up and stuck totals.
- **Slowest 10 requests** and **requests with a search at the iteration limit** (the first 100 listed): time, outcome, distance, polygons, radius,
  and start and goal as `zone 20.32 (-51400, 1610, 3674)`. The zone is MeitouClient's zone name; the coordinates are the world position (x, height,
  z), so you can find the spot in game (the debug teleport takes the same numbers).
- **Movement events:** each count, and per game minute.
- **Squad cohesion:** separations per game minute, player and NPC squads, mean and longest duration, mean and farthest distance, the share with
  a member wider than its leader, with a block limit or give-up before, with no path found before (the nearest sign the telemetry has of a
  gap too narrow for the member; it cannot measure portal widths read-only), and counts by cause, by the member's radius class (human <= 5,
  medium 5-10, large 10-16, huge > 16) and by race. Causes, first match wins: *blocked* (a block limit or given-up walk in the 30 s before),
  *no path*, *own walk* (a walk whose goal is farther than the distance from the leader's: not following), *wider than the leader*,
  *slower than the leader*, *busy* (treating, fighting, working ...), *fell behind* (none of these seen). Then the first 100 separation lines.
- **Who is in the hotspots** (0.4.0): for each of the 30 cells, up to 5 characters, one line each: name, race, squad, events by kind, minutes.
- **Block details** (0.4.0): one entry per block limit or give-up (capped), what was read, and the items skipped with why.
- **Hotspots:** every give-up, block limit, limit-hit search, walk without a path, held or dropped order, stuck walker and separation, grouped
  into cells of 200 units: the 30 cells with the most events (counts by kind, first and last game minute, distinct characters and squads),
  then the busiest cell of each game minute (so a late problem shows even after an early one filled the lines). At most 4096 cells.
- **Random sample of event lines from the whole session** (100 by default): a uniform sample of every listed kind, so late minutes appear.
- **Movement event lines** (100; since 0.4.0 kept in 5-game-minute slices: when the log is full, a new slice takes a line from the fullest one, so
  a busy first minute no longer fills it; the limit-hit, separation and gate-pass lines work the same way): block limits passed, given-up walks, held and dropped orders, stuck walkers, each with who (name, race,
  squad), where, the goal, the count and the game tick.
- **Per game minute** (the last 720): requests, limit hits, blocked re-asks, stuck walkers, walks without a path, path time, and since 0.4.0 the peak waiting. A row appears once a game minute is complete.
- **Probes:** each probe's target, whether it is active, how often it fired, faults (16 probes).
- **Probe targets on this MeitouClient version** (the last table): each probe's state, the IL size of the method it took, the versions that
  target is for, and the alternatives it did not take with the reason (not in this version, or "may be inlined").

If no path-request probe can attach, the report says so at the top: "PATH REQUESTS NOT MEASURED ON THIS VERSION: reason" (their searches are
then counted under "path service" or "other"). If the squad routes cannot be read on a later version, their section says why and the rest goes on.

The header line names the report format (7 since 0.5.0; 6 in 0.4.2; 5 in 0.4.0 and 0.4.1; 4 in 0.3.1; 3 in 0.3.0; the JSON carries `reportFormat`, `requestsNotMeasured`,
`searchesByCaller`, `gatePasses`, per probe `il`, `versions` and
`notTaken`; since 0.4.0 also `repeats`, `queue` (`peakPerSecond` as [second, peak, submits, fromRepath], `bursts`, `repaths`), `blockDetails`,
`who` on each listed request, and `named` per hotspot; since 0.4.2 `walkerFixes` with `now` (`status`, `line`, `gameMinute`, `why`, `values`:
every name and number `Snapshot()` returned) and `snapshots` (per snapshot `gameMinute`, `status` and the same names); since 0.5.0
`squadRoutes`, `otherModsPatches`, `engineBookedTwice` under `searches` and `pathService` under `searchesByCaller`, and no `engineGuards`).

How to read it: limit hits and held or dropped orders are the rare, important ones; look at their positions. Blocked re-asks are frequent and
normal (a walker bumping into another asks again); the block *limit* lines are the interesting ones. A stuck line is a candidate, not a verdict:
a walker waiting at a closed door or for a squad mate also stands still with a path (the task in brackets helps tell them apart).

## Settings

*Collect path telemetry* (on), **Write report**, *So far* (totals, read-only), *Report folder* (read-only), *No progress after* (10 s, 3-60),
*Least progress* (20 units, 5-100), *Grace after loading* (20 s, 0-120), *Measure squad cohesion* (on), *Separated beyond* (120 units,
40-500), *Separated for* (8 s, 2-60), *Hotspots and sample* (on), *Sampled lines* (100, 0-500), *Keep event lines* (on; off counts only),
*Limit-hit lines* (100) and *Blocked and stuck lines* (100, also the separation lines), 0-2000 each. Everything acts at once.

## Limits

- It measures what the game does; it fixes nothing.
- Stuck detection is a heuristic over positions (see "How to read it"). Walkers on zones whose navmesh is not loaded are skipped.
- A separation's cause is the telemetry's best reading of what it saw, not the engine's reason; *fell behind* means none of the signs it
  watches showed. It cannot tell a narrow portal directly; *no path before* is the nearest sign.
- What is not read (0.4.0): *why* an AI asks again (its decision is not kept anywhere readable); who asked a request made outside the path
  service (MeitouClient's own direct `FindPath` calls; counted as "not through the path service"); the held step at a block limit
  (`AsksAgainBlocked` is not handed it: the step toward the current waypoint stands in, marked "estimated"; `DropBlocked` passes the real one;
  `MovementSystem.Hold` would have it but is small enough to be inlined, so it is not patched); the height gap on terrain without a navmesh;
  MeitouClient's `NavStreamer.SendRepath` itself (in `MeitouClient.dll`, not patched: its commands are seen in `MovementSystem.Repath`). The
  goal-pocket hint ignores the walker's radius (it follows polygon links only) and floods at most 300 polygons.
- What is not read (0.4.2): the walker fixes of MeitouPathfinding before 1.3.1 (1.3.0 has the fixes but no `Snapshot()`; its own Mod Settings
  rows show them); the player's local walker switches (the snapshot holds what the world uses). A game with no host frame (`meitou-tools
  mod-check`) never runs the walker fixes and never takes the snapshots. A read that fails is counted ("reader faults" in the section,
  `readerFaults` in the JSON) and shows "unreadable" with the reason.
- Memory is bounded: 288 walker-fix snapshots, 4096 repeating pairs, 2 hours of queue seconds, 2000 repath commands, 200 block details, capped logs, 4096 hotspot cells with 64 names each, a 500-line sample at most, and 8192 characters in the recent-event map.
- The per-request time is the wall-clock time of the call on its thread; on a busy machine it includes time the thread was not running.
- Percentiles are within about 5 % (buckets); mean and max are exact.
- Searches outside a path call and the gate pass count as "path service" while the path service answers a request, else as "other" (a multiplayer
  client's route proposals, the developer tools). The walkers a repath command marks later, once their running answer arrives
  (`RepathIfCrossedLoaded`), are not in the repath counts.
- The gate pass's own floods (writing codes into regions, not A* searches) are in its pass time but in no search count.
- The game's mod check (`meitou-tools mod-check`) runs on open terrain with synchronous paths, **not the navmesh**: it shows that the mod
  leaves the simulation unchanged, but it never runs the path probes. The benchmark harness (below) covers the navmesh.

## MeitouClient versions

The mod supports the newest MeitouClient onwards: 0.5.0 needs 0.61.0 or later (use 0.4.2 on 0.33.0 to 0.40.0). The probes find their targets by
name and parameter types. On a version that changed one of them only that probe is left out, with the reason in the log and the report, and the
table at the end of the report says whether the running version is one they were checked on (0.61.0).

- **0.5.0:** fits MeitouClient 0.61. The search probe moved from `NavQuery.Search` to `NavQuery.RunSearch`, the gate search, repath and block detail
  (`MovementSystem.CanCut`) lookups take the new parameters. New: squad routes, other mods' patches, the path service's own searches as a caller,
  the searches the game books twice. The section for MeitouPathfinding's engine guards is gone (MeitouPathfinding 2.4.0 removed them). Report format 7.

## Determinism and multiplayer

The mod writes no game state and hashes nothing (no `IStateHashed` system): the world's state hash is the same with it or without it, and
`meitou-tools mod-check` passed with 0.4.2 on (0.33.0 to 0.40.0). It was not run again for 0.5.0, whose patches only read, as before. The mod has no data phase, so it adds nothing to the data
fingerprints a server compares.

In multiplayer only the server simulates and plans paths; clients receive snapshots. On a server the report is the server's (a client's report
shows only what runs on the client). A MeitouClient server requires the same mods on every player (it compares each mod's files), so either every
player installs this mod or nobody runs it.

## Install

Copy all of `bin/Release/MeitouPathTelemetry/` (`MeitouPathTelemetry.dll`, `meitou.json`, `MeitouPathTelemetry.mod`, `README.md`, `LICENSE`)
to `<Kenshi>/mods/MeitouPathTelemetry/`, enable it in the launcher, approve the code-mod prompt, and play. Read the report afterwards.

## Build

- `~/.dotnet/dotnet build -c Release` (the .NET 11 SDK; the `Meitou.References` 0.61.0 package is restored by the build), or against an
  installed release: `-p:MeitouGameDir=<release folder>`. The Workshop text is
  `tools/description.txt`; `python3 tools/modheader.py tools/description.txt MeitouPathTelemetry.mod <header version>` writes it into the `.mod`.
- Tests: `~/.dotnet/dotnet build tests/MeitouPathTelemetry.Tests -c Debug [-p:MeitouGameDir=<release folder>]`, then
  `~/.dotnet/dotnet tests/MeitouPathTelemetry.Tests/bin/Debug/net11.0/MeitouPathTelemetry.Tests.dll` (exit code = failed checks). They cover the
  counters, percentile maths, capped logs, ring, top list, many-thread stress, the stuck rule, the probe guard (missing, inlinable, faults), the
  real probes patching the game's own methods (all 16 active on 0.61.0; results unchanged), the squad route reader on the game's own types, the list
  of other mods' patches, whether the version is one the targets
  were checked on, the alternative-target and optional-probe rules, the settings, the report format (searches by caller,
  gate passes, squad routes), the walker-fixes reader (0.4.2: MeitouPathfinding absent, an older one without `Snapshot()` or without
  `Walkers`, stand-ins that throw, a later one with a new fix and counter, the per-5-minute tables, the section and the summary line, and the real
  MeitouPathfinding 1.3.1 Release build when it is next to this project).

## Benchmark (tools/PathBench, not shipped)

A harness that loads a **copy** of a save in the game's own headless probe world (`meitou-tools probe`'s `ProbeWorld`, with the navmesh), times
every `FindPath` call with its own Harmony patch, and runs fixed scenarios, each in its own process:

```
~/.dotnet/dotnet build tools/PathBench -c Release [-p:MeitouGameDir=<release folder>]
~/.dotnet/dotnet tools/PathBench/bin/Release/net11.0/PathBench.dll all --save <quicksave folder> --out <folder> [--runs 5] [--game <release folder>]
~/.dotnet/dotnet tools/PathBench/bin/Release/net11.0/PathBench.dll survey --save <quicksave folder> [--at x,z]   # towns and gates, to pick spots
```

`all` runs every scenario `--runs` times with the telemetry off and on (interleaved), writes `runs/<scenario>-<mode>-<n>/result.json` (and, with
the telemetry on, the telemetry's own report beside it), then `summary.csv` and `summary.md`: per scenario, mode and number the mean, min, max
and spread (largest distance of a run from the mean, in percent), and the overhead (on against off).

| Scenario | Setup | Measured |
|---|---|---|
| `plain` | 3x3 zones round the leader at the Hub (-51400, 3674), 1x, no orders | 1200 ticks |
| `stream5x` | zones streamed round the leader at the Hub, 5x speed, no orders | 1800 ticks |
| `long` | the leader walks from the Hub to Squin's centre (-62461, 16347), 16,821 units (3x3 zones loaded: long route, navmesh near, provisional beyond) | 900 ticks |
| `gate` | the leader placed outside Squin's east gate (building 18.35:5, door -61475, 16143, out 0.94, -0.34) at (-61287, 16075) walks in to (-61738, 16238) | 900 ticks |
| `squad12` | at the same gate: the leader and the 11 nearest characters that accept the debug menu's Recruit, teleported to the outside spot, walk in on one move order | 1200 ticks |
| `squad-mixed` | at the same gate: the leader, 5 recruited humans, a Swamp Turtle (`3988-gamedata.base`, RACE footprint 25, path radius 37.5 at its size) and a Pack Beast (Garru, `3999-gamedata.base`, footprint 7) spawned into the player's squad with the debug Spawn; the others follow the leader (follow order) and the leader alone walks through the gate to Squin's centre | 1500 ticks |

Every run: the save copied to a fresh folder (the original is only read), loaded, 300 ticks to settle; then one long request to build the
long-range router's terrain grid (built lazily on first use, about 1.5 s, which would otherwise land in the measurement); then both patch sets in
place for 150 ticks so their own code is compiled (tiered compilation is off, as in the game); then the counters are cleared, the order is given and
the window is measured. Caveats: the probe answers paths synchronously in the tick on the main thread (in the game they run on path threads), so tick
time includes path time; only a 3x3 block of zones is loaded unless streaming; the squad is made with the debug Recruit and Teleport (harness-only,
on the copy; `squad-mixed`'s large members are spawned with the debug Spawn, also on the copy). For the squads the harness also measures,
with its own looks and the telemetry's rule (120 units, 8 s), the largest spread (farthest member from the leader), separations, seconds with a
member away, when the leader arrived and how long after that until every member was back within 120 units (`regroupSeconds`). A garbage collection (the game allocates 35-44 MB per window, with or without the telemetry) lands in about half the windows and
can put a 5-11 ms pause inside one path call; the summary records `gc0`/`gc1`/`gc2`, `gcPauseMs` and `allocatedKB` per run so such a run can be recognised.

## Renaming

The working name is MeitouPathTelemetry. To rename: `ModName` in the `.csproj`, `Telemetry.ModName` in `src/Core/Telemetry.cs`, `"id"`,
`"assemblies"` and `"entry"` in `meitou.json`, the `.mod` file's name, and (optionally) the `MeitouPathTelemetry` namespace. The report folder
follows `Telemetry.ModName`.

## Licence

MIT ([`LICENSE`](LICENSE)). Own code only; it references MeitouClient's assemblies and Harmony at run time and ships none of them.
