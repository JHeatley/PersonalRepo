using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PokemonTCG.Core;

namespace PokemonTCG.AI
{
    /// <summary>What kind of deck to hand you: any, one that rewards careful play, or one that wins even when played simply.</summary>
    public enum PilotStyle
    {
        Either,
        TakesSkill,
        Easier
    }

    /// <summary>How hard the solver works: games per matchup, decks it builds, rounds of list tuning.</summary>
    public sealed class SolverSettings
    {
        /// <summary>Games for each pair of decks (half with each deck going first).</summary>
        public int GamesPerMatchup = 10;
        /// <summary>Most library decks in the field (alike decks count once).</summary>
        public int MaxLibraryDecks = 16;
        /// <summary>Decks the solver builds itself, around strong Pokémon the library doesn't play yet.</summary>
        public int NewDecks = 6;
        /// <summary>Decks that get the pilot test, of which Finalists get their lists tuned.</summary>
        public int SkillTested = 6;
        public int Finalists = 3;
        /// <summary>Rounds of list tuning per finalist (each keeps the best change that the games back up, if any).</summary>
        public int TuneRounds = 2;
        /// <summary>Opponents the tuning plays (the ones the field is most likely to bring).</summary>
        public int TuneOpponents = 6;
        public PilotStyle Pilot = PilotStyle.Either;
        /// <summary>The careless pilot's share of main actions picked at random (the pilot test).</summary>
        public double CarelessRate = 0.25;
        public int Threads = 2;
        public int Seed = 1;

        public static SolverSettings ForEffort(int effort)
        {
            switch (effort)
            {
                case 0: return new SolverSettings { GamesPerMatchup = 6, MaxLibraryDecks = 10, NewDecks = 3, SkillTested = 4, Finalists = 2, TuneRounds = 1, TuneOpponents = 4 };
                case 2: return new SolverSettings { GamesPerMatchup = 20, MaxLibraryDecks = 24, NewDecks = 10, SkillTested = 8, Finalists = 4, TuneRounds = 4, TuneOpponents = 8 };
                default: return new SolverSettings();
            }
        }
    }

    /// <summary>One deck's results against one other deck.</summary>
    public sealed class SolvedMatchup
    {
        public string Opponent;
        public double WinRate;
        public int Games;
        /// <summary>How often the field brings the opponent (its share of the expected field).</summary>
        public double FieldShare;
    }

    /// <summary>A deck the solver measured, with how it did and the list as it ended up.</summary>
    public sealed class SolvedDeck
    {
        public string Name;
        /// <summary>Where it came from: "From your library", or "Built by the AI around (card)".</summary>
        public string Source;
        public List<CardDef> Cards = new List<CardDef>();
        /// <summary>The list text with its "# Format:" line, ready for the deck library.</summary>
        public string Text;
        /// <summary>Win rate against the field it expects (half the expected field, half every deck alike).</summary>
        public double Power;
        /// <summary>Win rate against every deck in the field alike.</summary>
        public double VsEveryone;
        /// <summary>Its share of the field the solver expects players to settle on (0 when the field would leave it out).</summary>
        public double FieldShare;
        public string WorstOpponent;
        public double WorstWinRate = 1;
        /// <summary>Share of its games lost while taking 0 or 1 Prize cards (it never got going).</summary>
        public double Bricks;
        /// <summary>Share of its games that started with a mulligan.</summary>
        public double Mulligans;
        /// <summary>Win rate played by the careless pilot against the same games; -1 when it wasn't tested.</summary>
        public double CarelessRate = -1;
        /// <summary>How much it loses with the careless pilot (Power on those games minus CarelessRate); 0 when not tested.</summary>
        public double SkillGap;
        public bool SkillTested;
        /// <summary>"takes skill", "easier to pilot" or "average" (against the other decks tested); empty when not tested.</summary>
        public string SkillLabel = "";
        /// <summary>The ranking score for the chosen pilot style.</summary>
        public double Score;
        public int Games;
        public readonly List<SolvedMatchup> Matchups = new List<SolvedMatchup>();
        /// <summary>The list changes the tuning kept, each with what the games said.</summary>
        public readonly List<string> Changes = new List<string>();
        /// <summary>Swaps the tuning tried that the games didn't back up.</summary>
        public int ChangesTried;
    }

    /// <summary>Progress and the result, copied for the screen.</summary>
    public sealed class SolverStatus
    {
        public string Stage = "";
        public int Done, Total;
        public int Errors;
        public string LastError;
        public bool Running, Finished, Cancelled;
        /// <summary>The finished result (null until it's done).</summary>
        public SolveResult Result;
        public readonly List<string> Log = new List<string>();
    }

    /// <summary>What the solver came up with.</summary>
    public sealed class SolveResult
    {
        public DeckFormat Format;
        public PilotStyle Pilot;
        /// <summary>Its pick for you (the top of Ranked), or null when nothing could be measured.</summary>
        public SolvedDeck Pick;
        /// <summary>Every deck in the field, best first for the chosen pilot style.</summary>
        public readonly List<SolvedDeck> Ranked = new List<SolvedDeck>();
        public readonly List<string> Notes = new List<string>();
        public string Error;
        public int GamesPlayed;
        public string PlayedBy = "";
    }

