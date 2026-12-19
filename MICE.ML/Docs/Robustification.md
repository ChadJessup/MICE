# Step 2: robustification, one policy that plays a route from power-on

Status: built on branch `ZeldaXML` (uncommitted as of 2026-12-19). Builds on step 1 (`GoalConditionedReturn.md`). First run: `runs\zelda-x1-sword`.

## What it is for, in one paragraph

After step 1 the archive knows routes deep into the game, but a game only gets to the frontier because it starts from a
save state close to it. Robustification turns one of those routes into an agent that **plays it from power-on**: no save
states, sticky actions on, so it has to cope with whatever the game throws at it on the way. It is the "backward"
phase of the first Go-Explore paper (Ecoffet et al. 2019), which used the Backward Algorithm of Salimans & Chen
(2018): start games near the end of a demonstration, and move the start back each time the agent can finish from there.
In this project the demonstration is an archive route, a chain of cells with a save state each, so the start points are
those cells.

## The route (the demonstration)

`robustify` takes one archived cell as the **target** and copies its route out of a goal run's archive:

- **Default target:** the cell with the highest `Score` (most game progress behind it). `--target` picks another by cell
  parts, e.g. `--target "Level=1,Triforce=1"`. The deepest matching cell wins.
- **Saved in the new run folder as `route.bin`:** per cell, its key, values, save state, RAM, goal features and archive
  `Steps`. Also `route.json`, readable: each hop, its cell parts and steps. The archive itself isn't needed after that,
  and the goal run is untouched.
- **The finished agent is the policy plus the route's waypoints:** each cell's key and goal features, about 30 KB for a
  100-hop route. No save states. Playing from power-on with waypoints is like a person with a map. A waypoint-free agent
  is step 2b (see below).

## The episode

```
Reset
  start index i = one of:
      uniform in [s, min(s + StartWindow, last)]    the frontier of the backward curriculum   (most games)
      power-on                                       the honest test                          (PowerOnChance, 10%)
  load route[i]'s save state (or power on); goals = route cells after i

Play   (the step 1 return phase, with no explore phase after it)
  goal input = the next route cell and the one after, as in step 1
  reward    = +GoalReward per route cell reached in order (PathWindow ahead counts)
            + the profile's item and progress terms, without rarity scaling (a stable target, so the agent can learn to
              do better than the route on the way)
  ends      = at the target (success), at death, or after SubgoalTimeoutSteps with no new route cell (failure)
```

Curiosity is off (`CuriosityCoefficient` 0): the point is to play the route reliably, not to wander. Entropy is lower
(0.005) for the same reason, and can be tuned.

