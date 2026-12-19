# Step 3: a world model, so the agent can predict and imagine

Status: stage 3a built on branch `ZeldaXML` (uncommitted as of 2026-12-19); 3b and 3c are plans. Builds on steps 1 and 2 (`GoalConditionedReturn.md`, `Robustification.md`, branch
`ZeldaXML`).

## What it is for, in one paragraph

Today the agent reacts: it sees four screens and some RAM values and picks buttons, and curiosity comes from a network
that only knows whether a screen *looks* new (random network distillation). A **world model** learns how Zelda works:
given where Link is and a button press, what happens next. That gives three things, in order of difficulty: a measure of
**surprise** that is about the game's rules rather than its pictures (a better curiosity signal); the ability to
**imagine** play, so the policy can train on imagined steps that cost GPU time instead of emulator time; and later, goals
that are imagined states instead of the hand-written cells (step 4, Director). The model is the recurrent state-space
model (RSSM) of the Dreamer line (Hafner et al. 2019–2023), the version DreamerV3 used to collect diamonds in Minecraft.

## The stages, each one useful on its own

| Stage | What it adds | What changes for the agent | How we know it works |
|---|---|---|---|
| **3a. Learn the model** | The RSSM trains beside PPO on everything the games play | Nothing yet: the agent still learns exactly as now | Dream videos that look right; rooms and hearts predicted correctly 15+ steps ahead |
| **3b. Surprise as curiosity** | Curiosity from the model's own uncertainty (Plan2Explore) replaces random network distillation | What counts as interesting: new *behaviour* of the game, not new pictures | A run with it finds cells at least as fast as zelda-x1 at the same steps |
| **3c. Imagined practice for goals** | The goal-reaching policy (step 1's walks) also trains in imagination (LEXA) | Walks between cells learned from imagined steps too | Return success at 1–5 hops rises faster than in zelda-x1 per emulator step |

3a is the big build and changes nothing about behaviour, so it can run alongside a normal run and be judged on its own.
3b and 3c are each a switch on top of it, tested as separate runs against the current ones.

## The model (stage 3a)

The standard DreamerV3 shape, sized for this game and this GPU:

```
encoder      screen (84×84, the newest frame) ─CNN─▶ embedding e_t (1,024)
             RAM state features (29) ──────MLP─┘

recurrent    h_t = GRU(h_{t-1}, z_{t-1}, action_{t-1})             deterministic memory (512)

posterior    z_t ~ q(z | h_t, e_t)      what actually happened      32 categorical variables × 32 classes
prior        ẑ_t ~ p(z | h_t)           what the model expected     (the same shape, from h alone)

heads, from (h_t, z_t):
  screen decoder        ─▶ the 84×84 frame (transposed CNN)
  feature decoder       ─▶ the 29 state features and the 32 "now" goal slots (room, level, cave, hearts, items)
  reward head           ─▶ the progress reward (symlog, so the big Triforce rewards don't swamp the small ones)
  continue head         ─▶ whether the game goes on (0 at death)
```

- **Why discrete latents:** Zelda is random in small ways (enemy moves, drops). 32 × 32 categorical variables can hold
  "the octorok goes left *or* right", where a single Gaussian blurs them together. Sampled with straight-through
  gradients and 1% uniform mixing, as in DreamerV3.
- **Losses:** screen and feature reconstruction, reward and continue, plus the two KL terms between posterior and prior
  (dynamics 0.5, representation 0.1, with 1 nat of free bits): DreamerV3's settings, which are known to work across
  games without tuning.
- **One frame in, not four:** the GRU memory replaces the frame stack, so the model sees the newest frame only. The
  frame stack stays for the PPO policy, which is unchanged in 3a.
- **Size:** about 15–20 million parameters. A training step of 16 sequences × 64 steps is a few tens of
  milliseconds on the 4090. TorchSharp has every part (Conv2d, ConvTranspose2d, GRUCell, Linear); no new libraries.

## The data: a replay buffer

PPO throws its rollouts away after each update; the model needs a long memory of play to learn from.

- **What each step keeps:** the newest 84×84 frame (7 KB), the state features and goal slots, the action, the progress
  reward, whether the game ended, and whether this step started a new game (so sequences can cross game boundaries
  with the memory reset there).
- **Size:** 2 million steps ≈ 15 GB of RAM. The PC has 128 GB (83 GB free with two runs going), so this fits with room to
  spare. A ring buffer: the oldest steps are dropped first.
- **Kept per game console**, so sequences are contiguous play.
- **Not saved in checkpoints** at first (15 GB per checkpoint is too much): a resumed run refills it. The model itself is
  saved (`worldmodel.bin`).

## Training schedule

- After each PPO update (4,096 steps from 32 games), the model takes `WorldModelSteps` gradient steps (default 8) on
  sequences sampled from the buffer: 8 × 16 × 64 = 8,192 sampled steps, so each played step is trained on about twice.
  This is the "replay ratio" knob: higher learns more per emulator frame and costs GPU time.
- Its own Adam optimizer (learning rate 1e-4, gradient clip 1,000), so PPO's settings don't change.
- Training starts once the buffer holds 50,000 steps.

**GPU time is the scarce resource.** Two runs already keep the 4090 at about 90%. A world-model run should be the only
run on the PC, or the emulator threads will wait on the GPU. The first 3a test should replace zelda-x1 for a while (or
pause it) rather than run next to it.

## Measuring it (stage 3a)

1. **Losses** in status and metrics.csv: screen, features, reward, continue, KL.
2. **Open-loop prediction accuracy.** From real starting points, the model is given the real actions but never sees the
   real screens after the start, and predicts k steps ahead. For k = 1, 5, 15, 50: is the predicted room right, the
   level, inside a cave or not, the hearts. Measured on held-out recent play each checkpoint.
   *This is the main number:* it says whether the model knows how the map connects and what hurts.
3. **A new `dream` command:** `MICE.ML dream --run <run> [--samples 8] [--steps 50]` writes `dream.png`, real screens
   above imagined ones every few steps, and with `--video` an MP4 of the same, side by side. This is the quickest way to
   see whether it has learned that walking off the edge changes the room, that the cave entrance leads inside, that the
   old man gives the sword.

**Success for 3a:** room predicted correctly 15 steps ahead at least 90% of the time when the room really changes, and
dreams where Link walks between screens and into caves the way the game does. If rooms are right but enemies are mush,
that's fine: enemies are the random part.

## Stage 3b: surprise as curiosity (Plan2Explore)

Random network distillation rewards screens that *look* new, which is why curiosity fades once the pictures are
familiar even when there is more to learn. Plan2Explore (Sekar et al. 2020) instead trains a small ensemble of networks
(5) that each predict the next embedding from (h, z, action); where they **disagree**, the model doesn't know what will
happen yet, and that disagreement is the reward. It rewards trying things whose result is unknown (bombing a wall, using
an item), not just seeing new screens, which matches what's missing in Zelda's later game (the hidden entrances).

- A switch, `Curiosity = Rnd | Disagreement`. The PPO side doesn't change: it gets a different curiosity reward.
- Tested as its own run against zelda-x1 at equal steps: cells, screens, and whether it tries items more.

## Stage 3c: imagined practice for goals (LEXA)

LEXA (Mendonca et al. 2021) trains a goal-reaching policy inside the world model: start from real states in the
buffer, imagine 15–50 steps with the policy acting in imagination, and reward reaching the goal's features (here: the
goal cell's slots, predicted by the feature head). The imagined steps cost no emulation.

- An **achiever** policy on the model's state (h, z) plus the goal slots, trained on imagined rollouts (actor-critic,
  DreamerV3's returns and normalization).
- Step 1's returns use the achiever instead of the PPO policy while walking; exploring stays PPO + curiosity.
- Robustification (step 2) can then start from an achiever that already walks well.

This is where "intuition" starts to mean something concrete: the agent can try a route in its head before walking it.
It is also the base for step 4 (Director), where goals become imagined states instead of archive cells.

## Code (stage 3a)

| File | Change |
|---|---|
| `WorldModel.cs` (new) | Encoder, RSSM (GRUCell, prior and posterior, straight-through categorical with 1% uniform mixing), screen decoder, feature, reward and continue heads; the loss with free bits and KL balancing; `Observe` (posterior over a real sequence) and `Imagine` (prior rollout given actions). |
| `ReplayBuffer.cs` (new) | Ring buffer per console: frame, features, goal slots, action, reward, ended, first; samples batches of sequences. |
| `Trainer.cs` | Writes each rollout into the buffer; trains the model after each PPO update; saves and loads `worldmodel.bin`; open-loop accuracy at checkpoints; status and metrics columns. |
| `TrainingConfig.cs` | `WorldModel` (on/off), `ReplaySteps` (2,000,000), `SequenceLength` (64), `WorldModelBatch` (16), `WorldModelSteps` (8), `WorldModelLearningRate` (1e-4), `WorldModelStart` (50,000), sizes. |
| `Dreamer.cs` (new) | The `dream` command: real versus imagined screens to PNG (and MP4 through the record command's ffmpeg code). |
| `Program.cs`, `TrainingStatus.cs` | `dream`; status lines for the model's losses and k-step accuracy. |
| `Networks.cs` | No change in 3a. |

About 900–1,200 lines for 3a, most of it `WorldModel.cs`. 3b adds about 200 (the ensemble and the switch), 3c about
600 (the achiever and imagination training).

## Order of work and what it costs

1. **Build 3a** and test it on a short run: losses fall, `dream` shows sensible screens.
2. **One real 3a run**, alone on the PC, for a few hours of training: judge it by k-step room accuracy and the dreams.
   Behaviour is unchanged, so it can also be a continuation of zelda-x1 (resumed with `WorldModel` on, which leaves
   the policy as it is).
3. **3b** as a new run, compared with zelda-x1 at equal steps.
4. **3c** when 3a's predictions are good enough that imagined walks are worth learning from (room accuracy at 15 steps).

## Risks and open questions

- **Screen scrolls and transitions:** the screen slides for about a second between rooms, and the model has to learn
  that. The RAM features help (the room number changes at a known point), and these are frames it sees thousands of
  times.
- **Flicker:** sprites flicker on alternate frames; the frames it sees are already the brighter of the last two (the
  existing frame code), so that is covered.
- **GPU contention:** above. One world-model run at a time, on its own.
- **Memory when resuming:** the buffer is empty after a resume, so the model sees only recent play for a while. If that
  hurts (forgetting the early map), the buffer can be saved to disk in a compressed form later.
- **Is it worth it before step 2 is proven?** 3a doesn't depend on step 2, and step 2 doesn't depend on it. Running 3a
  while robustification is tested is fine, as long as the GPU is shared sensibly (pause zelda-x1 during the 3a run).

## Sources

- Hafner et al., *Mastering Diverse Domains through World Models* (DreamerV3), 2023.
- Hafner et al., *Deep Hierarchical Planning from Pixels* (Director), 2022.
- Sekar et al., *Planning to Explore via Self-Supervised World Models* (Plan2Explore), 2020.
- Mendonca et al., *Discovering and Achieving Goals via World Models* (LEXA), 2021.

## As built (stage 3a)

- `WorldModel.cs`, `ReplayBuffer.cs`, `WorldModelProbe.cs` (accuracy and observe-then-imagine), `Dreamer.cs` (the `dream`
  command), and the trainer hooks, as in the table above. `train --world-model` switches it on.
- **Accuracy is measured as "cell right"**: every non-entry goal feature (level, room, cave, sword, items) predicted
  exactly k = 1, 5, 15, 50 steps ahead, over all sequences and over those where the real cell changed. That needs goal
  slots, so it is only measured in goal runs; other runs report the losses only.
- **Reward and continue are predicted from the state at a step** (the reward and death that follow its action), a small
  simplification of DreamerV3's alignment that is fine for measuring; 3c will need the exact form.
- **The world model's optimizer isn't saved** in checkpoints (only `worldmodel.bin`); after a resume Adam starts fresh.
- `dream` starts its games from archived cells (goal runs) so the pictures cover different places, and writes
  `dream.png`: per game a row of real screens and, under it, the imagined ones, from the last observed step to 48 ahead.
