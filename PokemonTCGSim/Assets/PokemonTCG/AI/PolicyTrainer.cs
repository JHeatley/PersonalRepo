using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PokemonTCG.Core;

namespace PokemonTCG.AI
{
    /// <summary>Results of one round of training (a batch of games and the learning that followed).</summary>
    public sealed class PolicyRound
    {
        public int Games, LearnerWins, Draws, Errors, Decisions, Turns;
        public int VsPool, PoolWins;
        /// <summary>Games against the league (League) and the network's points in them (a draw is half).</summary>
        public int VsLeague;
        public double LeaguePoints;
        public int Mistakes;
        /// <summary>Decisions where it sampled a move other than its top-rated one (Decisions counts them all).</summary>
        public int Explored;
        /// <summary>Decisions the look-ahead made (training from the look-ahead), and how far the network was from its choices.</summary>
        public int Searched;
        public double DistillLoss;
        /// <summary>Seats the network played and learned from (2 in a game against itself).</summary>
        public int LearnerSeats;
        public double PolicyLoss, ValueLoss, Entropy, ClipFraction;
        public string LastError;
        /// <summary>Time spent playing the games and learning from them.</summary>
        public double CollectSeconds, LearnSeconds;
        /// <summary>Where it learned: the GPU learner's device (e.g. "cuda:0 (NVIDIA GeForce RTX 2060)"), or "" for this computer's CPU.</summary>
        public string LearnedOn = "";
        /// <summary>Decisions whose move the GPU learner chose (choosing moves on the GPU), and the games played at once.</summary>
        public long GpuDecisions;
        public int GamesAtOnce;
    }

    /// <summary>One side the network played and learned from in a training game (for deck building: LearningBrain.RecordDeckGame).</summary>
    public sealed class PolicySeat
    {
        public string Deck;
        public List<CardDef> Cards;
        /// <summary>Cards it had in hand at some point, and cards it played.</summary>
        public HashSet<string> Drawn, Played;
        /// <summary>1 won, -1 lost, 0 draw.</summary>
        public int Outcome;
        public int Decisions;
        /// <summary>Sum over its decisions of how unlikely its pick was to it (-log p): how unsure it is with the deck.</summary>
        public double Surprise;
    }

    /// <summary>How one training game went (for the Train screen's deck A / deck B counts).</summary>
    public sealed class PolicyGame
    {
        public string LearnerDeck, OpponentDeck;
        /// <summary>Deck that won ("" for a draw), or null when the game failed.</summary>
        public string WinnerDeck;
        public int Turns;
        public string Error;
        /// <summary>The network's decisions in this game, and how many of them weren't its top-rated move.</summary>
        public int Decisions, Explored;
        /// <summary>v178.2: turns that hit the engine's action limit (a loop).</summary>
        public int ActionLimitHits;
        /// <summary>1 when the learner's deck won, -1 when it lost, 0 for a draw (or a failed game).</summary>
        public int Outcome;
        /// <summary>The network played both seats (and learned from both).</summary>
        public bool SelfPlay;
        /// <summary>The sides the network played (one, or both in self-play).</summary>
        public readonly List<PolicySeat> Seats = new List<PolicySeat>();
    }

    /// <summary>
    /// Trains the policy network by self-play with PPO, as the Python bot does (PokemonTCGBot/train.py): each round plays a
    /// batch of games, mostly against itself, sometimes against earlier versions of itself and the classic bot, then takes a
    /// few passes over the decisions it made. The reward is +1 for a win and -1 for a loss, plus a little for each Prize card
    /// swing, minus a little for each sequencing mistake.
    /// </summary>
    public sealed class PolicyTrainer
    {
        public readonly PolicyNet Net;
        private readonly CardScriptRegistry scripts;
        private readonly List<KeyValuePair<string, List<CardDef>>> decks;

        public int GamesPerRound = 64;
        public int Epochs = 2;
        public int Minibatch = 1024;
        public double Clip = 0.2, ValueCoef = 0.5, EntropyCoef = 0.01;
        public double Gamma = 0.999, Lambda = 0.95;
        public double PrizeReward = 0.05;
        public double SequencePenalty = 0.02;
        public double SelfShare = 0.6, PoolShare = 0.3, ClassicShare = 0.1;
        /// <summary>
        /// Training from the look-ahead (expert roadmap step 2): in this share of the games, the network's seats look ahead
        /// (PolicySearch, SearchSettings) before SearchDecisions of the main actions they aren't sure of, play the move it found,
        /// and learn to match its improved choice (DistillCoef: how much that counts beside PPO). 0: off.
        /// </summary>
        public double SearchShare;
        public double SearchDecisions = 0.3;
        public double DistillCoef = 1.0;
        public SearchSettings TrainingSearch = SearchSettings.Training();
        /// <summary>
        /// Choose moves on the GPU learner too (expert roadmap step 3; needs Gpu): the network's seats ask it in batches instead of
        /// running the network here, and GameThreads games run at once so there's a batch to send.
        /// </summary>
        public bool GpuMoves;
        /// <summary>Games played at once while choosing moves on the GPU (0: 4 per thread of Threads, at most 96).</summary>
        public int GameThreads;
        private GpuMoves moves;
        private Workers gamePool;

