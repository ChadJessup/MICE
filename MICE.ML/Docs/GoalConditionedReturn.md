# Step 1: the agent walks to its own goals (policy-based Go-Explore)

Status: built on branch `ZeldaXML` (uncommitted); the first run is `runs\zelda-x1`, started 2026-12-19.

## What changes, in one paragraph

Today a game that starts from an archived cell **loads that cell's save state**. The agent appears at the frontier and
never has to know how it got there, so the policy learns only local skills: fight, dodge, walk to the next screen.
In step 1 the archive still chooses where to go, but the agent must **walk there itself**. It follows a chain of small
goals, which are the cells along the route the archive already knows. When it arrives, it explores from there as it does
now. The goals come from the agent's own history, not from anything hand-written. Over time the policy learns how the
world is connected: which exits lead where, where the sword cave is, how to get into level 1.

This is the "policy-based" Go-Explore of Ecoffet et al. 2021 (*First return, then explore*, Nature), adapted to this trainer.

## The episode

```
Reset
  target T  = archive.Choose()              (same frontier weights as now)
  start     = one of:
      a) T's own save state                 -> explore only (today's behaviour)       ExploreOnlyChance
      b) save state of T's ancestor d hops back -> return d hops, then explore        (the rest)
      c) power-on                           -> return the whole route, then explore   PowerOnReturnChance
  path      = cells from start to T, following Parent links

Return phase   (goal input = next cell on the path, and the one after it)
  each step: read the current cell
    if it is one of the next PathWindow cells on the path -> +GoalReward per hop advanced, move the goal on
    if the path is finished                               -> switch to Explore (+GoalReward bonus)
    if SubgoalTimeoutSteps pass with no advance           -> return failed: switch to Explore where it stands
  curiosity reward and progress terms are switched off (so it doesn't wander off for rupees)

Explore phase  (goal input = "explore" flag, goal features zero)
  exactly what happens now: curiosity + progress terms, new cells archived, ArchiveEpisodeSteps budget
  death ends the game (endWhen), as now
```

A failed return still explores from wherever the agent ended up. That still finds new cells, and the failure is counted.

### The start-distance curriculum (d)
Routes to deep cells are hundreds of hops long. At first the policy can't walk them, so most returns start from an
ancestor `d` hops before the target:

- `d` starts at 1.
- A running success rate is kept for returns of the current `d`. Above `CurriculumRaise` (0.7) `d` goes up by one (or ×1.25 once
  past 8). Below `CurriculumLower` (0.4) it goes down. This is the "backward" idea from the first Go-Explore paper, used
  for training rather than as a separate phase.
- `PowerOnReturnChance` (0.1) of games still try the full route from power-on. Those are the honest test of the policy.
- Power-on routes start in the menus and name screen. The first goal is the first cell (mode 5 on the start screen), so
  getting through the menus is learned as the first small goal.

## What the goal looks like to the network

The goal enters as extra state features, appended to the ones the profile already defines:

```
[ state features (29) | goal slots: now (GoalSlots) | next cell (GoalSlots) | cell after it (GoalSlots) | returning flag (1) ]
```

Each goal block has a fixed width, `GoalSlots` (32), whatever the profile needs today. The goal features are their
own list in the profile, `goalFeatures`, each with a numbered `slot`; unused slots stay zero, so later goal features can
be added without changing the network's size (see "Surviving a change to the cell definition"). For a route cell they
are read from the RAM saved with the cell; for "now" from the current RAM, so here and there are encoded identically.
For Zelda there are 24 (slots 0–23), one per cell part: Level, Room column, Room row, Inside cave, Sword, Heart
containers, Triforce, Has keys and the items. They leave out hearts filled, rupees, bombs, the key count and the
selected item, which are not part of where you are.

