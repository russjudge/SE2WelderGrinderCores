# SE2WelderGrinderCores

Space Engineers 2 prototype plugin: drone ships that repair, build and grind by themselves. It adds a
**Welder Core**, a **Grinder Core** and a **Welder and Grinding Status Core**: three small 25 cm blocks.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world. The three blocks are in the build menu under **Automation > Controllers** (small grid).
   They need no research.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2WelderGrinderCores.dll"`

### A welder drone

1. Build a small ship with a **ship welder**, a **gyroscope**, **power** (batteries), **thrusters in all six
   directions**, a **connector**, a cargo container and the **Welder Core**. An **antenna** too if you want its
   status on a display elsewhere.
2. Dock it with its connector to your base (a connector there, with conveyors to your cargo and assemblers).
3. Open the terminal, select the Welder Core, and on its **Control** page set the **range** (20-300 m from where it
   is docked).
4. Switch the Welder Core **on**. A new core stays put ("Waiting for orders") and leaves the ship alone.
5. Press **Look for work now**. Where the ship is then becomes its home: the dock it is on, or, undocked, that spot.
   It looks for damaged and unfinished blocks and unbuilt projected blocks within range, takes the parts they need
   from the base, undocks, welds them, and comes back. What the base hasn't got, it asks the base's assemblers to
   make; it goes out only for blocks it has every part for, and waits docked until the rest are there.
6. **Return home and stay** brings it home and keeps it there. Switching the core **off** also calls it home (it
   finishes the trip and docks); switched on again, it carries on with its last order - working, or staying home.

### A grinder drone

1. The same ship with a **ship grinder** and the **Grinder Core** instead.
2. Dock it, open the Grinder Core's **Control** page. Under **Grid to grind** every grid within range of its home
   is listed with its distance and size: pick one. **Mark it on GPS** puts a GPS marker on it, to check it is the
   right one.
3. Switch the core on and press **Start grinding**. Where the ship is then becomes its home (until then a new core
   stays put). It undocks, grinds the grid down from the outside in, comes back to unload when its cargo is 90% full,
   and goes out again until the grid and the pieces that broke off it are gone.

### A status display

Put a **Welder and Grinding Status Core** on the grid with the display (an LCD panel, or a cockpit), select it,
and on its Control page pick the screen. The display then lists every welder and grinder drone: what it is doing,
what is wrong, and which blocks it couldn't get to. Both that grid and each drone need a working **antenna**, and
the drone's antenna has to reach that grid (a drone that is the same ship needs none).

## What it does

- **Orders and home**: a new core waits for its first order and doesn't touch the ship. **Look for work now** (or
  **Start grinding**) sends it out, and where it is at that moment becomes its home - the dock it is on, or the spot -
  unless it is already out at work. **Return home and stay** keeps it home. Switching the core off and on keeps the
  last order and the home: switched on away from home, it flies home first (if it is still in front of its dock, it
  just docks); docked to something else, it waits and says so.
- **Welder Core**: works while switched on and sent out. Repairs damaged blocks and finishes unfinished ones on every grid within
  range except itself and other drones that are out; builds projected blocks (a blueprint projection) too, deepest
  first, so blocks inside are built before the ones around them close them in. Only blocks something already holds
  on to can be built, so a projection grows outward from what is built. A projected block is welded all the way up
  before it moves on, and so is anything else its welder started on there. In creative mode it needs no parts.
- Before each trip it plans a full cargo: the parts for the nearest blocks, as many as its cargo takes. Parts the dock
  lacks, the dock's assemblers are asked to make (once per shortage), and it waits for them while they keep coming -
  one full trip instead of many small ones. If nothing has come from the assemblers for a minute (or it has waited 10
  minutes), it goes out with what it has, and the log says what the assemblers are doing (idle, missing materials, no
  power, switched off...). It goes out only for blocks it has every part for - all of them, not just some. Out of a
  part while out there, it first does the other blocks it has the parts for, then comes back for more. If the dock has none and nothing there makes them, it does the blocks it
  has parts for, then waits at the dock, says what it needs, and takes the parts as soon as they turn up; the log
  lists what its cargo reaches on the dock and what those hold. A block that is only lightly damaged needs no new
  part (the game takes a part only when the build passes the point where that part goes in). Those blocks come
  last: it does them only once no block that takes parts is left, and only then does it go out with empty cargo.