Starting from a window `[s, s + StartWindow]` rather than exactly at `s` keeps the later hops in practice while the
start moves back (Salimans & Chen's fix for forgetting). `StartWindow` is 3 hops.

## The backward curriculum (s)

- `s` starts at the last hop: the first games start one cell before the target.
- For each start index the run keeps the results of its last 32 games: reached the target or not.
- When games from `s` reach the target in ≥ `MoveBackAt` (50%) of their last 32 tries, `s` moves back one hop. Past
  hop 8 from the end it moves back 2, and past 32 it moves back 4, so long routes don't take forever. If success from
  `s` drops below 20%, `s` moves forward one hop (it went back too fast).
- **Done** when `s` reaches power-on and power-on games reach the target in ≥ 50% of 64 tries. The run keeps training
  after that to push the rate up, until stopped.

Success from a start always means reaching the **target**, not just the next hop. A route the agent can walk one hop at a
time but not end to end (low hearts, lost items) shows up here.

## Starting weights

The robust run starts from the goal run's latest policy (`policy.bin`), not from scratch. The input layout is the
same as step 1's (state features, three goal blocks, the returning flag, which is always 1 here), so the weights load
as they are. The optimizer and its statistics start fresh. *As built:* observation statistics aren't copied; the new run
measures its own with the usual short random play (they only matter for curiosity, which is off), and the curriculum's
counts are cleared after it.

## Measuring it

`status` for a robust run:

1. **`s`**, as hops from the start of the route, and how long the route is ("s = 37 of 84").
2. **Success by start hop**, in buckets: from the last 5 hops, the last 20, the last 50, all of it.
3. **Power-on games:** success rate, mean hops reached, and the furthest hop reached.
4. **Hard hops:** the route cells where most failures happen (timeouts and deaths), with their screens written to
   `hard-hops.png` at each checkpoint. These are the places where the route relied on luck: an enemy that happened to
   move away, a random drop.
5. **Steps from power-on to the target** in successful games, compared with the archive's.

Plus a new **`play`** command that tests an agent without training it:
`MICE.ML play --run <robust run> --games 32`. All games start from power-on with no save states and sticky actions on,
and it prints the success rate and the cells reached for each game. *As built:* filming is the `record` command, which
for a robust run films power-on games walking the route, instead of a `--record` option on `play`.

## Code changes

| File | Change |
|---|---|
| `RouteFile.cs` (new) | Writes and reads `route.bin` / `route.json`; picks a target from an archive by `--target` or by score. |
| `RobustCurriculum.cs` (new) | `s`, results per start index, the move rules, the counts for status; kept in state.json. |
| `NesEnvironment.cs` | A robust mode: start from route[i] or power-on (from the curriculum), walk to the target, end the game at the target or on a failure (no explore phase). Shares `WalkRoute` with step 1. Rarity scaling off in this mode. |
| `ProgressTracker` (`GameProfile.cs`) | No change: robust games get no visit counts, which already means no rarity scaling. |
| `Trainer.cs` | Robust mode: loads `route.bin`, makes the curriculum, adjusts `s` after each update, status and metrics columns, `hard-hops.png`. |
| `TrainingConfig.cs` | `Mode` (`Explore` / `Robustify`), `StartWindow` (3), `MoveBackAt` (0.5), `MoveForwardAt` (0.2), `CurriculumGames` (32), `PowerOnChance` (0.1). The route is always `route.bin` in the run folder. |
| `Program.cs` | `robustify --from <goal run> --run <new run> [--target <parts>]`: copies the route, policy, observation statistics and config (Mode = Robustify, curiosity 0, entropy 0.005), then trains. `play --run <run> --games N`. Status prints the robust section. |
| `Recorder.cs` | Films robust runs: every game walks the route from power-on. |
| `Player.cs` (new) | The `play` command: one game per console from power-on, with the result of each. |
| `Networks.cs` | No change. |

About 500 lines, most in the new files and the environment.

## When to start it, and cost

- **When:** once the goal run has a route worth having, such as the sword plus level 1's Triforce piece, or "deep into
  the overworld". It works on any route, so a short one (the sword, about 3 hops) is a good first test.
- **Running both:** a robust run is a separate process with its own folder. Two runs share the PC's threads and GPU,
  so either pause the goal run or give each half the threads.
- **Cost, roughly:** a 60-hop route at about 150 steps per hop is 9,000 steps per full walk. Moving back one hop needs
  about 32 games from there, averaging half the route. That's about 32 × 4,500 × 60 ≈ 9 million steps, or about 35 million
  frames, around 3 hours at 3,000 fps, more with failures. A 200-hop route is about 10 times that, a day or two.

## Step 2b: without waypoints (optional)

The same backward curriculum with the goal blocks always zero, so the policy has to remember the route instead of
following waypoints. This is the original Backward Algorithm. It is harder (one policy per route), and only worth doing
if "policy alone, no map" matters. It can start from the step 2 policy, with the goal inputs faded to zero over a few
hundred updates.

## Risks and open questions

- **Luck in the route:** archive routes are the shortest any game found, and some hops may have needed a lucky enemy move
  or drop. Robustification finds these (hard hops). If one never gets above about 10%, the fix is to look for another
  route through that part (the goal run's archive may have one) rather than training forever.
- **Hearts:** a route walked from a save state starts each hop with that state's hearts. Walked end to end, damage adds
  up, so a route can be fine hop by hop and still die halfway. Rewarding hearts kept (the existing "Hearts lost"
  penalty is there, small) may need raising.
- **Forgetting:** while `s` moves back, the later hops are only practised through the start window. If success near the
  end drops, a share of games (for example 20%) can start anywhere after `s`.
- **Going beyond the route:** the agent is paid for progress terms on the way, so it may find shortcuts, which is good.
  It never explores past the target: that's step 1's job, in the goal run.