*As built:* the design first had the goal features as flagged state features. That would have changed zelda-4's
network input (Inside cave was not a state feature) and broken its checkpoint, so they became a separate list with
their own "now" block. Non-goal runs see exactly what they saw before. `PolicyNetwork` needs no code change: it already
takes any number of features (29 + 3 × 32 + 1 = 126 for Zelda).

## Code changes

| File | Change |
|---|---|
| `GameProfile.cs` | `GoalFeatures` list and `RamValue.Slot` (fixed once given); `GoalSlotsUsed`, `ReadGoalFeatures(ram, span)` writing each feature to its slot; `CellDefinition.Fingerprint()`. Load checks that slots are unique; the trainer checks they fit in `GoalSlots`. |
| `Games/zelda.json` | New `goalFeatures` list, slots 0–23. |
| `ReturnCurriculum.cs` (new) | The shared `d`, its judging window, and the run's return counts (kept in the checkpoint's state.json). |
| `CellArchive.cs` | `ArchiveCell.Parent` (key of the cell the game was in just before, on the route that set `Steps`); `ArchiveCell.Ram` (the 2 KB of RAM at the saved moment, replaced together with `State`); `Route(target)`; per-cell `ReturnAttempts` / `ReturnSuccesses`. Goal features are read from `Ram` when needed, not stored, so they always follow the current profile. `Report` takes the previous cell and replaces `Parent`, `State` and `Ram` together when it finds a shorter route. `Rekey(CellDefinition)` (below). archive.bin goes to format 2, which also records a fingerprint of the cell definition it was built with. |
| `NesEnvironment.cs` | Track the previous cell (the last cell the game was in, not only first visits). Phase, path, path index and subgoal timer. The start choice a/b/c in `Reset`. Return rewards in `Step` (in place of progress terms while returning). `Returning` flag and goal features for the trainer. Return counters. |
| `Trainer.cs` | Feature count + goal features in `CopyObservations`. A per-step `returning[]` array: curiosity reward × 0 on returning steps in `Learn` (the goal reward travels in the progress stream, which already ends with the game). The curriculum `d` (shared, adjusted after each update). Return metrics in status and metrics.csv. |
| `TrainingConfig.cs` | `GoalConditioned` (`train --goals`), `GoalSlots` (32, fixed for the life of a run), `ExploreOnlyChance` (0.3), `PowerOnReturnChance` (0.1), `GoalReward` (1.0), `PathWindow` (3), `SubgoalTimeoutSteps` (300), `CurriculumRaise` / `CurriculumLower` / `CurriculumWindow` (64). |
| `TrainingStatus.cs`, `Program.cs` | `status` prints return attempts, success rate, success by distance, current `d`, and full returns from power-on. New `rekey --run <folder>` command (below). `train` refuses to resume when the archive's cell fingerprint doesn't match the profile, and says to run `rekey`. |
| `Networks.cs` | No change. |

Parents never form a loop: a cell's parent was reached earlier on the same route, so it always has fewer `Steps`, and
`Steps` only ever goes down.

## Hindsight relabelling: left out, and why
In the previous answer I listed hindsight relabelling (HER) as a key ingredient. It needs an off-policy learner. PPO here
is on-policy, and relabelling the goal after the fact would make the stored action probabilities wrong. Step 1 does
without it. The goals are one room apart, so the reward is already frequent. If returns turn out to fail often, the
better fit for this trainer is **self-imitation learning** (also used in the 2021 paper): also train the policy on the
archive's own successful routes. That would be step 1b.

## What to measure

Per update, in metrics.csv and `status`:

1. **Return success by distance:** 1–5, 6–20, 21–50, 51+ hops. The main number.
2. **Curriculum `d`:** should keep rising. If it stalls, it shows the distance where the policy stops knowing the world.
3. **Full returns from power-on:** success rate and the deepest cell reached. That is "it can walk to level 1 on its own".
4. **Steps per hop compared with the archive's route:** whether the agent finds routes as short as or shorter than the archive's.
5. **Archive growth compared with zelda-4 at the same total steps:** returns cost play time, so growth will start slower.
   It should catch up once returns are cheap, because exploring from an earned position is better practice.

