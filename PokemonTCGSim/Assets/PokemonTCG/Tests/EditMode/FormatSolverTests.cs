using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PokemonTCG.AI;
using PokemonTCG.Core;

namespace PokemonTCG.Tests
{
    /// <summary>v179: the format solver's sums: the field it expects, alike decks, swaps the games back up, the pilot styles.</summary>
    public class FormatSolverTests
    {
        private static double[,] Matrix(double[][] rows)
        {
            int n = rows.Length;
            var m = new double[n, n];
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    m[i, j] = rows[i][j];
            return m;
        }

        [Test]
        public void RockPaperScissorsSettlesOnAThirdEach()
        {
            var rate = Matrix(new[]
            {
                new[] { 0.5, 0.8, 0.2 },
                new[] { 0.2, 0.5, 0.8 },
                new[] { 0.8, 0.2, 0.5 }
            });
            var share = FormatSolver.Equilibrium(rate, 3);
            foreach (var s in share) Assert.AreEqual(1.0 / 3, s, 0.05);
            Assert.AreEqual(1.0, share.Sum(), 1e-9);
        }

        [Test]
        public void ADeckThatBeatsEverythingIsTheWholeField()
        {
            var rate = Matrix(new[]
            {
                new[] { 0.5, 0.7, 0.9 },
                new[] { 0.3, 0.5, 0.6 },
                new[] { 0.1, 0.4, 0.5 }
            });
            var share = FormatSolver.Equilibrium(rate, 3);
            Assert.Greater(share[0], 0.95);
        }

        [Test]
        public void ADeckNobodyShouldPlayIsLeftOutOfTheField()
        {
            // B and C beat each other half the time; A loses to both.
            var rate = Matrix(new[]
            {
                new[] { 0.5, 0.2, 0.3 },
                new[] { 0.8, 0.5, 0.5 },
                new[] { 0.7, 0.5, 0.5 }
            });
            var share = FormatSolver.Equilibrium(rate, 3);
            Assert.AreEqual(0, share[0], 1e-9);
        }

        private static CardDef Card(string name)
        {
            return new CardDef { Key = name, Name = name, Kind = CardKind.Trainer };
        }

        private static List<CardDef> Deck(params (string name, int copies)[] cards)
        {
            var list = new List<CardDef>();
            foreach (var c in cards)
                for (int k = 0; k < c.copies; k++) list.Add(Card(c.name));
            return list;
        }

        [Test]
        public void TheSameListIsTheSameDeckAndOneSwapIsStillAlike()
        {
            var a = Deck(("A", 20), ("B", 20), ("C", 20));
            var b = Deck(("A", 20), ("B", 20), ("C", 18), ("D", 2));
            var c = Deck(("X", 30), ("Y", 30));
            Assert.AreEqual(1.0, FormatSolver.Overlap(a, a), 1e-9);
            Assert.AreEqual(58.0 / 60, FormatSolver.Overlap(a, b), 1e-9);
            Assert.GreaterOrEqual(FormatSolver.Overlap(a, b), FormatSolver.SameDeck);
            Assert.AreEqual(0, FormatSolver.Overlap(a, c), 1e-9);
        }

        [Test]
        public void ASwapCountsOnlyWhenTheSameGamesGoClearlyBetter()
        {
            var opponents = new List<int> { 0, 1 };
            var weight = new[] { 0.5, 0.5 };
            var before = new double[] { 0, 0, 1, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 1, 0, 1, 0, 0, 1 };
            double gain, se;
            FormatSolver.PairedGain(before, (double[])before.Clone(), opponents, weight, 10, out gain, out se);
            Assert.AreEqual(0, gain, 1e-9, "the same results: no gain");

            var better = (double[])before.Clone();
            for (int k = 0; k < better.Length; k += 3) better[k] = 1; // wins 6 more of the 20 games, loses none it won
            FormatSolver.PairedGain(before, better, opponents, weight, 10, out gain, out se);
            Assert.Greater(gain, FormatSolver.MinGain);
            Assert.Greater(gain, FormatSolver.MinSureness * se, "clear of the noise");

            var swings = (double[])before.Clone();
            swings[0] = 1;
            swings[2] = 0; // one game better, one worse
            FormatSolver.PairedGain(before, swings, opponents, weight, 10, out gain, out se);
            Assert.AreEqual(0, gain, 1e-9);
        }

        [Test]
        public void GamesThatHitAnErrorAreLeftOutOfTheComparison()
        {
            var opponents = new List<int> { 0 };
            var weight = new[] { 1.0 };
            var before = new[] { 0.0, 0.0, 0.0, double.NaN };
            var after = new[] { 1.0, 1.0, 1.0, 0.0 };
            double gain, se;
            FormatSolver.PairedGain(before, after, opponents, weight, 4, out gain, out se);
            Assert.AreEqual(1.0, gain, 1e-9);
        }

        private static SolvedDeck Measured(string name, double power, double gap, double worst = 0.45)
        {
            return new SolvedDeck { Name = name, Power = power, SkillTested = true, SkillGap = gap, CarelessRate = power - gap, WorstWinRate = worst, WorstOpponent = "x" };
        }

        private static double Score(PilotStyle style, SolvedDeck d, List<SolvedDeck> field)
        {
            var solver = new FormatSolver(null, DeckFormat.Standard, null, null, null, new SolverSettings { Pilot = style });
            return solver.ScoreFor(d, field);
        }