    /// <summary>
    /// Solves a format (v179): works out which deck to bring and what the list should be, by playing games, without cheating.
    ///
    ///  1. The field: the legal decks in your library (decks that are nearly the same list count once) and decks the AI builds
    ///     itself around the format's strong Pokémon that the library doesn't play yet (the deck advisor builds them).
    ///  2. Every deck plays every other deck, the same number of games each way round.
    ///  3. The field it expects: from those results, the mix of decks players would settle on if each kept switching to what
    ///     beats the others (a game-theory equilibrium). A deck is then judged against half that field and half every deck
    ///     alike, so it has to beat what's popular without folding to what isn't.
    ///  4. The pilot test: the best decks play the same games again with a careless pilot (a quarter of its moves at random).
    ///     A deck that loses a lot more that way takes skill to play well; one that keeps winning is easier to pilot.
    ///  5. Tuning: the finalists' lists try the deck advisor's swaps (and swaps against their worst matchup), each against the
    ///     same games as the list without it. A swap stays only when it wins clearly more of those games.
    ///
    /// No cheating anywhere: the decks are played by the classic bot or the Neural AI, which only get what a player at the
    /// table sees (DecisionRequest.View: their own hand, the board, the discard piles, what's been revealed). Neither sees the
    /// opponent's hand, either deck's order or the Prize cards, and the Neural AI's look at its attacks plays them out on a
    /// guess at the hidden cards (PolicySearch.PreviewAttacks). The deck choice itself only uses the games the solver played.
    /// Runs on its own threads; Cancel() stops it after the games in progress.
    /// </summary>
    public sealed class FormatSolver
    {
        /// <summary>Two decks with at least this share of cards in common count as the same deck in the field.</summary>
        public const double SameDeck = 0.8;
        /// <summary>A swap stays when it wins at least this much more of the same games...</summary>
        public const double MinGain = 0.03;
        /// <summary>...and the gain is this many standard errors (of the paired games) clear of nothing.</summary>
        public const double MinSureness = 1.5;
        /// <summary>A matchup under this win rate takes points off a deck's score (it shouldn't fold to anything).</summary>
        public const double BadMatchup = 0.35;

        private readonly CardDatabase db;
        private readonly DeckFormat format;
        private readonly List<AdvisorDeck> library;
        private readonly LearningBrain brain;
        private readonly CardScriptRegistry scripts;
        private readonly SolverSettings settings;
        private readonly object gate = new object();
        private readonly SolverStatus status = new SolverStatus();
        private volatile bool cancel;
        private Thread thread;
        private int gamesPlayed;

        /// <summary>Makes the player for a deck: (seat, seed, deck list) -> agent. Null: the classic bot.</summary>
        public Func<int, int, List<CardDef>, IPlayerAgent> AgentFactory;
        /// <summary>Who plays the games, for the result ("the classic bot", "the Neural AI").</summary>
        public string PlayedBy = "the classic bot";

        public FormatSolver(CardDatabase db, DeckFormat format, IEnumerable<AdvisorDeck> library, LearningBrain brain, CardScriptRegistry scripts, SolverSettings settings)
        {
            this.db = db;
            this.format = format;
            this.library = library == null ? new List<AdvisorDeck>() : library.Where(d => d != null && d.Cards != null).ToList();
            this.brain = brain;
            this.scripts = scripts;
            this.settings = settings ?? new SolverSettings();
        }

        public SolverStatus Status()
        {
            lock (gate)
            {
                var s = new SolverStatus
                {
                    Stage = status.Stage, Done = status.Done, Total = status.Total, Errors = status.Errors, LastError = status.LastError,
                    Running = status.Running, Finished = status.Finished, Cancelled = status.Cancelled, Result = status.Result
                };
                s.Log.AddRange(status.Log);
                return s;
            }
        }

        public void Start()
        {
            lock (gate) status.Running = true;
            thread = new Thread(() => Run()) { IsBackground = true, Name = "Format solver" };
            thread.Start();
        }

        /// <summary>Runs on the calling thread and returns the result (tests, the command-line trainer).</summary>
        public SolveResult RunBlocking()
        {
            lock (gate) status.Running = true;
            Run();
            return Status().Result;
        }

        public void Cancel()
        {
            cancel = true;
        }

        private void Stage(string text, int games)
        {
            lock (gate)
            {
                status.Stage = text;
                status.Done = 0;
                status.Total = games;
                status.Log.Add(text);
            }
        }

        private void Note(string text)
        {
            lock (gate) status.Log.Add(text);
        }

        private void Run()
        {
            SolveResult result;
            try
            {
                result = Solve();
            }
            catch (Exception e)
            {
                result = new SolveResult { Format = format, Pilot = settings.Pilot, Error = "The solver ran into a problem: " + e.Message };
            }
            lock (gate)
            {
                status.Result = result;
                status.Running = false;
                status.Finished = true;
                status.Cancelled = cancel;
                status.Stage = cancel ? "Stopped" : "Done";
            }
        }