Plus a recording (`record`) of a power-on return, to watch whether it looks like purposeful play.

**Success for step 1:** after about the same number of steps as zelda-4 has now, ≥80% success at 1–5 hops, `d` ≥ 20, and
at least some full power-on returns to the frontier of the overworld. If 1–5 hops never gets past about 50%, the goal input
or the reward is wrong, and that should be fixed before anything else.

## Depends on the cell definition
The goals are archive cells, and the goal features are read from the cell's moment, so step 1 is built on whatever the
`cell` section of `zelda.json` says when work starts.

**Caves (added by the zelda-4 work, uncommitted as of 2026-12-19):** inside a cave (sword cave, shops) `$0012` is 0x0B
(11). Cells, item terms and place visits now also count in mode 11, and the last cell part is "Inside cave" (`$0012` mask
0x08). For step 1 this means:

- **A goal feature** "Inside cave" (`$0012`, mask 0x08), in its own slot (3). It is a
  cell part but not a state feature, so without it "the room" and "the cave under the room" would be the same goal to the
  network, and it couldn't see which one it is in.
- **Entering a cave is a goal of its own**, one hop from the room outside. Getting the sword becomes a three-goal chain:
  start room, then inside the cave, then inside the cave owning the sword.
- **Every "normal play" check in this design means mode 5 or 11:** the goal check, the returning flag and the timeout.

Before building:

- Check the final `cell.parts`, and give each one a goal feature in a free slot. Every cell part that describes where
  Link is or what he owns should have a goal feature, or two different goals would look the same to the network.
- Finer cells (for example, position within a room) mean shorter hops between goals. That probably needs a shorter
  `SubgoalTimeoutSteps` and a larger `PathWindow`, since small cells are easy to skip past.

## Surviving a change to the cell definition

Without safeguards, a new kind of cell part after step 1 is built would force a new run. The cell keys change, so the
archive and its parent links no longer match anything, and new goal features change the network's input size, so the
checkpoint can't be loaded. Three additions keep a run going through such a change.

### 1. Each cell keeps its RAM
`ArchiveCell.Ram` holds the 2 KB of RAM from the saved moment. That's about 10 MB for 5,000 cells, next to about 425 MB of save
states. Any cell definition can then be recomputed from the archive itself, without replaying games.