- For each block it works out where to hold still so its welder or grinder reaches it: it sweeps its own hull in
  from outside the grid on each side of the block (and the edges between), and, if something is in the way out
  there, from nearer in (a block inside a hangar is reached from inside it); it takes a side where nothing is in the
  way. Then it finds its way there by trying real moves of its own hull, a few metres at a time, round whatever is in
  between, whatever its shape: out of a hangar, past a tower, over a roof. It works out the whole way before it moves
  or turns at all, so a block it can't get to costs it a moment, not a flight. It turns the way it will face at the
  block where it is, or, if there is no room there, at the first place on the way that has room. It goes in straight
  and slowly, and backs out the same way. It goes by the shape the block really fills (half blocks, slabs and
  windows are thin), so it picks a side where its tool can get onto the block. If its tool still doesn't reach from
  there, it moves closer, a little at a time, while its hull has room; failing that, it tries another side. Something that moves into its way stops it; it waits a moment and
  finds another way. With no room to set off from where it is, it backs out the way it came and looks again. On a planet it allows for its weight: the game holds it up, and it flies with the thrust left over.
- A block it can't get to, or that makes no progress, is put off: it moves on to the other blocks, and once they
  are all done (blocks that need parts too: it fetches the parts first) it goes back to the ones it put off, first
  one first. Blocks it still can't do are put off again. When
  a whole round back through them gets nothing done, it goes home and waits there for the next damaged or unfinished
  block; after that block it tries the ones it put off again. **Look for work now** (and, for a grinder, **Start
  grinding**) tries them all again at once. The blocks put off are listed with why ("something is in the way on
  every side", "no way there", "nothing to attach it to yet", "welding made no progress"...) on its Control page and
  on status displays.
- **Grinder Core**: grinds only the grid you picked and the pieces that break off it. It grinds its way in: it
  touches the target and presses a little into it (slowly; everything else keeps its distance). The target's blocks
  in front of the one it came for are ground on the way (it may grind up to 8 m in from where it first stopped), and
  from each place it grinds whatever of the target its grinder reaches before it moves. Grids attached to that grid or
  close to it when it starts are never touched: before it switches its grinder on it checks nothing else is within
  its grinder's reach, and switches off at once if something else comes in reach.
- Both come home and wait if the ship is damaged, when fuel drops below 15% (they go out again at 25%), and when the
  ship lacks a part to fly or work (the reason is on the Control page).
- Everything is kept with your saves: each drone's settings, its target, its home and what it was doing. A drone
  that was out when the world was saved flies home first after loading, then carries on. A drone the game loads
  late (far from you) picks up its mission when it turns up.

## Keys

None. Everything is on the blocks' Control pages and their On/Off switch.

## Known limits

- Prototype: single player only.
- One core at work per ship: a second Welder or Grinder Core on the same ship waits, and says so.
- It finds its way a few metres at a time with its own hull (with a metre to spare, or a hand's width through gaps,
  slowly), so it gets through openings at least that much bigger than the ship. Near rock it keeps a ship's radius
  away unless there is no other way. Docked or parked ships can get in the way of a block it means to reach: it then
  tries another side.
- Production: the dock's assemblers are asked once per shortage. If they lack the materials, it waits a minute after the
  last part came in, goes out with what it has (if any), and asks again on its next stop.
- Ship welders take parts from the drone's cargo through its conveyors; they don't make parts from ingots (only the
  hand welder does), so a welder drone needs the parts themselves aboard.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it; parts that stop working switch off
  with a line in the log.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\WelderGrinderCores\`
- Missions kept with saves: `%APPDATA%\SpaceEngineers2\WelderGrinderCores\Missions\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
The blocks' models and icons are made in Blender by the scripts in `Art\` (`build_welder_core.py`,
`build_grinder_core.py`, `build_wg_status_core.py`, `make_definitions.py`) and converted with `Art\ModelBuilder`.