        /// <summary>The GPU move-choosing of this trainer (its counts and last problem), or null.</summary>
        public GpuMoves Moves { get { return moves; } }
        public int PoolSize = 8;
        public int SnapshotEvery = 10;
        /// <summary>
        /// Past versions kept with the AI (expert roadmap step 6), played in the games against past versions (PoolShare): half of
        /// them when this session has snapshots of its own, all of them when it has none. Null: only this session's snapshots.
        /// </summary>
        public League League;
        /// <summary>The GPU learner's slot this network learns in (0: the AI's network; an exploiter learns in another, GpuLearner.Train).</summary>
        public int GpuSlot;
        /// <summary>Dispose closes Gpu (false when it's lent by another trainer, as an exploiter's is).</summary>
        public bool OwnsGpu = true;
        /// <summary>Games played at once (one thread each), and threads for the learning step.</summary>
        public int Threads = Math.Max(1, Environment.ProcessorCount - 1);
        /// <summary>When set, the learner plays this deck in every game (the other seat gets a random deck).</summary>
        public string FocusDeck;
        public GameRules Rules = GameRules.Default;
        public int PrizeCount = 6;
        /// <summary>Called between games; return true to stop early (the round still learns from the games it finished).</summary>
        public Func<bool> ShouldStop;
        /// <summary>
        /// Called often; return true to stop right away (the Stop button): games in progress are abandoned and the round
        /// doesn't learn from its unfinished batch.
        /// </summary>
        public Func<bool> Abort;

        private bool Aborted { get { return Abort != null && Abort(); } }
        /// <summary>Called after each game (on the thread that played it).</summary>
        public Action<PolicyGame> GameFinished;
        /// <summary>
        /// Deck A against deck B (the Train screen): the learner plays one of the first two decks and its opponent the other,
        /// instead of random decks from the list.
        /// </summary>
        public bool Matchup;
        /// <summary>Games left to play (all rounds together); a round stops starting games when it runs out.</summary>
        public int GameBudget = int.MaxValue;

        private readonly List<PolicyNet> pool = new List<PolicyNet>();
        private int rounds;
        private int seedCounter;

        public PolicyTrainer(PolicyNet net, CardScriptRegistry scripts, List<KeyValuePair<string, List<CardDef>>> decks, int seed)
        {
            Net = net;
            this.scripts = scripts;
            this.decks = decks;
            seedCounter = seed & 0x3FFFFFFF;
        }

        private sealed class Sample
        {
            public PolicyInput Input;
            public int Action;
            public float LogP, Adv, Ret;
            /// <summary>The look-ahead's improved choice to match (cross-entropy), or null: an ordinary PPO decision.</summary>
            public float[] Target;
        }

        // ------------------------------------------------------------------ One round

        public PolicyRound Round()
        {
            var round = new PolicyRound();
            var samples = new List<Sample>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int next = 0, finished = 0;
            object gate = new object();
            int baseSeed = Interlocked.Add(ref seedCounter, GamesPerRound * 3);
            PolicyNet[] poolNow;
            lock (pool) poolNow = pool.ToArray();
            int threads = Math.Max(1, Math.Min(Math.Min(WorkThrottle.Threads(Threads), Pool.Count), GamesPerRound));
            var players = Pool;
            if (GpuMoves && Gpu != null)
            {
                // Many games at once: while some wait for the GPU, the others play.
                if (moves == null) moves = new GpuMoves(Net, Gpu);
                int want = GameThreads > 0 ? GameThreads : Math.Min(96, 4 * Math.Max(1, Threads));
                if (gamePool == null || gamePool.Count != want)
                {
                    if (gamePool != null) gamePool.Dispose();
                    gamePool = new Workers(want);
                }
                players = gamePool;
                threads = Math.Max(1, Math.Min(Math.Min(want, 4 * WorkThrottle.Threads(Threads)), GamesPerRound));
            }
            long gpuDecisionsBefore = moves != null ? Interlocked.Read(ref moves.Decisions) : 0;
            Log("[PokemonTCG] Neural AI round " + (rounds + 1) + ": playing " + GamesPerRound + " games on " + threads + " threads...");
            players.Run(t =>
            {
                if (t >= threads) return;
                {
                    while (true)
                    {
                        int g;
                        lock (gate)
                        {
                            if (next >= GamesPerRound || GameBudget <= 0 || (ShouldStop != null && ShouldStop())) return;
                            g = next++;
                            GameBudget--;
                        }
                        var started = DateTime.UtcNow;
                        if (Pace != null) Pace.Wait(() => Aborted || (ShouldStop != null && ShouldStop()));
                        var result = PlayOne(baseSeed + g * 3, poolNow);
                        if (result == null) return; // stopped mid-game
                        lock (gate)
                        {
                            Merge(round, result.Item2);
                            samples.AddRange(result.Item1);
                            finished++;
                        }
                        if (GameFinished != null) GameFinished(result.Item3);
                        WorkThrottle.Rest(DateTime.UtcNow - started, () => ShouldStop != null && ShouldStop()); // the battery saver
                    }
                }
            });
            round.CollectSeconds = clock.Elapsed.TotalSeconds;
            round.GamesAtOnce = threads;
            if (moves != null && players != Pool)
            {
                round.GpuDecisions = Interlocked.Read(ref moves.Decisions) - gpuDecisionsBefore;
                if (moves.LastError != null) round.LastError = moves.LastError;
            }
            if (Aborted) return round;
            if (CollectGarbage) GC.Collect();
            clock.Restart();
            Log("[PokemonTCG] Neural AI round " + (rounds + 1) + ": played " + round.Games + " games in " + round.CollectSeconds.ToString("0.0") + "s; learning from "
                + samples.Count + " decisions (" + PolicyNet.MathName + ", memory " + (GC.GetTotalMemory(false) / 1000000) + " MB)...");
            if (samples.Count > 0 && !LearnOnGpu(samples, round)) Learn(samples, round);
            round.LearnSeconds = clock.Elapsed.TotalSeconds;
            if (CollectGarbage) GC.Collect();
            Log("[PokemonTCG] Neural AI round " + (rounds + 1) + ": learned in " + round.LearnSeconds.ToString("0.0") + "s"
                + (round.LearnedOn.Length > 0 ? " on " + round.LearnedOn : "") + " (" + Net.Steps + " learning steps so far"
                + (Net.SkippedSteps > 0 ? ", " + Net.SkippedSteps + " skipped" : "") + ").");
            Net.GamesTrained += round.Games;
            rounds++;
            if (SnapshotEvery > 0 && rounds % SnapshotEvery == 0)
            {
                var snap = Net.Clone();
                lock (pool)
                {
                    pool.Add(snap);
                    while (pool.Count > PoolSize) pool.RemoveAt(0);
                }
            }
            return round;
        }