### 2. A fixed-size goal input
Goal features go into numbered slots (`slot` in the profile's `goalFeatures`) inside a fixed `GoalSlots`-wide block, and unused slots are
zero. Rules that keep checkpoints loadable:

- A slot number is never reused or moved. A new goal feature takes the next free slot.
- A goal feature that is removed leaves its slot empty (always zero), not taken by another feature.
- Running out of slots is the one change that still needs a new run. 32 slots against 24 used today leaves room, and it
  can be raised for a new run.

The network has to learn what a new slot means. Until then that slot is just noise, so expect a dip in return success,
not a reset.

### 3. The `rekey` command
`MICE.ML.exe rekey --run <folder>` (with the run stopped):

1. Loads the archive and the profile's **current** cell definition.
2. Recomputes each cell's key from its stored `Ram`. A cell whose RAM no longer meets the definition's `when` conditions is
   dropped. Its children are re-parented to its own parent, so routes stay connected.
3. **Merges:** when several old cells get the same new key, the one with the fewest `Steps` keeps its state, RAM and parent.
   Visit and choice counts are added together.
4. **Splits:** a finer definition can't invent cells that were never saved. Each old cell becomes one new cell, and the finer
   cells in between are found as play goes on, through the normal `Report`.
5. Remaps every `Parent` to the new keys, drops self-links (a parent that merged into its child), and checks that no loops
   remain (`Steps` still strictly falls along every route).
6. Writes the new archive.bin with the new fingerprint, keeps the old one as `archive.before-rekey.bin`, and prints:
   cells before and after, merged, dropped, routes re-parented, and the deepest route length.

Visit counts (`visits.bin`) follow the progress terms, not the cells, so they are untouched. Checkpoints of the networks are
untouched too; only new goal slots change what they see.

## Risks and open questions

- **Run restart:** the network inputs and archive format change, so this is a new run (e.g. `runs\zelda-x1`).
  zelda-4's archive has no parent links or RAM, so it can't be reused for returns or rekeyed. It could seed explore-only
  starts, but a clean run is easier to compare. Later cell changes don't need a restart (see above).
- **Rooms per cell:** Zelda cells change on location and owned items, so some goals are "pick up the item here". That is a
  feature, but such goals can be harder than a room hop. The by-distance numbers will mix both kinds.
- **The timeout (300 steps = 20 s):** too short fails long dungeon rooms; too long wastes time on lost returns. Watch
  the success rate at 1–5 hops, and the share of failures that are timeouts versus deaths.
- **Mode transitions:** a cell only counts in play (`$0012` = 5 outside, 11 in a cave; not paused). Scrolling is already
  handled by the cell's `when` rule.
- **Sticky actions** (0.25) make routes noisier. They stay on: a policy that only works without them hasn't learned the world.

## Added after the first run: per-hop time limits, position targets and the tile map

These came from what zelda-x1 and the first robustification runs showed (2026-12-19): walks succeeded only about 12% of
the time, and a route's last hop (a cave the archive found after 2,362 steps of wandering) was never reached in 300 steps.

**Per-hop time limits.** Each route cell's limit is `HopTimeoutFactor` (2) times the archive's own steps for that hop,
clamped between `SubgoalTimeoutSteps` (300) and `MaxSubgoalTimeoutSteps` (3,000). A cost seen in zelda-x1: failed walks
now run longer, and the share of steps spent walking rose from 19% to 42%.

**Position targets (entry spots).** Cells only say *which* room, not *where* in it, so a walk had nothing to aim at
inside a room. Now:

- Each archived cell keeps `EntryRam`: the RAM of the last step the game spent in a cell before first reaching this one,
  i.e. where Link stood (the doorway, the cave mouth, the room edge, the item). Archive format 3; route files format 2.
- Goal features can be marked `"entry": true`. For a goal cell they are read from its entry RAM, for the "now" block from
  the current RAM. Zelda's are Link's x (`$0070`) and y (`$0084`), checked by walking Link right and down, in the spare
  slots 24 and 25, so the network's size didn't change.
- Walks are paid for getting closer to the next cell's entry spot by potential-based shaping (Ng et al. 1999), which
  can't change which walk is best: the potential is `-EntryShaping × distance` while in the cell the next one is reached
  from, and its worst value anywhere else, so wandering off costs and coming back pays. `EntryShaping` is 0.5 in new
  goal runs (`train --goals`), 0 (off) in older ones.

**The tile map (unlabelled).** `train --tiles` gives the network the 32 × 30 background tile numbers of each frame,
recorded by the emulator's PPU as it draws (the tile under the centre of each 8 × 8 square), so scrolling, mirroring and
every mapper are handled. Each tile number gets a learned 16-number vector (no labels: the network learns what each kind
of tile is for), then two small convolutions. It's the "seeing things as things" input: a cave mouth is the same tile
numbers wherever it is. Hidden entrances (bombable walls) look like ordinary tiles, as they do to a person.

**Tile palettes.** NES games draw the same tile in different background palettes to mean different things. The PPU
now also records each square's palette (0-3, the attribute bits it draws that square with), and new `--tiles` runs
(`tilePalettes` in config.json) give the network tile number + 256 × palette: 1,024 kinds of square instead of 256.
In zelda-x3's 113 archived rooms, 55 of the 106 tile numbers on screen appear in more than one palette (163 kinds in
all), so plain tile numbers merged about half of them. Runs made before this (zelda-x6, x7) keep plain tile numbers,
so their checkpoints still load.