        // ------------------------------------------------------------------ The steps

        private sealed class Entry
        {
            public SolvedDeck Deck;
            public int Index;
        }

        private SolveResult Solve()
        {
            var result = new SolveResult { Format = format, Pilot = settings.Pilot, PlayedBy = PlayedBy };
            var rng = new Random(settings.Seed);

            Stage("Gathering the field", 0);
            var field = Field(rng, result);
            if (field.Count < 2)
            {
                result.Error = field.Count == 0
                    ? "There are no legal " + Formats.Label(format) + " decks to solve with, and none could be built."
                    : "Only one legal " + Formats.Label(format) + " deck could be found or built; the solver needs at least two to compare.";
                return result;
            }
            if (cancel) return Stopped(result);

            // 2. Every deck against every other deck.
            int n = field.Count;
            var wins = new double[n, n];
            var games = new int[n, n];
            var jobs = new List<Job>();
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                    for (int g = 0; g < settings.GamesPerMatchup; g++)
                        jobs.Add(new Job { A = i, B = j, DeckA = field[i].Cards, DeckB = field[j].Cards, SeatA = g % 2, Seed = PairSeed(i, j, g) });
            Stage("Playing every deck against every other deck (" + n + " decks)", jobs.Count);
            var outcomes = RunJobs(jobs);
            if (cancel) return Stopped(result);
            var bricks = new int[n];
            var mulls = new int[n];
            var played = new int[n];
            for (int k = 0; k < jobs.Count; k++)
            {
                var o = outcomes[k];
                if (o == null) continue;
                var job = jobs[k];
                wins[job.A, job.B] += o.ScoreA;
                wins[job.B, job.A] += 1 - o.ScoreA;
                games[job.A, job.B]++;
                games[job.B, job.A]++;
                Count(o, true, job.A, bricks, mulls, played);
                Count(o, false, job.B, bricks, mulls, played);
            }
            var rate = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    rate[i, j] = i == j ? 0.5 : games[i, j] == 0 ? 0.5 : wins[i, j] / games[i, j];

            // 3. The field it expects.
            var share = Equilibrium(rate, n);
            var weight = new double[n];
            for (int j = 0; j < n; j++) weight[j] = 0.5 * share[j] + 0.5 / n;
            for (int i = 0; i < n; i++)
            {
                var d = field[i];
                d.FieldShare = share[i];
                d.Power = Against(rate, weight, i, n);
                d.VsEveryone = Against(rate, null, i, n);
                d.Games = played[i];
                d.Bricks = played[i] == 0 ? 0 : (double)bricks[i] / played[i];
                d.Mulligans = played[i] == 0 ? 0 : (double)mulls[i] / played[i];
                d.Matchups.Clear();
                for (int j = 0; j < n; j++)
                {
                    if (j == i || games[i, j] == 0) continue;
                    d.Matchups.Add(new SolvedMatchup { Opponent = field[j].Name, WinRate = rate[i, j], Games = games[i, j], FieldShare = share[j] });
                }
                Worst(d);
            }
            Note("The field it expects: " + string.Join(", ", Enumerable.Range(0, n).Where(i => share[i] >= 0.01).OrderByDescending(i => share[i])
                .Select(i => field[i].Name + " " + Pct(share[i]))) + ".");

            // 4. The pilot test, on the strongest decks.
            var order = Enumerable.Range(0, n).OrderByDescending(i => field[i].Power).ToList();
            var tested = order.Take(Math.Min(settings.SkillTested, n)).ToList();
            SkillTest(field, tested, weight, n);
            if (cancel) return Stopped(result);
            LabelSkill(field);

            // 5. Tuning the finalists' lists.
            foreach (var d in field) d.Score = ScoreFor(d, field);
            var finalists = tested.OrderByDescending(i => field[i].Score).Take(Math.Min(settings.Finalists, tested.Count)).ToList();
            var opponents = Enumerable.Range(0, n).OrderByDescending(j => weight[j]).ToList();
            foreach (int i in finalists)
            {
                if (cancel) break;
                Tune(field, i, opponents, weight, rate, n);
            }
            if (cancel) return Stopped(result);
            LabelSkill(field);
            foreach (var d in field) d.Score = ScoreFor(d, field);

            foreach (var d in field.OrderByDescending(x => x.Score)) result.Ranked.Add(d);
            result.Pick = result.Ranked[0];
            foreach (var d in result.Ranked) d.Text = Decklist.Format(d.Name, Decklist.Group(d.Cards), format);
            result.GamesPlayed = gamesPlayed;
            Summarize(result, field);
            return result;
        }

        private SolveResult Stopped(SolveResult result)
        {
            result.Error = "Stopped before it finished.";
            result.GamesPlayed = gamesPlayed;
            return result;
        }