        [Test]
        public void ThePilotStyleDecidesBetweenDecksThatAreAsStrong()
        {
            var demanding = Measured("demanding", 0.6, 0.3);
            var forgiving = Measured("forgiving", 0.6, 0.05);
            var field = new List<SolvedDeck> { demanding, forgiving };
            Assert.AreEqual(Score(PilotStyle.Either, demanding, field), Score(PilotStyle.Either, forgiving, field), 1e-9);
            Assert.Greater(Score(PilotStyle.TakesSkill, demanding, field), Score(PilotStyle.TakesSkill, forgiving, field));
            Assert.Greater(Score(PilotStyle.Easier, forgiving, field), Score(PilotStyle.Easier, demanding, field));
        }

        [Test]
        public void AMuchStrongerDeckStillWinsWhateverThePilotStyle()
        {
            var strong = Measured("strong", 0.75, 0.3);
            var weak = Measured("weak", 0.45, 0.05);
            var field = new List<SolvedDeck> { strong, weak };
            Assert.Greater(Score(PilotStyle.Easier, strong, field), Score(PilotStyle.Easier, weak, field), "it still wins more even played carelessly (45% vs 40%)");
        }

        [Test]
        public void ADeckThatFoldsToAMatchupScoresLower()
        {
            var even = Measured("even", 0.6, 0.1, 0.45);
            var folds = Measured("folds", 0.6, 0.1, 0.1);
            var field = new List<SolvedDeck> { even, folds };
            Assert.Greater(Score(PilotStyle.Either, even, field), Score(PilotStyle.Either, folds, field));
        }

        [Test]
        public void ADeckThatBricksMoreScoresLower()
        {
            var steady = Measured("steady", 0.6, 0.1);
            var bricky = Measured("bricky", 0.6, 0.1);
            bricky.Bricks = 0.3;
            var field = new List<SolvedDeck> { steady, bricky };
            Assert.Greater(Score(PilotStyle.Either, steady, field), Score(PilotStyle.Either, bricky, field));
        }

        [Test]
        public void WithAPilotStyleTheDecksThatWerentPilotTestedComeLast()
        {
            var tested = Measured("tested", 0.5, 0.1);
            var untested = new SolvedDeck { Name = "untested", Power = 0.7, WorstWinRate = 0.5 };
            var field = new List<SolvedDeck> { tested, untested };
            Assert.Greater(Score(PilotStyle.TakesSkill, tested, field), Score(PilotStyle.TakesSkill, untested, field));
            Assert.Greater(Score(PilotStyle.Either, untested, field), Score(PilotStyle.Either, tested, field), "with no style, the stronger deck");
        }

        private sealed class Fixed : IPlayerAgent, IGameObserver
        {
            public int Asked, Events;

            public List<int> Decide(DecisionRequest r)
            {
                Asked++;
                return new List<int> { 0 };
            }

            public void OnEvent(GameEngine engine, GameEvent ev)
            {
                Events++;
            }
        }

        private static DecisionRequest Main(int options)
        {
            var r = new DecisionRequest { Kind = DecisionKind.MainAction };
            for (int i = 0; i < options; i++) r.Options.Add(new DecisionOption { Label = "option " + i });
            return r;
        }

        [Test]
        public void TheCarelessPilotPlaysAtRandomOnlySometimesAndOnlyInMainActions()
        {
            var inner = new Fixed();
            var never = new CarelessPilot(inner, 0, 1);
            for (int i = 0; i < 50; i++) Assert.AreEqual(0, never.Decide(Main(5))[0]);
            Assert.AreEqual(50, inner.Asked);

            var always = new CarelessPilot(new Fixed(), 1, 2);
            var picks = new HashSet<int>();
            for (int i = 0; i < 200; i++) picks.Add(always.Decide(Main(5))[0]);
            Assert.AreEqual(5, picks.Count, "any of the options");

            var other = new Fixed();
            var choosing = new CarelessPilot(other, 1, 3);
            var pick = new DecisionRequest { Kind = DecisionKind.ChooseCards };
            pick.Options.Add(new DecisionOption());
            pick.Options.Add(new DecisionOption());
            choosing.Decide(pick);
            Assert.AreEqual(1, other.Asked, "card choices are still the player's own");

            var quarter = new CarelessPilot(new Fixed(), 0.25, 4);
            for (int i = 0; i < 2000; i++) quarter.Decide(Main(3));
            Assert.AreEqual(500, quarter.RandomMoves, 60);
        }

        [Test]
        public void TheCarelessPilotPassesTheGameOnToThePlayerItWraps()
        {
            var inner = new Fixed();
            var pilot = new CarelessPilot(inner, 0.5, 5);
            pilot.OnEvent(null, null);
            pilot.OnEvent(null, null);
            Assert.AreEqual(2, inner.Events, "the Neural AI's memory still follows the game");
        }

        [Test]
        public void EffortTakesMoreGamesAndDecks()
        {
            var quick = SolverSettings.ForEffort(0);
            var normal = SolverSettings.ForEffort(1);
            var thorough = SolverSettings.ForEffort(2);
            Assert.Less(quick.GamesPerMatchup, normal.GamesPerMatchup);
            Assert.Less(normal.GamesPerMatchup, thorough.GamesPerMatchup);
            Assert.Less(quick.MaxLibraryDecks, thorough.MaxLibraryDecks);
            Assert.Less(quick.TuneRounds, thorough.TuneRounds);
        }
    }
}