**Sprites (unlabelled).** Enemies, people, items and the player are sprites, which the tile map leaves out; before
this the network saw them only as blurry shapes in the 84 × 84 grey screens (the world model's dreams lose them within
a few frames). `train --sprites` gives the network the frame's 64 sprites as the PPU's OAM holds them when the frame
has been drawn (line 240, before the game's NMI copies in the next frame's): for each, whether it's shown (sprites on
and y on screen), its kind (tile number + 256 × palette, learned like the tile map's squares), x, y and its two flips
(which way it faces). Each sprite goes through the same small layers and the network takes the largest of each output
over the shown sprites, so the set's order doesn't matter (games rotate OAM to share flicker). The world model doesn't
read the tile map or the sprites: it keeps only the leading state and goal features.

Checked on 8 of zelda-x3's archived rooms by drawing a box at each sprite read this way: the boxes sit on the
octoroks, moblins, tektites, Link, the minimap's dot and the B/A items. Like background tiles, a sprite's tile number
shows other graphics where the game loads other sprite graphics (Zelda: overworld and dungeon enemies).

## The morning of 2026-12-19: what moved walk success, and what didn't

Walks were stuck at about 27% in every run, so a run of one-change experiments against zelda-x2 (goals, position
targets, world model) looked for the reason. Each was compared at equal updates.

| Change | Run | Result |
|---|---|---|
| Lower entropy bonus (0.003) | zelda-x4 | Lost: entropy didn't drop, walks 24%. |
| More walk practice (10% explore-only games, 600-step explore after a walk) + self-imitation | zelda-x5 | Lost: walks 16%. |
| Tile map | zelda-x6 | Small gain: about 30% against 26% at the same age, fewer deaths. |
| **Self-imitation** (`--self-imitation`) | zelda-x3 | **Won:** 34-42% of walks, deaths a third as often, the most walks from power-on; explores about half as fast. First run to reach d = 2 (later back to 1). |
| Self-imitation + tile map | zelda-x7 | Lost: 14-21%. The two interfere while the tile network is untrained. |
| Self-imitation at 0.3 weight | zelda-x8 | Middling: 31%. |
| **Self-imitation added to zelda-x2** (from update 1,759) | zelda-x2 | **Won:** 28% -> 35% of walks, exploring still going (96 -> 100 cells in the first hour). |

**Measuring how walks fail.** `status` now splits failed walks into Died, NeverLeft (still in the cell the next goal
is reached from), WrongCell and BetweenCells (with the cell condition values then). This showed:

- **Deaths were the largest failure (30-57%),** and a third of the archive's start states had Link on his last heart
  (27 of 77 in zelda-x2). Fix: **healthier start states.** The cell definition takes a `prefer` list (Zelda: hearts
  filled, the current heart full); when a game reaches an archived cell with a higher preference in at most twice the
  steps, its state replaces the start state (the route, steps and entry spot stay). Self-imitation runs die far less
  either way.
- **Walks timing out between cells were nearly all in game mode 7, the screen scroll.** Fix: the walk timer counts only
  steps spent in a cell. This removed those failures but didn't raise success (those walks were mostly going the wrong
  way or died later); it stays, since it scores walks more correctly.
- **Walk safety** (walks pay for damage and lose 1 for dying, `WalkSafety`) didn't reduce deaths in zelda-x2 (30% -> 39%
  of failures) and is off by default.

**Robustness.** A run crashed when Windows refused to replace `status.json` while another program read it; file and
folder replacements now retry for about 2 seconds, and a status, picture or metrics write that still fails is a warning,
not a stop.

**Memory.** Defaults are now 600,000 world-model replay steps (about 4.5 GB, was 2,000,000) and 30,000 self-imitation
steps with walks of at most 1,000 steps kept (was 50,000 and 1,500).