        private static void Count(Outcome o, bool isA, int deck, int[] bricks, int[] mulls, int[] played)
        {
            played[deck]++;
            double score = isA ? o.ScoreA : 1 - o.ScoreA;
            int prizes = isA ? o.PrizesA : o.PrizesB;
            if (score < 0.5 && prizes <= 1) bricks[deck]++;
            if ((isA ? o.MulligansA : o.MulligansB) > 0) mulls[deck]++;
        }

        private static double Against(double[,] rate, double[] weight, int i, int n)
        {
            double sum = 0, total = 0;
            for (int j = 0; j < n; j++)
            {
                if (j == i) continue;
                double w = weight == null ? 1 : weight[j];
                sum += w * rate[i, j];
                total += w;
            }
            return total <= 0 ? 0.5 : sum / total;
        }

        private static double RowAgainst(double[] row, double[] weight, int i)
        {
            double sum = 0, total = 0;
            for (int j = 0; j < row.Length; j++)
            {
                if (j == i) continue;
                double w = weight == null ? 1 : weight[j];
                sum += w * row[j];
                total += w;
            }
            return total <= 0 ? 0.5 : sum / total;
        }

        private static void Worst(SolvedDeck d)
        {
            d.WorstOpponent = null;
            d.WorstWinRate = 1;
            foreach (var m in d.Matchups)
                if (m.WinRate < d.WorstWinRate)
                {
                    d.WorstWinRate = m.WinRate;
                    d.WorstOpponent = m.Opponent;
                }
        }

        /// <summary>
        /// The mix of decks a field settles on when everyone keeps moving toward what beats the others: the average of a
        /// multiplicative-weights run on the win rates (it comes close to the game's equilibrium). Shares under 1% are dropped.
        /// </summary>
        public static double[] Equilibrium(double[,] rate, int n)
        {
            var x = new double[n];
            var avg = new double[n];
            for (int i = 0; i < n; i++) x[i] = 1.0 / n;
            const int steps = 4000;
            const double eta = 0.3;
            for (int t = 0; t < steps; t++)
            {
                var payoff = new double[n];
                for (int i = 0; i < n; i++)
                {
                    double s = 0;
                    for (int j = 0; j < n; j++) s += x[j] * (rate[i, j] - 0.5);
                    payoff[i] = s;
                }
                double total = 0;
                for (int i = 0; i < n; i++)
                {
                    x[i] *= Math.Exp(eta * payoff[i]);
                    total += x[i];
                }
                for (int i = 0; i < n; i++)
                {
                    x[i] /= total;
                    avg[i] += x[i] / steps;
                }
            }
            double kept = 0;
            for (int i = 0; i < n; i++)
            {
                if (avg[i] < 0.01) avg[i] = 0;
                kept += avg[i];
            }
            for (int i = 0; i < n; i++) avg[i] = kept > 0 ? avg[i] / kept : 1.0 / n;
            return avg;
        }

        /// <summary>
        /// The ranking: the win rate against the expected field, less a penalty for any matchup under 35%, nudged by how often
        /// it bricks next to the others, and for a pilot style toward decks that reward skill or forgive mistakes.
        /// </summary>
        public double ScoreFor(SolvedDeck d, List<SolvedDeck> field)
        {
            double score = d.Power;
            if (d.WorstWinRate < BadMatchup) score -= 0.5 * (BadMatchup - d.WorstWinRate);
            double avgBricks = field.Count == 0 ? 0 : field.Average(x => x.Bricks);
            score -= 0.25 * (d.Bricks - avgBricks);
            if (settings.Pilot != PilotStyle.Either)
            {
                var tested = field.Where(x => x.SkillTested).ToList();
                if (!d.SkillTested) score -= 1; // untested decks can't be shown to fit the style
                else if (tested.Count > 0)
                {
                    double gap = d.SkillGap - tested.Average(x => x.SkillGap);
                    score += settings.Pilot == PilotStyle.TakesSkill ? 0.5 * gap : -0.5 * gap;
                }
            }
            return score;
        }

        private static void LabelSkill(List<SolvedDeck> field)
        {
            var tested = field.Where(x => x.SkillTested).ToList();
            if (tested.Count == 0) return;
            double avg = tested.Average(x => x.SkillGap);
            foreach (var d in tested)
                d.SkillLabel = d.SkillGap >= avg + 0.04 ? "takes skill" : d.SkillGap <= avg - 0.04 ? "easier to pilot" : "average";
        }

        // ------------------------------------------------------------------ 1. The field

