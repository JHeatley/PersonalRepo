using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PokemonTCG.AI;
using PokemonTCG.Cards;
using PokemonTCG.Core;
using PokemonTCG.Presentation;

namespace PokemonTCG.Tests
{
    /// <summary>v179: Solve the format with real decks and games: a legal pick, and players who only see their own side.</summary>
    public class FormatSolverGameTests : ScenarioTestBase
    {
        private List<AdvisorDeck> Library(DeckFormat format, int max)
        {
            var list = new List<AdvisorDeck>();
            foreach (var record in DeckLibrary.LoadAll())
            {
                var problems = new List<string>();
                var cards = DeckLibrary.Build(db, record, problems);
                if (cards.Count == 60 && problems.Count == 0 && Decklist.Validate(cards, format).Count == 0) list.Add(new AdvisorDeck(record.Name, cards));
                if (list.Count >= max) break;
            }
            return list;
        }

        private static SolverSettings Small(PilotStyle pilot)
        {
            return new SolverSettings
            {
                GamesPerMatchup = 2, MaxLibraryDecks = 4, NewDecks = 1, SkillTested = 2, Finalists = 1, TuneRounds = 1, TuneOpponents = 2,
                Threads = 1, Seed = 11, Pilot = pilot
            };
        }

        [Test]
        public void ASmallSolveGivesALegalPickAndRanksEveryDeck()
        {
            var library = Library(DeckFormat.Standard, 4);
            Assume.That(library.Count, Is.GreaterThanOrEqualTo(3), "needs a few Standard decks in the library");
            var solver = new FormatSolver(db, DeckFormat.Standard, library, null, StandardCards.CreateRegistry(), Small(PilotStyle.TakesSkill));
            var result = solver.RunBlocking();
            Assert.IsNull(result.Error, result.Error);
            Assert.IsNotNull(result.Pick);
            Assert.GreaterOrEqual(result.Ranked.Count, 4, "the library's decks and at least one the AI built");
            foreach (var d in result.Ranked)
            {
                Assert.AreEqual(60, d.Cards.Count, d.Name);
                CollectionAssert.IsEmpty(Decklist.Validate(d.Cards, DeckFormat.Standard), d.Name);
                Assert.That(d.Power, Is.InRange(0.0, 1.0));
                Assert.IsFalse(string.IsNullOrEmpty(d.Text));
            }
            Assert.IsTrue(result.Pick.SkillTested, "with a pilot style, the pick is one that was pilot-tested");
            Assert.AreEqual(1.0, result.Ranked.Sum(d => d.FieldShare), 1e-6);
            for (int i = 1; i < result.Ranked.Count; i++) Assert.GreaterOrEqual(result.Ranked[i - 1].Score, result.Ranked[i].Score);
            Assert.Greater(result.GamesPlayed, 0);

            var errors = new List<string>();
            var loaded = Decklist.Expand(Decklist.Parse(result.Pick.Text, db, errors));
            CollectionAssert.IsEmpty(errors);
            Assert.AreEqual(DeckFormat.Standard, Decklist.ReadFormat(result.Pick.Text));
            CollectionAssert.AreEquivalent(result.Pick.Cards.Select(c => c.Key).ToList(), loaded.Select(c => c.Key).ToList());
        }

        /// <summary>Wraps the classic bot and checks each thing it's asked: its own seat's view, and none of the other side's hidden cards.</summary>
        private sealed class Watched : IPlayerAgent
        {
            private readonly IPlayerAgent inner;
            private readonly int seat;
            public readonly List<string> Problems;

            public Watched(IPlayerAgent inner, int seat, List<string> problems)
            {
                this.inner = inner;
                this.seat = seat;
                Problems = problems;
            }

            public List<int> Decide(DecisionRequest r)
            {
                var v = r.View;
                lock (Problems)
                {
                    if (r.Player != seat) Problems.Add("asked for seat " + r.Player + " but plays seat " + seat);
                    if (v != null)
                    {
                        if (v.Viewer != seat) Problems.Add("saw the board as seat " + v.Viewer);
                        var them = v.Opponent;
                        if (!them.HandFaceUp && them.Hand.Count > 0) Problems.Add("saw " + them.Hand.Count + " of the opponent's hand");
                    }
                }
                return inner.Decide(r);
            }
        }

        [Test]
        public void TheSolversPlayersOnlySeeTheirOwnSide()
        {
            var library = Library(DeckFormat.Standard, 3);
            Assume.That(library.Count, Is.GreaterThanOrEqualTo(2));
            var settings = Small(PilotStyle.Either);
            settings.NewDecks = 0;
            settings.MaxLibraryDecks = 3;
            var problems = new List<string>();
            var solver = new FormatSolver(db, DeckFormat.Standard, library, null, StandardCards.CreateRegistry(), settings)
            {
                AgentFactory = (seat, seed, deck) => new Watched(new HeuristicAgent(seed), seat, problems)
            };
            var result = solver.RunBlocking();
            Assert.IsNull(result.Error, result.Error);
            Assert.Greater(result.GamesPlayed, 0);
            CollectionAssert.IsEmpty(problems.Distinct().Take(5).ToList());
        }
    }
}