        private static void Merge(PolicyRound into, PolicyRound one)
        {
            into.Games += one.Games;
            into.LearnerWins += one.LearnerWins;
            into.Draws += one.Draws;
            into.Errors += one.Errors;
            into.Decisions += one.Decisions;
            into.Turns += one.Turns;
            into.VsPool += one.VsPool;
            into.PoolWins += one.PoolWins;
            into.VsLeague += one.VsLeague;
            into.LeaguePoints += one.LeaguePoints;
            into.Mistakes += one.Mistakes;
            into.Explored += one.Explored;
            into.Searched += one.Searched;
            into.LearnerSeats += one.LearnerSeats;
            if (one.LastError != null) into.LastError = one.LastError;
        }

        private Tuple<List<Sample>, PolicyRound, PolicyGame> PlayOne(int seed, PolicyNet[] poolNow)
        {
            var rng = new Rng(seed);
            var r = new PolicyRound();
            var samples = new List<Sample>();
            double u = rng.Next(1000000) / 1000000.0;
            bool hasPast = poolNow.Length > 0 || (League != null && League.Count > 0);
            double total = SelfShare + (hasPast ? PoolShare : 0) + ClassicShare;
            u *= total;
            int mode = u < SelfShare ? 0 : u < SelfShare + (hasPast ? PoolShare : 0) ? 1 : 2;
            int seat = rng.Next(2);
            KeyValuePair<string, List<CardDef>> mine, theirs;
            if (Matchup && decks.Count >= 2)
            {
                int a = rng.Next(2);
                mine = decks[a];
                theirs = decks[1 - a];
            }
            else
            {
                mine = FocusDeck != null ? decks.Find(d => d.Key == FocusDeck) : decks[rng.Next(decks.Count)];
                if (mine.Value == null) mine = decks[rng.Next(decks.Count)];
                theirs = decks[rng.Next(decks.Count)];
            }
            var game = new PolicyGame { LearnerDeck = mine.Key, OpponentDeck = theirs.Key, SelfPlay = mode == 0 };
            var learner = new PolicyAgent(Net, seed + 1, seat, mine.Value) { Greedy = false, Record = true, Abort = Abort };
            // A past version: from the league (the ones it does worst against most) or this session's snapshots.
            LeagueMember member = null;
            PolicyNet past = null;
            if (mode == 1)
            {
                if (League != null && (poolNow.Length == 0 || rng.Next(2) == 0)) member = League.Pick(rng);
                if (member != null) past = member.Net;
                else if (poolNow.Length > 0) past = poolNow[rng.Next(poolNow.Length)];
                else mode = 2;
            }
            IPlayerAgent other;
            PolicyAgent otherLearner = null;
            if (mode == 0) other = otherLearner = new PolicyAgent(Net, seed + 2, 1 - seat, theirs.Value) { Greedy = false, Record = true, Abort = Abort };
            else if (mode == 1) other = new PolicyAgent(past, seed + 2, 1 - seat, theirs.Value) { Greedy = false, Abort = Abort };
            else other = new HeuristicAgent(seed + 2);
            var gpuMoves = moves != null && GpuMoves && Gpu != null ? moves : null;
            learner.Moves = gpuMoves;
            if (otherLearner != null) otherLearner.Moves = gpuMoves;
            // Training from the look-ahead: in some games the network's seats look ahead before some of their decisions.
            if (SearchShare > 0 && rng.Next(1000000) < (int)(SearchShare * 1000000))
            {
                foreach (var a in new[] { learner, otherLearner })
                {
                    if (a == null) continue;
                    var search = new PolicySearch(Net, TrainingSearch) { PrizeReward = PrizeReward, Moves = gpuMoves };
                    foreach (var d in decks) search.KnownDecks.Add(d.Value);
                    a.Search = search;
                    a.LearnFromSearch = SearchDecisions;
                }
            }
            try
            {
                var engine = new GameEngine(scripts, seat == 0 ? (IPlayerAgent)learner : other, seat == 0 ? other : learner);
                engine.CheckInvariants = false;
                engine.CardsPerPlayer = mine.Value.Count == theirs.Value.Count ? mine.Value.Count : 0;
                engine.Rules = Rules ?? GameRules.Default;
                engine.PrizeCount = PrizeCount;
                var result = engine.Run(seat == 0 ? mine.Value : theirs.Value, seat == 0 ? theirs.Value : mine.Value, seed);
                var s = engine.State;
                r.Games = 1;
                r.Turns = result.Turns;
                game.Turns = result.Turns;
                game.ActionLimitHits = engine.ActionLimitHits;
                game.WinnerDeck = result.Winner < 0 ? "" : result.Winner == seat ? mine.Key : theirs.Key;
                game.Outcome = result.Winner < 0 ? 0 : result.Winner == seat ? 1 : -1;
                if (result.Winner < 0) r.Draws = 1;
                else if (mode == 0 || result.Winner == seat) r.LearnerWins = 1;
                if (mode != 0)
                {
                    r.VsPool = 1;
                    r.PoolWins = result.Winner == seat ? 1 : 0;
                }
                if (member != null)
                {
                    double points = result.Winner < 0 ? 0.5 : result.Winner == seat ? 1 : 0;
                    League.Record(member.Id, points);
                    r.VsLeague = 1;
                    r.LeaguePoints = points;
                }
                foreach (var a in new[] { learner, otherLearner })
                {
                    if (a == null || a.Trajectory.Count == 0) continue;
                    int me = a.Seat;
                    double outcome = result.Winner < 0 ? 0 : result.Winner == me ? 1 : -1;
                    int finalLead = s.Players[1 - me].Prizes.Count - s.Players[me].Prizes.Count;
                    samples.AddRange(Finish(a.Trajectory, outcome, finalLead));
                    r.Decisions += a.Trajectory.Count;
                    game.Decisions += a.Trajectory.Count;
                    double surprise = 0;
                    foreach (var step in a.Trajectory) surprise -= step.LogP;
                    game.Seats.Add(new PolicySeat
                    {
                        Deck = (a == learner ? mine.Key : theirs.Key).Trim(),
                        Cards = a == learner ? mine.Value : theirs.Value,
                        Drawn = a.Drawn,
                        Played = a.Played,
                        Outcome = (int)outcome,
                        Decisions = a.Trajectory.Count,
                        Surprise = surprise
                    });
                    r.LearnerSeats++;
                    r.Searched += a.Searched;
                    foreach (var step in a.Trajectory)
                    {
                        r.Mistakes += step.Mistakes;
                        if (step.Explored)
                        {
                            r.Explored++;
                            game.Explored++;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception e)
            {
                if (Aborted) return null;
                r.Errors = 1;
                r.LastError = "seed " + seed + ": " + e.GetType().Name + ": " + e.Message;
                game.Error = r.LastError;
                samples.Clear();
            }
            return Tuple.Create(samples, r, game);
        }

        /// <summary>
        /// v178: learns from one real game the network played (against you), the way a person takes something from each game: one
        /// small PPO step over its own decisions, credited with how the game went (won, lost, the Prize race) like a training
        /// game, at rateScale times the training rate (0.5: about a 40th of what a round of 128 training games teaches). Returns
        /// the step's numbers, or null when there was nothing to learn from (fewer than 2 decisions).
        /// </summary>
        public PolicyRound LearnFromGame(List<PolicyStep> trajectory, double outcome, int finalLead, double rateScale)
        {
            if (trajectory == null || trajectory.Count < 2 || rateScale <= 0) return null;
            var samples = Finish(trajectory, outcome, finalLead);
            return LearnSamples(samples, outcome, rateScale);
        }

        /// <summary>One played game, kept to learn from again (LearnFromGames).</summary>
        public sealed class PlayedGame
        {
            public List<PolicyStep> Steps;
            public double Outcome;
            public int FinalLead;
        }

        /// <summary>
        /// v178: one small step over several recent games at once (the newest last), so one lucky or unlucky game can't swing it:
        /// each game's decisions are credited with how that game went, and the step averages them.
        /// </summary>
        public PolicyRound LearnFromGames(IList<PlayedGame> games, double rateScale)
        {
            return LearnFromGames(games, null, rateScale, 0);
        }

        /// <summary>
        /// v178: how much better (+) or worse (-) each decision of a game turned out than the network expected then (the advantage
        /// training uses: the Prize race and the result against its own guess at the time).
        /// </summary>
        public float[] Credits(List<PolicyStep> trajectory, double outcome, int finalLead)
        {
            if (trajectory == null || trajectory.Count == 0) return new float[0];
            var samples = Finish(trajectory, outcome, finalLead);
            var credit = new float[samples.Count];
            for (int i = 0; i < credit.Length; i++) credit[i] = samples[i].Adv;
            return credit;
        }

        /// <summary>A remembered move to practise again (ExperienceMemory): the decision, the move, how likely it was then (log), its credit.</summary>
        public sealed class Rehearsal
        {
            public PolicyInput Input;
            public int Action;
            public float LogP, Credit;
        }

        /// <summary>
        /// v178: what one real game teaches, in one small step: its own decisions (the recent games: LearnFromGames) and remembered
        /// moments of trusted lessons (rehearse), toward the moves the lessons say worked and away from those they say were
        /// punished. A remembered move is measured against how likely it was when it was played, so the step's clip stops pushing it
        /// once the network has taken the lesson in (it isn't drilled further every game). Their value (who's winning) isn't
        /// changed by the lessons.
        /// </summary>
        public PolicyRound LearnFromGames(IList<PlayedGame> games, IList<Rehearsal> rehearse, double rateScale, double rehearseShare)
        {
            if (rateScale <= 0) return null;
            var samples = new List<Sample>();
            double outcome = 0;
            if (games != null)
                foreach (var g in games)
                {
                    if (g == null || g.Steps == null || g.Steps.Count < 2) continue;
                    samples.AddRange(Finish(g.Steps, g.Outcome, g.FinalLead));
                    outcome = g.Outcome;
                }
            int own = samples.Count;
            if (rehearse != null && rehearse.Count > 0 && rehearseShare > 0)
            {
                var list = rehearse.Where(m => m != null && m.Input != null && m.Action >= 0 && m.Action < m.Input.Count).ToList();
                for (int b = 0; b < list.Count; b += 32)
                {
                    int n = Math.Min(32, list.Count - b);
                    var xs = new PolicyInput[n];
                    for (int k = 0; k < n; k++) xs[k] = list[b + k].Input;
                    var passes = Net.ForwardPooled(xs);
                    for (int k = 0; k < n; k++)
                        samples.Add(new Sample
                        {
                            Input = xs[k], Action = list[b + k].Action, LogP = list[b + k].LogP,
                            Adv = (float)(list[b + k].Credit * rehearseShare), Ret = passes[k].Value
                        });
                }
            }
            if (samples.Count < 2) return null;
            var round = LearnSamples(samples, outcome, rateScale);
            round.Games = games != null ? games.Count : 0;
            round.Decisions = own;
            round.Searched = samples.Count - own; // the remembered moments practised
            return round;
        }

        /// <summary>v178: advantages of a small batch are only scaled (by at least this), not centred (see Learn).</summary>
        public double MinAdvantageScale = 0.25;
        private bool centerAdvantages = true;

        private PolicyRound LearnSamples(List<Sample> samples, double outcome, double rateScale)
        {
            var round = new PolicyRound { Games = 1, Decisions = samples.Count, LearnerSeats = 1, LearnerWins = outcome > 0 ? 1 : 0, Draws = outcome == 0 ? 1 : 0 };
            double rate = Net.LearningRate;
            int epochs = Epochs;
            try
            {
                Net.LearningRate = rate * rateScale;
                Epochs = 1;
                centerAdvantages = false;
                Learn(samples, round);
            }
            finally
            {
                Net.LearningRate = rate;
                Epochs = epochs;
                centerAdvantages = true;
            }
            rounds++;
            return round;
        }

        /// <summary>Generalized advantage estimation over one player's decisions in one game.</summary>
        private List<Sample> Finish(List<PolicyStep> traj, double outcome, int finalLead)
        {
            int n = traj.Count;
            var rewards = new double[n];
            for (int t = 0; t < n; t++)
            {
                int nextLead = t + 1 < n ? traj[t + 1].PrizeLead : finalLead;
                rewards[t] = PrizeReward * (nextLead - traj[t].PrizeLead) - SequencePenalty * traj[t].Mistakes;
            }
            rewards[n - 1] += outcome;
            var list = new List<Sample>(n);
            var adv = new double[n];
            double last = 0;
            for (int t = n - 1; t >= 0; t--)
            {
                double nextV = t + 1 < n ? traj[t + 1].Value : 0;
                double delta = rewards[t] + Gamma * nextV - traj[t].Value;
                last = delta + Gamma * Lambda * last;
                adv[t] = last;
            }
            for (int t = 0; t < n; t++)
                list.Add(new Sample
                {
                    Input = traj[t].Input, Action = traj[t].Action, LogP = traj[t].LogP, Adv = (float)adv[t], Ret = (float)(adv[t] + traj[t].Value),
                    Target = traj[t].Target
                });
            return list;
        }

        // ------------------------------------------------------------------ PPO

        private void Learn(List<Sample> samples, PolicyRound round)
        {
            lock (distillGate)
            {
                distillLoss = 0;
                distillCount = 0;
            }
            double mean = 0, sq = 0;
            foreach (var s in samples) mean += s.Adv;
            mean /= samples.Count;
            foreach (var s in samples) sq += (s.Adv - mean) * (s.Adv - mean);
            double std = Math.Sqrt(sq / samples.Count) + 1e-8;
            var adv = new float[samples.Count];
            if (centerAdvantages)
                for (int i = 0; i < samples.Count; i++) adv[i] = (float)((samples[i].Adv - mean) / std);
            else
            {
                // v178, one game (or remembered lessons): centring would throw away whether it went better or worse than the network
                // expected (after a loss, half its moves would still be pushed up). Keep the sign; only scale, within limits.
                double scale = 1 / Math.Max(std, MinAdvantageScale);
                for (int i = 0; i < samples.Count; i++) adv[i] = (float)Math.Max(-3, Math.Min(3, samples[i].Adv * scale));
            }

            var order = new int[samples.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            var rng = new Rng(rounds * 31 + 7);
            int batches = 0;
            for (int epoch = 0; epoch < Epochs; epoch++)
            {
                for (int i = order.Length - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    int tmp = order[i];
                    order[i] = order[j];
                    order[j] = tmp;
                }
                for (int start = 0; start < order.Length; start += Minibatch)
                {
                    if (Aborted) break;
                    int count = Math.Min(Minibatch, order.Length - start);
                    var stepStart = DateTime.UtcNow;
                    var g = Gradients(samples, adv, order, start, count);
                    // The battery saver and the rest setting apply to learning too (it's the heaviest work: vector maths on
                    // every thread), not only to playing games.
                    WorkThrottle.Rest(DateTime.UtcNow - stepStart, () => Aborted);
                    if (RestShare > 0) Thread.Sleep((int)Math.Min(2000, (DateTime.UtcNow - stepStart).TotalMilliseconds * RestShare));
                    if (Aborted) break;
                    Net.Apply(g, count);
                    round.PolicyLoss += g.PolicyLoss / count;
                    round.ValueLoss += g.ValueLoss / count;
                    round.Entropy += g.Entropy / count;
                    round.ClipFraction += g.ClipFraction / count;
                    batches++;
                }
            }
            if (batches > 0)
            {
                round.PolicyLoss /= batches;
                round.ValueLoss /= batches;
                round.Entropy /= batches;
                round.ClipFraction /= batches;
                Net.AverageLoss = Net.Steps <= batches ? round.PolicyLoss + ValueCoef * round.ValueLoss
                    : Net.AverageLoss + 0.1 * (round.PolicyLoss + ValueCoef * round.ValueLoss - Net.AverageLoss);
            }
            lock (distillGate) round.DistillLoss = distillCount > 0 ? distillLoss / distillCount : 0;
        }

        /// <summary>Summed PPO gradients of a minibatch, computed on several threads.</summary>
        private PolicyNet.Grad Gradients(List<Sample> samples, float[] adv, int[] order, int start, int count)
        {
            int threads = Math.Max(1, Math.Min(Math.Min(WorkThrottle.Threads(Threads), Pool.Count), count / 16 + 1));
            var grads = new PolicyNet.Grad[threads];
            var failures = new Exception[threads];
            if (gradPool.Length < threads) Array.Resize(ref gradPool, threads);
            Pool.Run(tt =>
            {
                if (tt >= threads) return;
                {
                    try
                    {
                        // Each thread keeps its gradient buffer (8 MB) from one learning step to the next.
                        var g = gradPool[tt];
                        if (g == null || !g.Fits(Net)) gradPool[tt] = g = Net.NewGrad(); // new, or the network was made bigger
                        g.Clear();
                        // This thread's share of the minibatch, a few decisions at a time (the network is faster in batches).
                        var mine = new List<int>();
                        for (int k = tt; k < count; k += threads) mine.Add(order[start + k]);
                        for (int b = 0; b < mine.Count && !Aborted; b += BatchSize)
                            Accumulate(samples, adv, mine.GetRange(b, Math.Min(BatchSize, mine.Count - b)), g);
                        grads[tt] = g;
                    }
                    catch (Exception e)
                    {
                        failures[tt] = e;
                    }
                }
            });
            // A learning thread that failed is reported on this thread (training stops with the error) instead of dying alone.
            foreach (var e in failures) if (e != null) throw new InvalidOperationException("Neural AI learning failed: " + e.Message, e);
            for (int t = 1; t < threads; t++) grads[0].Add(grads[t]);
            return grads[0];
        }

        private PolicyNet.Grad[] gradPool = new PolicyNet.Grad[0];
        private readonly object distillGate = new object();
        private double distillLoss;
        private int distillCount;

        /// <summary>Where progress messages go (the Unity console in the app); null: nowhere.</summary>
        public static Action<string> LogTo;

        private static void Log(string message)
        {
            var log = LogTo;
            if (log != null) log(message);
        }

        private Workers pool2;

        /// <summary>The trainer's long-lived threads (they keep their reused working memory between rounds).</summary>
        private Workers Pool
        {
            get
            {
                if (pool2 == null) pool2 = new Workers(Math.Max(1, Threads));
                return pool2;
            }
        }

        /// <summary>Ends the trainer's threads (call when done with it).</summary>
        public void Dispose()
        {
            if (pool2 != null) pool2.Dispose();
            pool2 = null;
            if (gamePool != null) gamePool.Dispose();
            gamePool = null;
            if (moves != null) moves.Dispose();
            moves = null;
            if (Gpu != null && OwnsGpu) Gpu.Dispose();
        }

        /// <summary>
        /// A few threads that stay alive and run the trainer's work: Run(job) calls job(0) ... job(Count - 1), one on each, and
        /// waits for all of them. They run below normal priority so the app's own thread stays responsive.
        /// </summary>
        private sealed class Workers
        {
            private readonly Thread[] threads;
            private readonly object sync = new object();
            private Action<int> job;
            private int generation, remaining;
            private Exception failure;
            private bool stopping;

            public int Count { get { return threads.Length; } }

            public Workers(int count)
            {
                threads = new Thread[count];
                for (int i = 0; i < count; i++)
                {
                    int index = i;
                    threads[i] = new Thread(() => Loop(index)) { IsBackground = true, Name = "Neural AI worker " + (i + 1), Priority = ThreadPriority.BelowNormal };
                    threads[i].Start();
                }
            }

            private void Loop(int index)
            {
                int seen = 0;
                while (true)
                {
                    Action<int> work;
                    lock (sync)
                    {
                        while (generation == seen && !stopping) Monitor.Wait(sync);
                        if (stopping) return;
                        seen = generation;
                        work = job;
                    }
                    try
                    {
                        work(index);
                    }
                    catch (Exception e)
                    {
                        lock (sync) if (failure == null) failure = e;
                    }
                    lock (sync)
                    {
                        if (--remaining == 0) Monitor.PulseAll(sync);
                    }
                }
            }

            public void Run(Action<int> work)
            {
                Exception failed;
                lock (sync)
                {
                    job = work;
                    failure = null;
                    remaining = threads.Length;
                    generation++;
                    Monitor.PulseAll(sync);
                    while (remaining > 0) Monitor.Wait(sync);
                    failed = failure;
                    job = null;
                }
                if (failed != null) throw new InvalidOperationException("Neural AI training failed: " + failed.Message, failed);
            }

            public void Dispose()
            {
                lock (sync)
                {
                    stopping = true;
                    Monitor.PulseAll(sync);
                }
            }
        }

        /// <summary>
        /// Rest after each learning step for this share of the time it took (0.25: a step of 4 seconds is followed by 1 second's
        /// rest), so a long session doesn't keep every core at full load. 0 in the command-line trainer.
        /// </summary>
        public double RestShare;

        /// <summary>Collect garbage between playing and learning (keeps the memory a round needs from piling up in Unity).</summary>
        public bool CollectGarbage;

        /// <summary>With a negative advantage, ratios above this stop pushing (dual-clip PPO).</summary>
        public double DualClip = 3.0;

        /// <summary>
        /// Learn on the graphics card (GpuLearner/learner.py) instead of here. When it can't be reached or fails, the round is
        /// learned on the CPU and the reason is in the round's LastError; it's tried again a few rounds later.
        /// </summary>
        public GpuLearner Gpu;
        /// <summary>Games a second at most (null: as fast as it can).</summary>
        public GamePace Pace;
        private int gpuRetryRound = -1;

        /// <summary>Learns this round on the GPU learner; false when it couldn't (then Learn runs here).</summary>
        private bool LearnOnGpu(List<Sample> samples, PolicyRound round)
        {
            if (Gpu == null || rounds < gpuRetryRound) return false;
            try
            {
                int n = samples.Count;
                var inputs = new PolicyInput[n];
                var actions = new int[n];
                var logp = new float[n];
                var adv = new float[n];
                var ret = new float[n];
                var targets = new float[n][];
                for (int i = 0; i < n; i++)
                {
                    inputs[i] = samples[i].Input;
                    actions[i] = samples[i].Action;
                    logp[i] = samples[i].LogP;
                    adv[i] = samples[i].Adv;
                    ret[i] = samples[i].Ret;
                    targets[i] = samples[i].Target;
                }
                var r = Gpu.Train(Net, inputs, actions, logp, adv, ret, Epochs, Minibatch, rounds * 31 + 7, Clip, DualClip, ValueCoef, EntropyCoef,
                    targets, DistillCoef, GpuSlot);
                round.DistillLoss = r.DistillLoss;
                round.PolicyLoss = r.PolicyLoss;
                round.ValueLoss = r.ValueLoss;
                round.Entropy = r.Entropy;
                round.ClipFraction = r.ClipFraction;
                round.LearnedOn = r.Device;
                if (r.Batches > 0)
                    Net.AverageLoss = Net.Steps <= r.Batches ? round.PolicyLoss + ValueCoef * round.ValueLoss
                        : Net.AverageLoss + 0.1 * (round.PolicyLoss + ValueCoef * round.ValueLoss - Net.AverageLoss);
                return true;
            }
            catch (Exception e)
            {
                // v171: the session is stopping (Stop closed the connection on purpose): no error, and no learning on the CPU
                // either, which would hold up the stop; the network is unchanged (new weights only arrive with a full answer).
                if (Gpu.Aborted) return true;
                // Learn here this round, and try the GPU again in a few rounds (don't wait on it every round).
                gpuRetryRound = rounds + 5;
                round.LastError = "GPU learner: " + e.Message + " (learned on the CPU this round; trying the GPU again in 5 rounds)";
                Log("[PokemonTCG] " + round.LastError);
                return false;
            }
        }

        /// <summary>Decisions run through the network together in the learning step.</summary>
        public int BatchSize = 32;

        private void Accumulate(List<Sample> samples, float[] adv, List<int> batch, PolicyNet.Grad g)
        {
            var inputs = new PolicyInput[batch.Count];
            for (int k = 0; k < batch.Count; k++) inputs[k] = samples[batch[k]].Input;
            var passes = Net.ForwardPooled(inputs);
            var dLogits = new float[batch.Count][];
            var dValues = new float[batch.Count];
            for (int k = 0; k < batch.Count; k++)
            {
                var s = samples[batch[k]];
                float a = adv[batch[k]];
                var pass = passes[k];
                var logits = pass.Logits;
                int n = logits.Length;
                var p = PolicyNet.Softmax(logits);
                var logp = new double[n];
                double entropy = 0;
                for (int i = 0; i < n; i++)
                {
                    logp[i] = Math.Log(Math.Max(1e-12, p[i]));
                    entropy -= p[i] * logp[i];
                }
                var d = new float[n];
                if (s.Target != null && s.Target.Length == n)
                {
                    // A decision the look-ahead made: learn to match its improved choice (cross-entropy), not PPO (its move
                    // wasn't sampled from the network). Its value still learns from the game.
                    double ce = 0;
                    for (int i = 0; i < n; i++)
                    {
                        ce -= s.Target[i] * logp[i];
                        d[i] = (float)(DistillCoef * (p[i] - s.Target[i]) + EntropyCoef * p[i] * (logp[i] + entropy));
                    }
                    dLogits[k] = d;
                    double retT = Math.Max(-1.5, Math.Min(1.5, s.Ret));
                    double vErrT = pass.Value - retT;
                    dValues[k] = (float)(2 * ValueCoef * vErrT);
                    g.ValueLoss += vErrT * vErrT;
                    g.Entropy += entropy;
                    lock (distillGate)
                    {
                        distillLoss += ce;
                        distillCount++;
                    }
                    continue;
                }
                double ratio = Math.Exp(logp[s.Action] - s.LogP);
                double clipped = Math.Max(1 - Clip, Math.Min(1 + Clip, ratio));
                double pg = -Math.Min(ratio * a, clipped * a);
                // d(pg)/d(logp[action]): the unclipped term's, unless the clipped term is the smaller one and is clipped.
                // Dual clip: with a negative advantage the ratio's pull is capped too (at DualClip), so one decision whose
                // probability grew a lot can't produce a huge step.
                bool flat = (a > 0 && ratio > 1 + Clip) || (a < 0 && ratio < 1 - Clip) || (a < 0 && ratio > DualClip);
                if (a < 0 && ratio > DualClip) pg = -DualClip * a;
                double dLogpA = flat ? 0 : -a * ratio;
                for (int i = 0; i < n; i++)
                {
                    double v = dLogpA * ((i == s.Action ? 1 : 0) - p[i]);
                    v += EntropyCoef * p[i] * (logp[i] + entropy); // - coef * entropy
                    d[i] = (float)v;
                }
                dLogits[k] = d;
                double ret = Math.Max(-1.5, Math.Min(1.5, s.Ret));
                double vErr = pass.Value - ret;
                dValues[k] = (float)(2 * ValueCoef * vErr);
                g.PolicyLoss += pg;
                g.ValueLoss += vErr * vErr;
                g.Entropy += entropy;
                g.ClipFraction += Math.Abs(ratio - 1) > Clip ? 1 : 0;
            }
            Net.BackwardMany(inputs, passes, dLogits, dValues, g);
        }

        // ------------------------------------------------------------------ Measuring

        /// <summary>The look-ahead of the last Evaluate that used one (its counts), or null.</summary>
        public PolicySearch LastSearch;

        /// <summary>
        /// Win rate (0..1) of the network (top-rated moves) against another player, half the games on each seat, with random
        /// decks from the pool (or the focus deck for the network).
        /// </summary>
        public double Evaluate(Func<int, IPlayerAgent> opponent, int games, int seed0, out int wins, out int draws, out int losses)
        {
            return Evaluate(opponent, games, seed0, null, out wins, out draws, out losses);
        }

        /// <summary>Evaluate with the network looking ahead (PolicySearch with these settings, guessing from the pool's decks); null: no look-ahead.</summary>
        public double Evaluate(Func<int, IPlayerAgent> opponent, int games, int seed0, SearchSettings search, out int wins, out int draws, out int losses)
        {
            PolicySearch searcher = null;
            if (search != null)
            {
                searcher = new PolicySearch(Net, search) { PrizeReward = PrizeReward };
                foreach (var deck in decks) searcher.KnownDecks.Add(deck.Value);
            }
            LastSearch = searcher;
            int w = 0, d = 0, l = 0, next = 0;
            object gate = new object();
            int threads = Math.Max(1, Math.Min(Pool.Count, games));
            Pool.Run(t =>
            {
                if (t >= threads) return;
                {
                    while (true)
                    {
                        int k;
                        lock (gate)
                        {
                            if (next >= games || (ShouldStop != null && ShouldStop())) return;
                            k = next++;
                        }
                        int seed = seed0 + k;
                        var rng = new Rng(seed);
                        KeyValuePair<string, List<CardDef>> mine, theirs;
                        int seat = k % 2;
                        if (Matchup && decks.Count >= 2)
                        {
                            // Deck A against deck B: half the games with each deck, seats alternating.
                            mine = decks[k % 2];
                            theirs = decks[1 - k % 2];
                            seat = (k / 2) % 2;
                        }
                        else
                        {
                            mine = FocusDeck != null ? decks.Find(x => x.Key == FocusDeck) : decks[rng.Next(decks.Count)];
                            if (mine.Value == null) mine = decks[rng.Next(decks.Count)];
                            theirs = decks[rng.Next(decks.Count)];
                        }
                        var bot = new PolicyAgent(Net, seed + 1, seat, mine.Value) { Greedy = true, Search = searcher };
                        var opp = opponent(seed + 2);
                        int outcome = 0;
                        try
                        {
                            var engine = new GameEngine(scripts, seat == 0 ? (IPlayerAgent)bot : opp, seat == 0 ? opp : bot);
                            engine.CheckInvariants = false;
                            engine.CardsPerPlayer = mine.Value.Count == theirs.Value.Count ? mine.Value.Count : 0;
                            engine.Rules = Rules ?? GameRules.Default;
                            engine.PrizeCount = PrizeCount;
                            var res = engine.Run(seat == 0 ? mine.Value : theirs.Value, seat == 0 ? theirs.Value : mine.Value, seed);
                            outcome = res.Winner < 0 ? 0 : res.Winner == seat ? 1 : -1;
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        lock (gate)
                        {
                            if (outcome > 0) w++;
                            else if (outcome < 0) l++;
                            else d++;
                        }
                    }
                }
            });
            wins = w;
            draws = d;
            losses = l;
            int played = w + d + l;
            return played == 0 ? -1 : (w + 0.5 * d) / played;
        }
    }
}