        private List<SolvedDeck> Field(Random rng, SolveResult result)
        {
            var field = new List<SolvedDeck>();
            int alike = 0, illegal = 0, over = 0;
            // In a random order (the run's seed), so a long library isn't cut down to its first decks alphabetically.
            var shuffled = new List<AdvisorDeck>(library);
            for (int k = shuffled.Count - 1; k > 0; k--)
            {
                int m = rng.Next(k + 1);
                var t = shuffled[k];
                shuffled[k] = shuffled[m];
                shuffled[m] = t;
            }
            foreach (var d in shuffled)
            {
                if (d.Cards.Count != 60 || !d.Cards.All(c => Formats.Allows(format, c)) || Decklist.Validate(d.Cards, format).Count > 0)
                {
                    illegal++;
                    continue;
                }
                if (field.Any(f => Overlap(f.Cards, d.Cards) >= SameDeck))
                {
                    alike++;
                    continue;
                }
                if (field.Count >= settings.MaxLibraryDecks)
                {
                    over++;
                    continue;
                }
                field.Add(new SolvedDeck { Name = d.Name, Source = "From your library", Cards = new List<CardDef>(d.Cards) });
            }
            int fromLibrary = field.Count;
            if (alike > 0) result.Notes.Add(alike + " library deck(s) were left out as nearly the same list as one already in.");
            if (over > 0) result.Notes.Add(over + " more legal library deck(s) were left out at random to keep to " + settings.MaxLibraryDecks + " (a higher effort takes more).");

            // Decks built around strong Pokémon the field doesn't play yet.
            var played = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in field)
                foreach (var c in f.Cards)
                    if (c.IsPokemon) played.Add(c.Name);
            var candidates = RandomDeckBuilder.Candidates(db, format).Where(c => !played.Contains(c.Name)).ToList();
            // The hardest hitters for each Prize given up, then a random pick among the top few times the number wanted.
            candidates = candidates.OrderByDescending(c => DeckAdvisor.BestDamage(c) / (double)Math.Max(1, c.PrizeValue)).ThenBy(c => c.Key, StringComparer.Ordinal)
                .Take(Math.Max(settings.NewDecks * 3, settings.NewDecks)).ToList();
            var advisor = settings.NewDecks > 0 && candidates.Count > 0 ? new DeckAdvisor(db, format, library, brain) : null;
            int built = 0, failed = 0;
            while (advisor != null && built < settings.NewDecks && candidates.Count > 0 && !cancel)
            {
                int pick = rng.Next(candidates.Count);
                var card = candidates[pick];
                candidates.RemoveAt(pick);
                DeckAdvice advice;
                try
                {
                    advice = advisor.BuildAround(card);
                }
                catch (Exception)
                {
                    failed++;
                    continue;
                }
                if (advice == null || advice.Error != null || advice.Result == null || advice.Result.Count != 60 || Decklist.Validate(advice.Result, format).Count > 0)
                {
                    failed++;
                    continue;
                }
                if (field.Any(f => Overlap(f.Cards, advice.Result) >= SameDeck)) continue;
                string name = string.IsNullOrEmpty(advice.DeckName) ? card.Name + " (AI)" : advice.DeckName;
                field.Add(new SolvedDeck { Name = Unique(name, field), Source = "Built by the AI around " + card.Name, Cards = new List<CardDef>(advice.Result) });
                built++;
                foreach (var c in advice.Result)
                    if (c.IsPokemon) played.Add(c.Name);
                candidates.RemoveAll(c => played.Contains(c.Name));
            }
            result.Notes.Add("The field: " + fromLibrary + " deck(s) from your library and " + built + " the AI built around Pokémon the library doesn't play.");
            Note(result.Notes[result.Notes.Count - 1]);
            if (failed > 0) result.Notes.Add(failed + " more deck(s) the AI tried to build came out illegal and were left out.");
            return field;
        }

        private static string Unique(string name, List<SolvedDeck> field)
        {
            string n = name;
            for (int k = 2; field.Any(f => f.Name == n); k++) n = name + " " + k;
            return n;
        }

