# Neural AI trainer (command line)

Trains the sim's Neural AI without Unity. It is the same network and PPO training the
Train screen uses (Neural AI), but much faster, because .NET uses the CPU's vector
instructions and Unity's runtime doesn't. It trains on every built-in deck at once,
the way the Python bot was trained.

Needs the .NET 8 SDK (https://dotnet.microsoft.com/download). From this folder:

```
dotnet run -c Release -- train --games 100000
dotnet run -c Release -- eval --games 400
```

## train

Self-play PPO on all the decks in `Assets/PokemonTCG/Resources/Decklists`. It keeps
going from `out/policy.neural` (or the AI's starting network the first time), saves
after every round and prints a report against the classic bot every `--report-every`
games. Ctrl+C stops it after the current round.

| Option | Default | |
|---|---|---|
| `--games N` | 10000 | games to play |
| `--net FILE` | `out/policy.neural` | network to start from (a `.neural` file or a Python export) |
| `--out FILE` | `out/policy.neural` | where to save |
| `--decks a,b,c` | all | only these decklists (file names without `.txt`) |
| `--deck-folder DIR` | | also the `.txt` decklists in this folder (your own decks) |
| `--focus-deck NAME` | | this deck in every game, against the field |
| `--threads N` | cores − 1 | games played at once |
| `--report-every N` | 5000 | games between reports |
| `--eval-games N` | 200 | games per report against the classic bot |
| `--sequence-penalty X` | 0.02 | reward taken off per sequencing mistake |
| `--games-per-round N` | 128 | games between learning steps |
| `--gpu 127.0.0.1:5577` | | learn on the graphics card: start `../GpuLearner/learner.py` first (see its README) |
| `--games-per-second N` | | play at most N games a second (room to spare for the CPU) |
| `--skip-cpu 2,3` | | keep off these CPU threads (a faulty core; Windows only; train and eval) |
| `--search-share X` | 0 | learn from the look-ahead in this share of the games (0.1 = 10%): the network looks ahead before some of its moves, plays what it found and learns to judge moves that way (slower) |
| `--gpu-moves` | | with `--gpu`: choose the moves on the GPU learner too; about 4 games per thread play at once and their moves go there in batches |
| `--game-threads N` | 4 × threads | games played at once with `--gpu-moves` |
| `--blocks N` | as it is | make the network this deep first (6 = the app's Make the network bigger; at most 12): the new blocks start out doing nothing, so it plays exactly as before, and training puts them to use. On the CPU, 6 blocks train about 25% slower (learning takes about 40% longer); best with `--gpu --gpu-moves` |
| `--search-decisions X` | 0.3 | in those games, the share of the main actions it isn't sure of that it looks ahead on |

## The champion (background training)

`background` (the app's Train in the background) checks the Neural AI against its champion like the Train screen does: a copy
of the network that later versions have to beat. Every 10,000 games, and at the end of a session of 2,000 or more, the
network plays 300 games against it on the same games each time (every legal deck the app sent); at 55% or more it becomes
the new champion. The champion is saved next to the AI's file (`<AI file>.champion`), and its checks in the file itself.

## The league (background training)

`background` also trains against past versions of the network kept with the AI, not only itself: the league (at most 8).
Playing only itself, a network gets good at beating itself and can forget how to beat other styles. The champion it
replaces joins, and so does a snapshot every 25,000 games. In the games against past versions (about 30% of them), the
ones it does worst against lately are picked most; when the league is full, the one it beats most easily leaves.

Every 50,000 games it also trains an exploiter: a copy of the network that plays 2,000 games learning only to beat the
network as it is, then 300 games against it. At 55% or more it found a weakness and joins the league, so the network
trains against it until it isn't one. The networks are in a folder next to the AI's file (`<AI file>.league`), their
results in the file itself. Job keys: `exploiters=0` turns exploiters off, `league=0` the whole league.

## eval

Plays the network (top-rated moves) against the classic bot, or against another network
with `--vs FILE`, half the games on each seat, random decks.

`--search quick` or `--search deep` makes the network look ahead before the main actions it
isn't sure of (the sim's Look-ahead setting): it plays its best few moves out a turn
(deep: two) ahead on guesses at the hidden cards, never the real ones, and makes the one
that does best. It is much slower (about 20 seconds of CPU a game for quick);
`--search-playouts N` and `--search-seconds S` change how much it thinks per move.
`--vs FILE --search quick` with the same network as `--net` measures what looking ahead adds.

## grow

Measures how the network changes when it learns a little after each game, the way the sim's Neural AI does after
every game against you: it plays a run of games (its best moves, one matchup, against the classic bot) and after
each one takes one small learning step from its own play in it. Every `--every` games it plays the same `--measure`
held-out games against the classic bot, so the numbers can be compared.

    dotnet run -c Release -- grow --decks dragapult,garchomp --games 300 --every 100 --measure 200

| Option | Default | |
|---|---|---|
| `--rate R` | 0.5 | the step after each game, as a share of the training rate (the sim uses 0.1) |
| `--window N` | 1 | learn from the last N games together in each step |
| `--memory 1` | off | the sim's whole after-game step: also keep lessons and practise the trusted ones |
| `--rehearse R` | 0.25 | how much practised lessons count against the game's own decisions (with `--memory 1`) |
| `--beginner 1` | off | start from a network that knows only the rules (with `--memory 1`) |
| `--imitate 1` | off | also learn from the classic bot's moves after each game, as the sim learns from yours (with `--memory 1`) |
| `--seed N` | 5000 | the run's games (the measure always plays the same ones) |
| `--out FILE` | | save the network at the end |

What it showed (v178), from the starting network in Dragapult vs Garchomp (37.5% against the classic bot): a full
training-size step after every game (`--rate 0.5`) made it worse (27.5% after 300 games), because one game is a
very noisy lesson; at `--rate 0.1` it stays within the measure's noise (about 5 points either way over 300 games),
so it changes gradually and safely. Lessons are practised only once enough games agree (5 or more, 80% the same
way, clearly more than chance), which a single matchup rarely reaches in a few hundred games.

A beginner (`--beginner 1`) starts at about 12% against the classic bot. Learning from its own games alone, it went
12, 10, 14, 18, 21, 16, 10% over 600 games (no clear trend). Also learning from its opponent's moves (`--imitate 1`,
like playing against you), it went 12, 18, 8, 14, 21, 23, 20%. That is a slow climb, but each measure is only 100 games,
so any one number can be about 8 points off.

## solve

What the deck builder's **AI deck advice → Solve the format** does: works out which deck to bring in a format and what
its list should be, by playing games. The field is the legal built-in decks (and any in `--deck-folder`; decks that
are nearly the same list count once) plus decks the AI builds around strong Pokémon the field doesn't play. Every deck
plays every other deck; from those results it works out the mix of decks players would settle on (a game-theory
equilibrium) and judges each deck against half that field and half every deck alike. The strongest decks then play
the same games with a careless pilot (a quarter of its moves at random): a deck that loses much more that way takes
skill, one that keeps winning is easier to pilot. Last, the best lists try the deck advisor's swaps against the same
games; a swap stays only if it wins clearly more of them and still comes out ahead on a fresh set of games.

    dotnet run -c Release -- solve --format Standard --effort normal --pilot either

| Option | Default | |
|---|---|---|
| `--format F` | Standard | Standard, Expanded or Unlimited |
| `--effort E` | normal | quick (about 1,000 games), normal (about 4,000), thorough (about 12,000+) |
| `--pilot P` | either | skill (a deck that rewards careful play), easy (one that wins even played simply), either |
| `--neural 1` | off | the Neural AI plays the games (`--net FILE`, else the starting network); otherwise the classic bot |
| `--games N`, `--new-decks N`, `--max-library N`, `--tune-rounds N` | by effort | override the effort's numbers |
| `--threads N`, `--seed N` | cores − 1, 1 | |
| `--out FILE` | `out/solved.txt` | the pick's decklist |

No one cheats: the players get only what a player at the table sees (their hand, the board, discard piles, revealed
cards), and the Neural AI's look at its attacks plays them out on a guess at the hidden cards.

What it showed (v179, built-in decks, Standard): normal effort with the classic bot took 97 s for 4,350 games on 3
threads and picked garchomp (76% against the field it expects, 52% played carelessly). Quick effort with the Neural
AI took 61 s for 1,020 games. How strong a deck looks depends on how well the player plays it: a deck the bots
misplay looks weaker than it is, so the two players can pick differently.

## Using what you trained in the sim

The sim keeps the Neural AI's network next to the AI's file (the Save Folders screen
shows where): `<AI file>.neural`. Copy `out/policy.neural` over it while the sim is
closed. Training on the Train screen continues from there.

## background

What the app's **Train in the background (fastest)** button runs: a training session on the AI's own brain file, as
the Train screen would run it. The app writes a job folder (`job.txt` with the settings, `decks/` with the decklists),
then this keeps `progress.txt` up to date, stops when a file named `stop` appears there, and saves the brain (the
network, matchups, deck mastery, card results and the session's record) for the app to reload.

    sim-train background --job <folder> [--root <PokemonTCGSim folder>] [--skip-cpu 2,3]

It won't train a brain whose network file it can't read (it would only save its starting network over it).

A ready-built Windows copy is in `../Tools/sim-train/` (see its README for rebuilding it).

## version

    sim-train version

Prints `sim-train <number>` (the training code's version, `TrainerVersion` in the AI folder). The app runs it before
training in the background and refuses a trainer older than itself.
