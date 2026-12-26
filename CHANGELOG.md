# Changelog

What changed in Welder and Grinder Cores, newest first: first what a player notices, then the code behind it.

Changes that aren't committed yet are under **Unreleased**. When they are committed, that section is given the commit's
hash, date and message, and a new, empty Unreleased section goes on top.

The version is the one in `SE2WelderGrinderCores.csproj` (`AssemblyVersion`).

## Unreleased (0.1.0)

### Added
- Three blocks, small grid, 25 cm, under Automation > Controllers, no research needed: the **Welder Core**, the
  **Grinder Core** and the **Welder and Grinding Status Core**, with models and icons made in Blender (`Art\`).
- Welder drones: switched on, a ship with a Welder Core repairs damaged and unfinished blocks and builds projected
  blocks within its range (20-300 m from home), loading parts from its dock first and having the dock's assemblers
  make missing ones. Projected blocks are built deepest first. Blocks it can't reach are listed with the reason.
- Grinder drones: the grid to grind is picked on the Grinder Core's Control page from those in range (with a GPS
  marker button); it grinds it down from the outside in, unloads at 90% full, and keeps going until the grid and its
  pieces are gone. It never grinds another grid.
- Status displays: the Welder and Grinding Status Core shows every drone's status on a screen of its grid, relayed
  by antennas.
- Saves keep each drone's settings, target, home and work, and the status cores' setup.

### Fixed (after the ninth test in game)
- A grinder drone stopped with an error ("Object reference not set...") right after grinding a piece that had broken
  off the target down to nothing. The piece was still on its list of grids it may press into until the next scan, and
  the game's physics query fails on a grid that no longer exists. Grids that are gone are now left out of the query.
  (`ShipProbe.Sweep`/`Cast` add a soft grid to the ignore list only while `WorkFinder.Alive`.)

### Seen working (ninth test)
- Grinder: it touches and presses in, sees each block go, and goes from one to the next ("ground down; grinding ...
  from here too"). Jobs fell from 118 to 79 in about 4 minutes. Broken-off pieces are picked up as targets.
- Welder: it waited 4 minutes at the dock while the assemblers made 408 Steel Plate, then went out with 50% cargo,
  short only of a few parts the assembler had stopped making ("Assembler idle").

### Changed (after the eighth test in game)
- A welder drone plans a full cargo and waits for it. Before, it waited a minute for the dock's assemblers and then
  went out with whatever it had, then came back for more, again and again. In the test the dock never had Steel
  Plate, so it carried parts for 4 blocks at a time. Now it waits while parts keep coming from the assemblers. It
  goes out with what it has only once nothing has come for a minute (or after 10 minutes), and logs what the
  assemblers are doing: idle, missing materials, no power, switched off, or output full. The trip plan also counts
  parts already aboard once, and goes on past a block that doesn't fit to smaller ones that do, so the cargo fills.
- A welder that runs out of a part while out first does the other blocks it has the parts for, then goes home. Before,
  it went straight home.
- A grinder may grind its way up to 8 m in from where it first stopped (it was 3 m, as for the welder).

### Fixed (after the eighth test in game)
- A grinder ground a block away and didn't notice. It went on "grinding" the empty spot: it moved closer, tried two
  more sides, and gave up on the block after two minutes. That is the "100% taken apart" it showed the whole time.
  The game removes a block whose build progress reaches 0, but the block's "destroyed" flag only covers damage, and
  that flag was all the drone checked.
- A grinder counted no progress on a wreck's blocks that went in one stroke, or that it ground while its cargo
  filled. Now a block of the target vanishing from its reach, or its cargo filling, counts too. Each block is
  compared with the least it has seen of it there, so one rocking in and out of reach doesn't count.
- A grinder sat 0.6 m short of its stop for 50 s, held up by something the probe didn't see. The probe's box is a
  little smaller than the hull, and the touch test didn't allow for it. Now the touch test does, and a drone that
  gets no nearer for 5 s within 3 m of its stop works from there.
- The log now says where the grinder's ball will be when it plans a way in.

### Code (eighth test)
- `WorkFinder.Gone(CubeBlockComponent?)`: null, `IsDestroyed`, `BuildProgress <= 0` (the game's
  `OnBuildProgressChanged` demolishes it then; `IsDestroyed` is only `_isBlockDestructionTriggered`, set by damage) or
  not alive. It is used by `Progress`, `TakenApart` and `Done` for Grind, and by `DroneShip.ToolReaches`.
- `GrindingNear`: `_seen` holds the least `BuildProgress + HealthIntegrity` seen per block at this spot (cleared in
  `ResetCreep`). Progress is a drop below it, a seen block `Gone`, or `FreeKg()` down more than 0.05 kg.
  `_reachSum`/`_reachBlocks` are gone.
- `MaxGrindCreep = 8`, `FrontShrink()`, `ApproachStall = 5` with `_approachLeft`/`_approachLeftAt` (reset in
  `Enter`).
- `_waitParts` (cleared in `Loading`); `Choose` leaves those out when `needParts`.
- `Loading`: `adds` per block from `aboard` and `want`; it `continue`s instead of `break`ing. It goes out when
  `now - max(_loadedAt, _askedAt) > FactoryStallSeconds (60)` or `now - _phaseStart > MaxLoadWait (600)`.
  `FactoryState()` reads `ItemConverterComponent.Crafting` and `RecipeFailureReasonData.FailureReason`.
- Review (pe-reviewer) before launch found no highs. Fixed from it:
  - The approach stall counts only while the drone is lined up (within 5 degrees) and still (under 0.3 m/s). It runs
    after the in-the-way guard, so a grinder never presses toward anything but its target.
  - The factory wait counts from this stop at the dock at the earliest (`LastSupply()` includes `_phaseStart`).
    Before, a drone back within two minutes of ordering left at once.
  - `ToolReaches` uses `Gone` for the grinder only: a welder's new block starts at nothing built.

### Changed (after the seventh test in game)
- A grinder drone now touches the grid it grinds and presses up to 0.5 m into it, grinding its way in. It used to
  keep a gap, as it does from anything else, and stop where its box first touched. Other grids, rock and the grids
  left alone still keep their gap. It slows to 0.6 m/s within 1.5 m of the target, and starts grinding where it
  touches it.

### Fixed (after the seventh test in game)
- A grinder saw no progress on a wreck's blocks, so it gave up on each one after 14 seconds and moved on. It was
  grinding all along: its cargo filled and blocks disappeared. Progress went by the game's "effective" build
  progress, which is 0 for a block whose health is down at the point where it would break, and many of the
  habitat's blocks were there already. Progress now goes by how much of the block is taken apart and by its health.
  The status shows "N% taken apart".
- "Can't get closer: something is 0.75 m ahead" was logged when it had just moved as far as it may (3 m). It now
  says so. The "no progress" lines also say how far the tool's ball is from the block.

### Code (seventh test)
- `WorkFinder.Progress` for `Grind` is `1 - (BuildProgress + clamp(HealthIntegrity)) / 2`. `GrindingNear` sums the
  same. `TakenApart` = `1 - BuildProgress`, for the status.
- `ShipProbe`: `Sweep`, `Cast`, `ClearOfPhysics`, `SweepTurned` and a 6-argument `Clear` take `soft` grids to look
  through. The 5-argument `Clear` stays for `ISpaceProbe`.
- `WorkPlanner.Plan(..., pushInto)`: when the hull's first contact is a `pushInto` grid,
  `k = start - min(clear + PushInto, hard - Gap)`, where `hard` is the sweep that looks through those grids
  (`PushInto = 0.5`). `DroneShip` passes the grinder's `_targets`.
- `DroneShip.Approach`: for the grinder, the in-the-way guard looks through the targets. It sets `_nearTarget`
  (HoldSpeed within 1.5 m), and `StartWork` when touching within `PushInto + 1.5` m of the pose. `Creep`: the
  targets are soft, and it doesn't creep while the ship is more than `PushInto` behind its hold pose. `BallNote()`
  is added to the log lines.
- Review (pe-reviewer) before launch found no highs. Fixed from it:
  - `GrindingNear` now compares block by block (`_reachBlocks`), only blocks in reach both times. Before, a block
    rocking out of reach while the hull was pressed in looked like progress, and the stall timer never ran out.
  - Starting on touch now holds `PushInto` beyond the touch point, not the planned pose, which could be up to 2 m
    further in.
  - `Enter()` clears `_nearTarget`.

### Fixed (after the sixth test in game)
- A grinder (or welder) drone stopped in a place where its tool couldn't reach the block, then gave up on it. Half
  walls, slabs and windows are thin, and the drone counted every block as a full block each way, so it thought it
  could reach them from up to a metre further out than it can. It now uses the shape the block really fills (the
  game keeps it in 25 cm pieces). A side where the hull can't bring the tool onto the block is passed over for one
  where it can. The log describes, once per kind, each block that doesn't fill its space.
- A drone beside a planet's hillside stopped with "no room to move from where it is", twice in the same spot, though
  it had a metre or more on four sides. Within 30 m of the drone, the terrain is now judged by the game's physics,
  which has the real surface. The rough voxel test it used before counts rock a metre or two short of the surface,
  and is kept only for places further away. When it can't back out the way it came, the log now says why.

### Code (sixth test)
- `WorkSpot.Shape`: the block's boxes (middle, half size) about `Centre`, grid axes, from
  `CubeBlockComponent.GetTransformedOccupiedCellGroups()` (`WorkFinder.ShapeOf`). Over 24 pieces, or unreadable: the
  whole `AABB`. Projected blocks get their box. `WorkPlanner.Along` samples the line in every 5 cm for where it
  leaves the shape and the furthest point within 0.8 x the ball's radius. That replaces `Half + 0.8 R` as the reach,
  and `min(reach, Half / 2)` as the hold. `Support` replaces `Half` for a projected block's room.
  `DroneShip.Reaches` uses `WorkPlanner.DistanceTo`.
- `ShipProbe.Here` (set every tick) and `Near()`: `Clear`, `PathSweep` and `RoomToTurn` skip the voxel test when
  both ends are within 30 m (`PhysicsTrusted`). `RoomToTurn` then asks physics for rock as well (`TouchesRock`).
- `Retrace` logs why it can't: retraces used up, no trail, flown turned another way, or a gap over 6 m.
- Review (pe-reviewer) before launch found no highs. Fixed from it:
  - A side swept clear all the way in started from `k = Half + 0.25`. That could fail the shape-based reach on a
    thin block that the drone could simply fly closer to. It now starts from 0, and the shape decides.
  - A long sweep that starts near the ship now tests voxels only beyond the 30 m ball (`RockFrom`), and no longer
    tests the whole sweep.
  - `ShapeOf` is cached per definition and orientation, because grind rescans run every 4 s over every block of the
    target.

### Changed (after the fifth test in game)
- Blocks that need no new parts (only lightly damaged) now come last for a welder drone. It does them only once no
  block that takes parts is left. It used to fly out with empty cargo for them while other blocks waited for parts.
  It now leaves the dock with empty cargo only when those blocks are all the work left. A block whose parts weigh
  more than its whole cargo takes is left out, and the log says so once per stop at the dock. It never holds up the
  rest.
- A welder or grinder that is in place but has no effect on its block now moves closer. It goes 0.4 m at a time
  along its way in, while its hull has room, up to 3 m. Thin blocks (half blocks, slabs, windows, interior walls,
  sliding doors) fill only part of their cell, so the tool could stop short of them. If it still can't reach the
  block, it tries another side before it puts the block off.
- A grinder drone grinding the target's blocks in front of the one it came for (those keep its hull back) counts
  that as work. It used to give up on the block after 14 seconds ("grinding made no progress") while it was grinding
  its way in. Once a block is ground away, it grinds the next of the target's blocks in reach from where it is,
  instead of backing out and coming in again for each.

### Fixed (after the fifth test in game)
- A drone with no room to set off from where it is ("no room to move from where it is") stopped and waited to be
  flown clear. It now backs out the way it came, turned as it is, to a place it has flown through, and looks again
  from there (up to 12 times per trip). The log says how much room its hull had each way, and what was in the way.
- A drone took a moment's power drop on its core, such as when its connector lets go of the dock, as the core being
  switched off. It then turned back and got stuck beside the dock. The core now has to be off or unpowered for 2.5 s
  before the drone acts on it.
- A drone switched off near its dock now docks from further out of line than before. Lined up (within 1 m and about
  10 degrees), it goes straight in. Up to 3 m to the side, or turned up to 16 degrees, it first backs out along the
  dock's way in to where it turns, lines up, then goes in. Further out than that, it finds a way round as before.
  The log gives the numbers when it isn't lined up.

### Code (fifth test)
- `DroneShip.Choose` splits the welder's open jobs into those that take parts and `PartsFree` ones
  (`Repair`, `Missing.Count == 0`). The old body is now `ChooseAmong`. With `needParts`, it returns null while a
  parts job is choosable without parts, so the drone fetches parts instead. `NextHere` skips parts-free neighbours
  while parts work is left.
- `Work()`: `Creep()` moves the hold pose along `-at.Dir` when the block isn't in `AreaBlocks` (`ToolReaches`) and
  nothing has changed for 1.5 s. Room is `ShipProbe.Clear` less the 8% the probe box is shrunk by, and a 5 cm margin.
  The stall timer counts from the last creep. A stall with the block still out of reach and not refused by the game
  re-plans another side (`_ways`, `_wayFails`). For the grinder, `GrindingNear()` (the sum of target blocks'
  `EffectiveBuildProgress` in reach going down, every 0.5 s) counts as progress.
- The way back: `Mark()` keeps the position and attitude every 2.5 m (at most 80) while undocking, travelling,
  approaching, working or returning. On `Trip.BoxedIn`, `Retrace()` pops points turned the same way
  (cos > 0.995), and `Retracing()` flies back with `FlyLine`. The trail clears at a turn, on leaving home and at
  home. While backing out, `Unwind()` drops
  the places on the way in that it has backed past. A step back longer than 6 m (`MaxRetraceLeg`) means a gap, so it
  doesn't take it. `Enter()` clears `_backTo`, so a retrace never outlives its trip.
- `Loading`: `_cannotCarry` holds the blocks whose parts weigh more than 90% of `WorkGear.CapacityKg()` (new). The
  welder's `Choose` leaves them out. They are cleared in creative mode.
- `SlowCheck`: `_coreDownSince` debounces `CoreProblem` (`CoreDownSeconds = 2.5`).
- `InDockLane(out lined)`: the lane is along -1.._backOff+3 m, side < 3 m (`CorridorWidth`), nose and up
  cos > 0.96. `lined` (side < 1 m, cos > 0.985) docks at step 1, otherwise step 0. It logs the numbers within
  `_backOff + 10` m of the dock.
- Review (pe-reviewer) before launch found no highs. Fixed from it:
  - The trail had gaps, so a retrace could fly a straight line it never flew.
  - `_backTo` could outlive its trip.
  - Uncarriable blocks starved the parts-free ones.
  - The creep state carried over to a block handed over by `NextHere` (`ResetCreep`).
  - `ToolReaches` ran every tick while stalled; it now runs at most every 1.5 s.
  - `GrindingNear` counted blocks leaving reach as progress; it now uses only the sum, reset after a creep.

### Changed (after the fourth test in game)
- A new Welder or Grinder Core waits for its first order ("Waiting for orders") and leaves the ship alone. It used to
  undock and set off as soon as the core was placed. **Look for work now** (or **Start grinding**) sends it out, and
  where the ship is at that moment becomes its home: the dock it is on, or the spot. That applies whenever it isn't
  already out at work.
- Switching a core off and on keeps its last order and its home. Switched on again, it carries on working, or stays
  home if it was told to. It used to forget "Return home and stay", and to take where it was switched on as home. If
  it is switched on away from home, it flies home first. Docked to another grid, it waits and says so.
- A welder drone goes out only for blocks it has every part for. It used to count a block as doable with just one of
  each part aboard, then stall halfway through it. Parts already put into a block count. At the dock it waits while
  parts are still coming aboard. With none on the dock, it stays docked and takes them as soon as they turn up.
  Lightly damaged blocks need no new part in the game, so it still goes out for those with empty cargo. The log now
  says how many such blocks there are.

### Fixed (after the fourth test in game)
- A drone switched off just after it undocked stopped beside its dock with "it can't move from where it is". If it is
  still in line with its dock and turned the same way, it now goes straight back in.
- "Return home and stay" pressed while a welder was loading at the dock could still send it out. It now stays.
- A drone crashed ("stopped after an error: Object reference not set...") when a cargo block of its ship was removed.
  Its cargo is now read safely until the next check of its blocks.
- Saving no longer logs "Couldn't save drone N" for a drone whose grid was just removed.

### Code (fourth test)
- `ServerDrones`: `Drone.HeldHome` defaults to true, and switching the core off no longer clears it. While held with no
  home (`Resume == null`), the drone isn't launched. `SendOut` handles the LookAgain and StartGrinding commands: it
  calls `DroneShip.HomeHere` when the drone isn't flying, and clears the kept home when the drone isn't running and
  isn't stopped. When a ship ends, its home is kept in `Drone.Resume` (a `DroneSave` with `Kept = true`, filled by
  `SaveInto`). `Resume` is cleared only on a successful launch. `SaveLocked` skips dead grids, writes `Version = 2`,
  and saves the kept home of a drone that isn't running. A save older than version 2 loads as held home, except for a
  grinder that was grinding.
- `DroneShip`:
  - New `AwayFromHome` check in `AtHome`, and `HomeHere`.
  - `Return` checks `InDockLane` on its first tick and then docks from step 1.
  - `Loading` goes Home when held.
  - `Supplied` uses `Short()`, which needs full amounts aboard.
  - The weld stall checks `MissingNow` (repairs are re-read).
  - `Loading` waits `LoadSettleSeconds` after parts came aboard, and logs when it leaves with a partial load.
- `WorkFinder.RepairOf`: totals the parts per item, less `CubeBlockComponent.CountPrepaidItem`.
- `WorkGear`: the cargo reads and transfers tolerate a hold whose block was removed since the last `Read`.
- `DroneSave`: new `Version`, and `Kept` (not saved).
- Control page texts explain the home and the orders.
- Review (no high or medium findings, 4 lows). Fixed:
  - `AwayFromHome` counts docking at the home dock's place as home, even when the dock was found again as another
    entity of that ship.
  - A block whose parts don't fit in the cargo is skipped when planning the load. If nothing else is left, the drone
    says "its cargo is too small" instead of going out and coming straight back.
  - `Drone.Resume` is kept while a drone runs. If the home can't be read when it ends, the one it started with is
    still there.

  Left as asked: pressing "Look for work now" while the core is off makes where the ship is when it is switched on its
  new home.

### Fixed (after the first test in game)
- A welder drone working on the station it docks at got stuck beside it ("no clear way through, looking again ... boxed
  in where it is") and gave up on block after block. The flight planner it shared with Mining Scout treats a whole
  station as one ball to fly round, so beside or inside a station every way out looked blocked. Drones now find their
  way with their own hull, a few metres at a time, round things of any shape. Before setting off they turn the way they
  will face at the block, where there is room to turn, and they wait and find another way if something moves into
  their path.
- A block it can't get to is no longer tried again after 5 minutes. It is put off: the drone moves on to the other
  blocks and goes back to the put-off ones, first one first, once everything else is done. When a whole round of them
  gets nothing done, it goes home and waits for new work, then tries them again after that. When it finds no way to
  one side of a block it tries other sides (up to three) before putting the block off. A drone that can't move at all
  where it is stops and says so; that is not blamed on the block.
- Start grinding now also retries the blocks a grinder put off.

### Fixed (after the third test in game)
- A welder drone left projected blocks barely built: it counted a projected block as done the moment the welder
  placed it, and moved on. It now stays and welds the placed block up. Then it finishes any other block its welder
  started while it was there (a ship welder works on everything it touches, so the projected blocks beside the one it
  came for get placed too), before it moves on.
- In creative mode it still loaded parts and only took on blocks it had the parts for (75 of 250 in the test). The
  game's welders use no parts in creative, and now the drone doesn't need them either.

### Code (third test)
- `Game\DroneShip.cs`: `Work` asks `NextHere` when a block is done: the block a projected one became
  (`WorkFinder.Placed`), else the next unfinished block in the welder's reach (`WorkGear.InReach`) it may and can do.
  The job is swapped there and then, without moving. `Creative` (read every 5 s, logged when it changes) makes
  `Supplied` true, skips loading and the out-of-parts check.
- `Game\WorkFinder.cs`: `RepairOf` (shared with `Repairs`), `Placed` (the block at the projected one's place, on
  the projection's grid or a grid touching that place, same definition), `CreativeWorld`
  (`GameModeSessionComponent.CreativeGlobal`, the setting the game's welders check; logged once if it can't be read).
- From the review: a placed block counts as done once, when placed (`_counted`, reset with each new job); a block in
  reach that it gave up on before isn't taken on again until its round comes.

### Fixed (after the second test in game)
- A welder drone went out with an empty cargo and only tried the few blocks that need no parts: it looked as if it
  couldn't find the rest, and it went back and forth between two of those. Its search for parts on the dock went the
  way conveyors push, not the way the game pulls; it now pulls as the game does, so (with parts on the dock) it welds
  every other block, fetching parts for them, before going back to the ones it put off. When it is short, the log says what its cargo reaches on
  the dock and how much those hold, and, when nothing there makes the parts, which production blocks it found.
- On a planet it crawled along, under 1 m/s for minutes: its flight didn't allow for its weight (the game holds a
  ship up by itself and leaves only the rest of its thrust for moving). It now counts what is left over, as AI
  Control does, and a metre or so off its line on open legs no longer slows it to a crawl.
- It turned towards a block, found no way there, turned towards another side, found none... It now works out the
  whole way, turn included, before it moves or turns at all.
- Blocks inside a hangar or under a roof were "in the way on every side": it only looked from outside the whole
  grid. It now also looks from nearer in.
- A drone from the save whose grid the game loaded late (2 minutes in) lost its mission after 60 s. Its grid is now
  looked at first, and the mission waits until it turns up.

### Code
- `Game\ShipControl.cs`: `TryRead` takes the weight (`GravityEffectData.GravitySum` x mass) off the thrust against
  gravity and adds it with gravity, and fills `ShipState.Gravity`. `FlightController.FlyLine` takes a slack (0.8 m on
  open legs) and slows gradually between it and twice it; `PushAccel` and `FlightCommand.Want` for the log. The
  switch-on line logs gravity and the acceleration left each way; the status line logs metres off the line and the
  speed asked for.
- `Game\Trip.cs` rewritten: plans first (as it is to a place with room to turn, then turned from there; or turned
  from here), then turns and flies. Failing never moves the ship. Search cap 900 ms a trip.
- `Game\WorkPlanner.cs`: `Starts` tries the straight way in from the grid's edge, then 30, 18, 10 m and as near as
  the tool allows.
- `Game\WorkGear.cs`: `Load` uses `IterateReachableInventories(hold, item, followEdgeDirection: false,
  mustContainTheItem: true)`; `DockStock` for the log. `Game\DroneShip.cs`: logs the dock's stock and, from
  `Produce`, why nothing is being made, once per stop.
- `Game\ServerDrones.cs`: `Visit` (one grid) split from `Find`; saved drones' grids are visited first, every 2 s;
  missions are no longer dropped after 60 s.
- `README.md`: ship welders don't make parts from ingots (they have an item requester, no converter).
- From the review: a drone with a full cargo but none of the parts it needs no longer leaves and comes straight back
  (it says to empty it); a trip clears its lane while it plans, turns or holds; `FlightController.Brake` ignores an
  axis with no thrust left (in gravity) instead of not braking at all; missions not picked up yet are looked for every
  30 s after the first minute and are written into the next save.

### Code (earlier)
- `LocalPath.cs` (new): `PathSearch`, a lazy weighted A* over a lattice along the ship's axes, with every step tried
  as a sweep of the ship's box (a metre of room, a hand's width, or the bare hull for the first and last few metres),
  then straightened. It first looks round the destination from its end, so a shut-in destination fails at once.
- `Game\Trip.cs` (new): turns first (here, or at the first place on the way with room), searches a slice per tick,
  flies the legs with `FlightController.FlyLine` at a fixed attitude, looks ahead every 0.2 s and finds another way
  when something is in the way.
- `Game\ShipProbe.cs`: `PathSweep` (boxes with a metre and with 15 cm of room, and the bare hull; rock tested on its
  own with a cube sized to match, since rock has physics only near ships), `RoomToTurn` (a ball the ship's radius,
  allocated once with the other colliders, plus rock), `Cast` shared with `SweepTurned`; sweep errors count as blocked.
- Caps: a search stops after 12 looks per place allowed, a trip after 600 ms of searching in all; a trip that is
  getting somewhere starts its count of hold-ups again. Turning first is never skipped by a straight shot; with no
  room to turn on the way, it turns at the end if there is room there.
- A new round of put-off blocks starts only when no other block could be done even with parts.
- `Game\DroneShip.cs`: travel to blocks and home through `Trip` instead of `Navigator`; the put-off list (`_skipped`,
  `Pick`, rounds) replaces the 5 minute retry; `NoWay` tries the block's other sides; places with no way are
  remembered for the trip.
- `Game\DronePanels.cs`, `StatusDisplay.cs`, `README.md`: "put off" wording.
- `Game\CoreBlocks.cs`: the three blocks added to the world's definitions at runtime (Content\).
- `Game\ServerDrones.cs`, `Game\DroneShip.cs`: the cores found on the grids, and one drone per switched-on core.
- `Game\WorkGear.cs`, `Game\WorkFinder.cs`, `Game\WorkPlanner.cs`: tools, cargo and dock; the work; where to hold
  still for each block (hull sweeps from each side).
- `Game\ShipProbe.cs`: sweeps with the hull turned, and a sphere overlap test for the grinder's safety check.
- `Game\ControlPage.cs`, `Game\DronePanels.cs`, `Game\StatusPanel.cs`, `Game\StatusCores.cs`: the Control page
  panels and the status displays.
- `FlightController.cs`, `Navigator.cs`, `RoutePlanner.cs`, `Traffic.cs`, `Game\ShipControl.cs`, `Game\Asteroids.cs`:
  flight and collision avoidance, from SE2MiningScout.