        /// <summary>Share of cards two decks have in common (by card, copies counted; 1 = the same list).</summary>
        public static double Overlap(IList<CardDef> a, IList<CardDef> b)
        {
            var ca = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var c in a) ca[DeckAdvisor.Id(c)] = (ca.TryGetValue(DeckAdvisor.Id(c), out var k) ? k : 0) + 1;
            int common = 0;
            var cb = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var c in b) cb[DeckAdvisor.Id(c)] = (cb.TryGetValue(DeckAdvisor.Id(c), out var k) ? k : 0) + 1;
            foreach (var kv in ca)
                if (cb.TryGetValue(kv.Key, out var m)) common += Math.Min(kv.Value, m);
            int size = Math.Max(a.Count, b.Count);
            return size == 0 ? 0 : (double)common / size;
        }

        // ------------------------------------------------------------------ 4. The pilot test

        private void SkillTest(List<SolvedDeck> field, List<int> tested, double[] weight, int n)
        {
            var jobs = new List<Job>();
            foreach (int i in tested)
                for (int j = 0; j < n; j++)
                {
                    if (j == i) continue;
                    for (int g = 0; g < settings.GamesPerMatchup; g++)
                    {
                        // The same games as the round robin (seeds and seats), with deck i played carelessly.
                        int a = Math.Min(i, j), b = Math.Max(i, j);
                        int seatOfI = i == a ? g % 2 : 1 - g % 2;
                        jobs.Add(new Job { A = i, B = j, DeckA = field[i].Cards, DeckB = field[j].Cards, SeatA = seatOfI, Seed = PairSeed(a, b, g), CarelessA = true });
                    }
                }
            Stage("The pilot test: the " + tested.Count + " strongest decks played carelessly", jobs.Count);
            var outcomes = RunJobs(jobs);
            if (cancel) return;
            foreach (int i in tested)
            {
                double sum = 0, total = 0;
                for (int k = 0; k < jobs.Count; k++)
                {
                    if (jobs[k].A != i || outcomes[k] == null) continue;
                    double w = weight[jobs[k].B];
                    sum += w * outcomes[k].ScoreA;
                    total += w;
                }
                var d = field[i];
                d.SkillTested = total > 0;
                d.CarelessRate = total > 0 ? sum / total : -1;
                d.SkillGap = total > 0 ? d.Power - d.CarelessRate : 0;
            }
        }

        // ------------------------------------------------------------------ 5. Tuning

        private void Tune(List<SolvedDeck> field, int i, List<int> byWeight, double[] weight, double[,] rate, int n)
        {
            var deck = field[i];
            var opponents = byWeight.Where(j => j != i).Take(settings.TuneOpponents).ToList();
            if (opponents.Count == 0) return;
            int g = Math.Max(2, settings.GamesPerMatchup);
            int seed0 = settings.Seed * 7919 + i * 104729 + 0x51A7;
            var current = new List<CardDef>(deck.Cards);
            var baseline = PlayAgainst(current, field, opponents, g, seed0, "Tuning " + deck.Name + ": the list as it is");
            if (baseline == null) return;
            var advisor = new DeckAdvisor(db, format, library, brain);
            for (int round = 0; round < settings.TuneRounds && !cancel; round++)
            {
                var tries = Candidates(advisor, deck, current, field, opponents, rate, i);
                if (tries.Count == 0) break;
                double best = 0;
                List<CardDef> bestDeck = null;
                double[] bestScores = null;
                string bestLabel = null;
                double bestGain = 0, bestSe = 0;
                for (int t = 0; t < tries.Count && !cancel; t++)
                {
                    var trial = tries[t];
                    var scores = PlayAgainst(trial.Value, field, opponents, g, seed0, "Tuning " + deck.Name + ": trying " + trial.Key + " (" + (t + 1) + " of " + tries.Count + ", round " + (round + 1) + ")");
                    if (scores == null) continue;
                    deck.ChangesTried++;
                    double gain, se;
                    PairedGain(baseline, scores, opponents, weight, g, out gain, out se);
                    if (gain >= MinGain && gain >= MinSureness * se && gain > best)
                    {
                        best = gain;
                        bestDeck = trial.Value;
                        bestScores = scores;
                        bestLabel = trial.Key;
                        bestGain = gain;
                        bestSe = se;
                    }
                }
                if (bestDeck == null)
                {
                    Note(deck.Name + ": none of the " + tries.Count + " swaps tried won clearly more games; the list stays.");
                    break;
                }
                // The best of several tries is partly luck, so it plays a fresh set of games too and has to come out ahead there.
                int fresh = seed0 + (round + 1) * 15485863;
                var oldFresh = PlayAgainst(current, field, opponents, g, fresh, "Tuning " + deck.Name + ": checking " + bestLabel + " on new games (the list as it was)");
                var newFresh = oldFresh == null ? null : PlayAgainst(bestDeck, field, opponents, g, fresh, "Tuning " + deck.Name + ": checking " + bestLabel + " on new games (with the change)");
                if (newFresh == null) break;
                double again, againSe;
                PairedGain(oldFresh, newFresh, opponents, weight, g, out again, out againSe);
                if (again <= 0)
                {
                    Note(deck.Name + ": " + bestLabel + " didn't hold up on new games (" + Signed(again) + " points); the list stays.");
                    break;
                }
                bestGain = (bestGain + again) / 2;
                bestSe = Math.Sqrt(bestSe * bestSe + againSe * againSe) / 2;
                current = bestDeck;
                baseline = bestScores;
                deck.Changes.Add(bestLabel + " (won " + Pct(bestGain) + " more of the same games, ± " + Pct(bestSe) + ", and held up on new games)");
                Note(deck.Name + ": kept " + bestLabel + ".");
            }
            if (deck.Changes.Count == 0) return;
            deck.Cards = current;
            // The tuned list's numbers: its tuning games against the opponents it played again, the old results against the rest.
            var row = new double[n];
            for (int j = 0; j < n; j++) row[j] = rate[i, j];
            for (int k = 0; k < opponents.Count; k++)
            {
                double sum = 0;
                int played = 0;
                for (int gi = 0; gi < g; gi++)
                {
                    double v = baseline[k * g + gi];
                    if (double.IsNaN(v)) continue;
                    sum += v;
                    played++;
                }
                if (played == 0) continue;
                int j = opponents[k];
                row[j] = sum / played;
                var m = deck.Matchups.FirstOrDefault(x => x.Opponent == field[j].Name);
                if (m != null)
                {
                    m.WinRate = row[j];
                    m.Games = played;
                }
            }
            double before = deck.Power;
            deck.Power = RowAgainst(row, weight, i);
            deck.VsEveryone = RowAgainst(row, null, i);
            if (deck.SkillTested) deck.CarelessRate = Math.Max(0, deck.CarelessRate + (deck.Power - before));
            Worst(deck);
        }

        /// <summary>The swaps worth trying: the advisor's suggestions one at a time, all together, and two against the worst matchup.</summary>
        private List<KeyValuePair<string, List<CardDef>>> Candidates(DeckAdvisor advisor, SolvedDeck deck, List<CardDef> current, List<SolvedDeck> field, List<int> opponents, double[,] rate, int i)
        {
            var list = new List<KeyValuePair<string, List<CardDef>>>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var changes = new List<DeckChange>();
            try
            {
                var advice = advisor.SuggestChanges(deck.Name, current, 4);
                if (advice != null && advice.Error == null) changes.AddRange(advice.Changes);
                int worst = opponents.OrderBy(j => rate[i, j]).First();
                var counter = advisor.Counter(deck.Name, current, field[worst].Name, field[worst].Cards, 2);
                if (counter != null && counter.Error == null) changes.AddRange(counter.Changes);
            }
            catch (Exception)
            {
                // the advisor couldn't suggest anything for this list
            }
            foreach (var c in changes)
            {
                var cards = Apply(current, new[] { c });
                if (cards == null || !seen.Add(c.Label)) continue;
                list.Add(new KeyValuePair<string, List<CardDef>>(c.Label, cards));
            }
            if (changes.Count > 1)
            {
                var all = Apply(current, changes);
                if (all != null) list.Add(new KeyValuePair<string, List<CardDef>>(string.Join(", ", changes.Select(c => c.Label)), all));
            }
            return list;
        }

        /// <summary>The list with the changes made, or null when it isn't a legal deck of the same size afterwards.</summary>
        public List<CardDef> Apply(List<CardDef> deck, IEnumerable<DeckChange> changes)
        {
            var cards = new List<CardDef>(deck);
            foreach (var c in changes)
            {
                for (int k = 0; k < c.Count; k++)
                {
                    if (c.Cut != null)
                    {
                        int at = cards.FindIndex(d => c.Cut.IsPokemon ? d.BaseKey == c.Cut.BaseKey : d.Name == c.Cut.Name);
                        if (at < 0) return null;
                        cards.RemoveAt(at);
                    }
                    if (c.Add != null) cards.Add(c.Add);
                }
            }
            if (cards.Count != deck.Count || Decklist.Validate(cards, format).Count > 0) return null;
            return cards;
        }

        /// <summary>A list's scores against each opponent (g games each, opponent by opponent), or null when stopped.</summary>
        private double[] PlayAgainst(List<CardDef> cards, List<SolvedDeck> field, List<int> opponents, int g, int seed0, string stage)
        {
            var jobs = new List<Job>();
            for (int k = 0; k < opponents.Count; k++)
                for (int gi = 0; gi < g; gi++)
                    jobs.Add(new Job { A = -1, B = opponents[k], DeckA = cards, DeckB = field[opponents[k]].Cards, SeatA = gi % 2, Seed = seed0 + opponents[k] * 1009 + gi });
            Stage(stage, jobs.Count);
            var outcomes = RunJobs(jobs);
            if (cancel) return null;
            var scores = new double[jobs.Count];
            for (int k = 0; k < jobs.Count; k++) scores[k] = outcomes[k] == null ? double.NaN : outcomes[k].ScoreA;
            return scores;
        }

        /// <summary>How much more of the same games the new list wins (weighted by the field), and the standard error of that.</summary>
        public static void PairedGain(double[] before, double[] after, List<int> opponents, double[] weight, int g, out double gain, out double se)
        {
            double sumW = 0, sum = 0, sumSq = 0;
            int pairs = 0;
            for (int k = 0; k < opponents.Count; k++)
            {
                double w = weight[opponents[k]];
                for (int gi = 0; gi < g; gi++)
                {
                    int at = k * g + gi;
                    if (at >= before.Length || at >= after.Length || double.IsNaN(before[at]) || double.IsNaN(after[at])) continue;
                    double diff = after[at] - before[at];
                    sum += w * diff;
                    sumSq += w * diff * diff;
                    sumW += w;
                    pairs++;
                }
            }
            if (sumW <= 0 || pairs < 2)
            {
                gain = 0;
                se = 1;
                return;
            }
            gain = sum / sumW;
            double variance = Math.Max(0, sumSq / sumW - gain * gain);
            se = Math.Sqrt(variance / pairs);
        }

        // ------------------------------------------------------------------ Summary

        private void Summarize(SolveResult result, List<SolvedDeck> field)
        {
            var p = result.Pick;
            string style = settings.Pilot == PilotStyle.TakesSkill ? " that rewards skill" : settings.Pilot == PilotStyle.Easier ? " that's easier to pilot" : "";
            result.Notes.Add("Its pick" + style + ": " + p.Name + " — " + Pct(p.Power) + " against the field it expects.");
            if (settings.Pilot != PilotStyle.Either && !field.Any(x => x.SkillTested))
                result.Notes.Add("The pilot test didn't finish, so the pick doesn't account for the pilot style.");
            result.Notes.Add(result.GamesPlayed + " games played by " + PlayedBy + ", which only sees what a player at the table sees.");
            result.Notes.Add("Each matchup is " + settings.GamesPerMatchup + " games, so a single matchup can be off by 10–15 points; the averages over the field are steadier.");
        }

        private static string Signed(double x)
        {
            return (x >= 0 ? "+" : "") + Math.Round(x * 100);
        }

        public static string Pct(double x)
        {
            return Math.Round(x * 100) + "%";
        }

        // ------------------------------------------------------------------ Games

        private sealed class Job
        {
            public int A, B;
            public List<CardDef> DeckA, DeckB;
            public int SeatA;
            public int Seed;
            public bool CarelessA;
        }

        private sealed class Outcome
        {
            /// <summary>1 win for deck A, 0.5 draw, 0 loss.</summary>
            public double ScoreA;
            public int PrizesA, PrizesB, MulligansA, MulligansB;
        }

        private int PairSeed(int a, int b, int g)
        {
            return (settings.Seed * 31 + a * 7907 + b * 1009 + g) & 0x0FFFFFFF;
        }

        /// <summary>Plays the games on the solver's threads; null for a game that hit an error (or wasn't played after a stop).</summary>
        private Outcome[] RunJobs(List<Job> jobs)
        {
            var outcomes = new Outcome[jobs.Count];
            int next = -1;
            int threads = Math.Max(1, Math.Min(settings.Threads, jobs.Count));
            ThreadStart work = () =>
            {
                while (!cancel)
                {
                    int k = Interlocked.Increment(ref next);
                    if (k >= jobs.Count) return;
                    var started = DateTime.UtcNow;
                    outcomes[k] = Play(jobs[k]);
                    lock (gate) status.Done++;
                    WorkThrottle.Rest(DateTime.UtcNow - started, () => cancel); // the battery saver
                }
            };
            if (threads == 1)
            {
                work();
                return outcomes;
            }
            var pool = new List<Thread>();
            for (int t = 0; t < threads; t++)
            {
                var th = new Thread(work) { IsBackground = true, Name = "Format solver " + t };
                pool.Add(th);
                th.Start();
            }
            foreach (var th in pool) th.Join();
            return outcomes;
        }

        private Outcome Play(Job job)
        {
            try
            {
                int seatA = job.SeatA;
                var agentA = MakeAgent(seatA, job.Seed * 2 + 1, job.DeckA);
                if (job.CarelessA) agentA = new CarelessPilot(agentA, settings.CarelessRate, job.Seed ^ 0x6CA7E1E5);
                var agentB = MakeAgent(1 - seatA, job.Seed * 2 + 2, job.DeckB);
                var engine = new GameEngine(scripts, seatA == 0 ? agentA : agentB, seatA == 0 ? agentB : agentA) { CheckInvariants = false };
                engine.CardsPerPlayer = job.DeckA.Count == job.DeckB.Count ? job.DeckA.Count : 0;
                var res = seatA == 0 ? engine.Run(job.DeckA, job.DeckB, job.Seed) : engine.Run(job.DeckB, job.DeckA, job.Seed);
                Interlocked.Increment(ref gamesPlayed);
                return new Outcome
                {
                    ScoreA = res.Winner < 0 ? 0.5 : res.Winner == seatA ? 1 : 0,
                    PrizesA = engine.PrizesTaken(seatA), PrizesB = engine.PrizesTaken(1 - seatA),
                    MulligansA = engine.State.Players[seatA].Mulligans, MulligansB = engine.State.Players[1 - seatA].Mulligans
                };
            }
            catch (Exception e)
            {
                lock (gate)
                {
                    status.Errors++;
                    status.LastError = "seed " + job.Seed + ": " + e.GetType().Name + ": " + e.Message;
                }
                return null;
            }
        }

        private IPlayerAgent MakeAgent(int seat, int seed, List<CardDef> deck)
        {
            var factory = AgentFactory;
            return factory != null ? factory(seat, seed, deck) : new HeuristicAgent(seed);
        }
    }

    /// <summary>
    /// A less careful player, for the pilot test: on a share of main actions with a real choice it does something at random
    /// (any legal play, ending the turn included); otherwise it plays as the player it wraps. Sees only what that player sees.
    /// </summary>
    public sealed class CarelessPilot : IPlayerAgent, IGameObserver
    {
        private readonly IPlayerAgent inner;
        private readonly double rate;
        private readonly Random rng;
        public int RandomMoves;

        public CarelessPilot(IPlayerAgent inner, double rate, int seed)
        {
            this.inner = inner;
            this.rate = rate;
            rng = new Random(seed);
        }

        public List<int> Decide(DecisionRequest r)
        {
            if (r.Kind == DecisionKind.MainAction && r.Options.Count > 1 && rng.NextDouble() < rate)
            {
                RandomMoves++;
                return new List<int> { rng.Next(r.Options.Count) };
            }
            return inner.Decide(r);
        }

        public void OnEvent(GameEngine engine, GameEvent ev)
        {
            if (inner is IGameObserver watcher) watcher.OnEvent(engine, ev);
        }
    }
}
