using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PokemonTCG.AI;
using PokemonTCG.Core;

namespace PokemonTCG.Tests
{
    /// <summary>
    /// v178: the Neural AI learning gradually: from its own real games (a small step each), what it remembers from them
    /// (ExperienceMemory: lessons trusted only once enough games agree, fading otherwise), the beginner start and its skill
    /// history, and taking in background training's network with your games learned again on top. Made-up decisions only (no
    /// cards), so these run anywhere.
    /// </summary>
    public class GradualLearningTests
    {
        /// <summary>A decision with three options (no cards: row 0 everywhere), a little different for each seed.</summary>
        private static PolicyInput Decision(int seed)
        {
            var x = new PolicyInput();
            var rng = new Random(seed);
            for (int i = 0; i < x.Globals.Length; i++) x.Globals[i] = (float)rng.NextDouble();
            for (int i = 0; i < x.TurnFeats.Length; i++) x.TurnFeats[i] = (float)(rng.NextDouble() * 0.5);
            x.SetOptions(3);
            x.OptKind[0] = PolicyKinds.Option("bench");
            x.OptKind[1] = PolicyKinds.Option("attack");
            x.OptKind[2] = PolicyKinds.Option("end");
            for (int i = 0; i < x.OptFeat.Length; i++) x.OptFeat[i] = (float)rng.NextDouble();
            return x;
        }

        private static double Prob(PolicyNet net, PolicyInput x, int action)
        {
            float value;
            return PolicyNet.Softmax(net.Evaluate(x, out value))[action];
        }

        /// <summary>One move of a game, as the agent keeps it in a real game (with what kind of move it was).</summary>
        private static PolicyStep Step(PolicyNet net, PolicyInput x, int action, string verb, string card, int phase)
        {
            float value;
            var p = PolicyNet.Softmax(net.Evaluate(x, out value));
            return new PolicyStep { Input = x, Action = action, LogP = (float)Math.Log(p[action]), Value = value, Verb = verb, Card = card, Phase = phase };
        }

        private static PolicyNet Fresh()
        {
            var net = new PolicyNet();
            net.Reset();
            net.Origin = "test";
            return net;
        }

        [Test]
        public void ALessonIsTrustedOnlyOnceSeveralGamesAgree()
        {
            var net = Fresh();
            var memory = new ExperienceMemory();
            var x = Decision(1);
            ExperienceMemory.Lesson Bench() { return memory.Lessons().FirstOrDefault(l => l.Verb == "bench" && l.Card == "Lumineon V"); }
            // Benching Lumineon V early goes badly, game after game (with a little noise in how badly).
            for (int g = 0; g < 4; g++)
            {
                memory.Remember("Garchomp", new[] { Step(net, x, 0, "bench", "Lumineon V", 0) }, new[] { -0.5f - 0.05f * g });
                Assert.IsFalse(memory.IsTrusted(Bench()), "not trusted after " + (g + 1) + " games (it may have been luck)");
            }
            for (int g = 0; g < 4; g++) memory.Remember("Garchomp", new[] { Step(net, x, 0, "bench", "Lumineon V", 0) }, new[] { -0.45f - 0.05f * g });
            var lesson = Bench();
            Assert.IsTrue(memory.IsTrusted(lesson), "8 games that agree: trusted");
            Assert.Less(lesson.Mean, 0, "it was punished");
            Assert.AreEqual(1, memory.TrustedCount);
            var practise = memory.ToRehearse("Garchomp");
            Assert.AreEqual(memory.MomentsPerLesson, practise.Count, "its latest moments are practised");
            Assert.IsTrue(practise.All(m => m.Value < 0), "away from the move");
        }

        [Test]
        public void GamesThatDisagreeDontMakeALesson()
        {
            var net = Fresh();
            var memory = new ExperienceMemory();
            var x = Decision(2);
            for (int g = 0; g < 12; g++)
                memory.Remember("Garchomp", new[] { Step(net, x, 1, "attack", "Dragapult ex", 2) }, new[] { g % 2 == 0 ? 0.6f : -0.5f });
            var lesson = memory.Lessons().Single();
            Assert.IsFalse(memory.IsTrusted(lesson), "half the games say it worked, half that it didn't: no lesson");
            Assert.AreEqual(0, memory.ToRehearse("Garchomp").Count);
        }

        [Test]
        public void ALessonLaterGamesDontBackUpFadesAndIsForgotten()
        {
            var net = Fresh();
            var memory = new ExperienceMemory();
            var x = Decision(3);
            memory.Remember("Garchomp", new[] { Step(net, x, 2, "end", null, 1) }, new[] { 0.8f });
            Assert.AreEqual(1, memory.Count);
            for (int g = 0; g < 40; g++) memory.Remember("Garchomp", new PolicyStep[0], new float[0]);
            Assert.AreEqual(0, memory.Count, "seen once, then never again in 40 games: forgotten");
            Assert.AreEqual(1, memory.Forgotten);

            // A trusted lesson that later games contradict loses its trust.
            var y = Decision(4);
            for (int g = 0; g < 8; g++) memory.Remember("Garchomp", new[] { Step(net, y, 0, "play", "Boss's Orders", 0) }, new[] { 0.5f + 0.02f * g });
            Assert.IsTrue(memory.IsTrusted(memory.Lessons().Single()));
            for (int g = 0; g < 8; g++) memory.Remember("Garchomp", new[] { Step(net, y, 0, "play", "Boss's Orders", 0) }, new[] { -0.5f - 0.02f * g });
            Assert.IsFalse(memory.IsTrusted(memory.Lessons().Single()), "later games say the opposite: no longer trusted");
        }

        [Test]
        public void OnlyTheMovesThatSwungTheGameAreKept()
        {
            var net = Fresh();
            var memory = new ExperienceMemory();
            var steps = new List<PolicyStep>();
            var credit = new List<float>();
            for (int i = 0; i < 30; i++)
            {
                steps.Add(Step(net, Decision(100 + i), 0, "play", "Card " + i, 1));
                credit.Add(i == 7 ? 0.9f : 0.01f); // one decision mattered
            }
            steps.Add(Step(net, Decision(200), 0, null, null, 1)); // not a move worth a lesson (a coin flip, say)
            credit.Add(-2f);
            memory.Remember("Garchomp", steps, credit);
            var kept = memory.Lessons();
            Assert.AreEqual(1, kept.Count, "only the decision that swung the game");
            Assert.AreEqual("Card 7", kept[0].Card);
        }

        [Test]
        public void TheMemoryIsSavedWithItsCardsByKey()
        {
            var net = Fresh();
            var a = new CardDef { Key = "TST-1", Name = "Alpha" };
            var b = new CardDef { Key = "TST-2", Name = "Beta" };
            int ra = net.RowOf(a), rb = net.RowOf(b);
            var x = Decision(5);
            x.SlotCard[0] = ra;
            x.OptCard[1] = rb;
            x.Bags[PolicyInput.BagHand] = new[] { ra, rb, rb };
            var memory = new ExperienceMemory();
            for (int g = 0; g < 3; g++) memory.Remember("Garchomp", new[] { Step(net, x, 1, "attack", "Alpha", 2) }, new[] { 0.7f });
            double seen = memory.Lessons().Single().Seen;
            var bytes = memory.ToBytes(net);

            // Another network that numbered the cards the other way round (as one trained elsewhere may).
            var other = Fresh();
            int ob = other.RowOf(b), oa = other.RowOf(a);
            Assert.AreNotEqual(ra, oa);
            var loaded = new ExperienceMemory();
            Assert.IsTrue(loaded.FromBytes(bytes, other));
            var lesson = loaded.Lessons().Single();
            Assert.AreEqual("Garchomp", lesson.Opponent);
            Assert.AreEqual(3, lesson.Moments.Count);
            Assert.AreEqual(seen, lesson.Seen, 1e-9);
            var m = lesson.Moments[0];
            Assert.AreEqual(oa, m.Input.SlotCard[0], "the same card, in the other network's numbering");
            Assert.AreEqual(ob, m.Input.OptCard[1]);
            CollectionAssert.AreEqual(new[] { oa, ob, ob }, m.Input.Bags[PolicyInput.BagHand]);
            CollectionAssert.AreEqual(x.Globals, m.Input.Globals);
            CollectionAssert.AreEqual(x.OptFeat, m.Input.OptFeat);
            Assert.IsFalse(new ExperienceMemory().FromBytes(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, other), "not a memory file");
        }

        [Test]
        public void RemappingMakesACopy()
        {
            var net = Fresh();
            var a = new CardDef { Key = "TST-1", Name = "Alpha" };
            var b = new CardDef { Key = "TST-2", Name = "Beta" };
            int ra = net.RowOf(a);
            net.RowOf(b);
            var x = Decision(6);
            x.SlotCard[1] = ra;
            var other = Fresh();
            other.RowOf(b);
            int oa = other.RowOf(a);
            bool ok;
            var y = ExperienceMemory.Remap(x, net.RowKeys(), other, out ok);
            Assert.IsTrue(ok);
            Assert.AreEqual(oa, y.SlotCard[1]);
            Assert.AreEqual(ra, x.SlotCard[1], "the original is untouched (decisions of one game can share arrays)");
            var unknown = new CardDef { Key = "TST-3", Name = "Gamma" };
            x.SlotCard[2] = net.RowOf(unknown);
            ExperienceMemory.Remap(x, net.RowKeys(), other, out ok);
            Assert.IsFalse(ok, "a card the other network has never seen");
        }

        [Test]
        public void ALostGamePushesItsOwnMovesDown()
        {
            // The step after one game keeps whether it went better or worse than expected (it isn't centred away): after a game it
            // lost against its own expectation of winning, the moves it made all become a little less likely.
            var net = Fresh();
            var trainer = new PolicyTrainer(net, null, new List<KeyValuePair<string, List<CardDef>>>(), 1) { Threads = 1 };
            try
            {
                var steps = new List<PolicyStep>();
                for (int i = 0; i < 20; i++)
                {
                    var s = Step(net, Decision(300 + i), 1, "play", "X", 1);
                    s.Value = 0.8f; // it thought it was winning
                    steps.Add(s);
                }
                var before = steps.Select(s => Prob(net, s.Input, s.Action)).ToArray();
                for (int k = 0; k < 5; k++) trainer.LearnFromGames(new[] { new PolicyTrainer.PlayedGame { Steps = steps, Outcome = -1, FinalLead = -3 } }, 1.0);
                var after = steps.Select(s => Prob(net, s.Input, s.Action)).ToArray();
                int down = Enumerable.Range(0, steps.Count).Count(i => after[i] < before[i]);
                Assert.GreaterOrEqual(down, 18, "its moves in the lost game are less likely now (" + down + " of 20)");
            }
            finally
            {
                trainer.Dispose();
            }
        }

        [Test]
        public void RehearsingALessonStopsOnceItIsTakenIn()
        {
            // A remembered move is measured against how likely it was when it was played, so practising it after every game moves
            // it only so far (the clip), instead of drilling it further and further.
            var net = Fresh();
            var trainer = new PolicyTrainer(net, null, new List<KeyValuePair<string, List<CardDef>>>(), 1) { Threads = 1 };
            try
            {
                var x = Decision(7);
                double p0 = Prob(net, x, 1);
                var moment = new PolicyTrainer.Rehearsal { Input = x, Action = 1, LogP = (float)Math.Log(p0), Credit = 1f };
                var filler = new PolicyTrainer.Rehearsal { Input = Decision(8), Action = 0, LogP = (float)Math.Log(Prob(net, Decision(8), 0)), Credit = 0f };
                for (int g = 0; g < 300; g++) trainer.LearnFromGames(null, new[] { moment, filler }, 1.0, 1.0);
                double p = Prob(net, x, 1);
                Assert.Greater(p, p0, "it moved toward the lesson");
                Assert.Less(p, p0 * 1.5, "but not much past the clip (1.2 times) after 300 games: " + p0.ToString("0.000") + " -> " + p.ToString("0.000"));
            }
            finally
            {
                trainer.Dispose();
            }
        }

        [Test]
        public void ABeginnerKnowsOnlyTheRulesAndKeepsItsHistory()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ptcg-beginner-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var brain = new LearningBrain { FilePath = Path.Combine(dir, "brain.txt") };
                brain.StartBeginner();
                Assert.IsTrue(brain.Beginner);
                Assert.IsTrue(brain.Policy.Trained, "a beginner's network is played (it isn't treated as missing)");
                Assert.AreEqual("beginner", brain.Policy.Origin);
                Assert.AreEqual(brain.OwnGameRate * 10, brain.OwnGameRateNow, 1e-9, "it learns most from its first games");
                brain.NoteOwnGameLearned(40);
                for (int i = 0; i < 499; i++) brain.NoteOwnGameLearned(1);
                Assert.Less(brain.OwnGameRateNow, brain.OwnGameRate * 1.4, "and settles after a few hundred");
                brain.AddSkillPoint(new LearningBrain.SkillPoint { When = DateTime.Now, RealGames = 1, Source = "game", Result = -1, Decks = "A vs B" });
                brain.AddSkillPoint(new LearningBrain.SkillPoint { When = DateTime.Now, RealGames = 1, Source = "test", Benchmark = 0.05, BenchmarkGames = 20, Decks = "A vs B" });
                var x = Decision(9);
                for (int g = 0; g < 3; g++) brain.Memories.Remember("B", new[] { Step(brain.Policy, x, 0, "bench", "Alpha", 0) }, new[] { 0.5f });
                brain.Save();

                var loaded = LearningBrain.Load(brain.FilePath);
                Assert.IsTrue(loaded.Beginner);
                Assert.AreEqual(500, loaded.OwnGamesLearned);
                Assert.AreEqual(539, loaded.OwnDecisionsLearned);
                var skill = loaded.SkillHistory();
                Assert.AreEqual(2, skill.Count);
                Assert.AreEqual("test", skill[1].Source);
                Assert.AreEqual(0.05, skill[1].Benchmark, 1e-6);
                Assert.AreEqual(-1, skill[0].Result);
                Assert.AreEqual(1, loaded.Memories.Count, "what it remembers is saved next to the brain");

                loaded.Reset();
                Assert.IsFalse(loaded.Beginner);
                Assert.AreEqual(0, loaded.SkillHistory().Count);
                Assert.AreEqual(0, loaded.Memories.Count);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Test]
        public void TakingInBackgroundTrainingKeepsYourGames()
        {
            // The app's network learned from a game against you while background training ran; the trainer's newer network comes
            // in: it replaces the weights, and that game is learned again on top of it.
            var brain = new LearningBrain();
            brain.Policy.Reset();
            brain.Policy.Origin = "test";
            var steps = new List<PolicyStep>();
            for (int i = 0; i < 12; i++)
            {
                var s = Step(brain.Policy, Decision(400 + i), 1, "attack", "X", 2);
                s.Value = 0.9f;
                steps.Add(s);
            }
            lock (brain.PendingGames)
                brain.PendingGames.Add(new LearningBrain.PendingGame { Game = new PolicyTrainer.PlayedGame { Steps = steps, Outcome = -1, FinalLead = -2 } });
            for (int g = 0; g < 6; g++) brain.Memories.Remember("B", new[] { Step(brain.Policy, Decision(500), 0, "bench", "Alpha", 0) }, new[] { 0.5f });

            var trained = new PolicyNet();
            trained.Reset();
            trained.Origin = "trained elsewhere";
            var t = new PolicyTrainer(trained, null, new List<KeyValuePair<string, List<CardDef>>>(), 3) { Threads = 1 };
            try
            {
                // Something different from the app's network.
                var elsewhere = Enumerable.Range(0, 12).Select(i => Step(trained, Decision(900 + i), 0, null, null, 0)).ToList();
                t.LearnFromGames(new[] { new PolicyTrainer.PlayedGame { Steps = elsewhere, Outcome = 1, FinalLead = 3 } }, 5);
            }
            finally
            {
                t.Dispose();
            }
            var bytes = trained.ToBytes();
            double untouched = Prob(trained, steps[0].Input, 1);

            Assert.IsTrue(brain.AdoptNetwork(bytes));
            Assert.AreEqual("trained elsewhere", brain.Policy.Origin, "the trainer's network is the AI's now");
            Assert.Less(Prob(brain.Policy, steps[0].Input, 1), untouched, "with the game it lost learned again on top");
            Assert.AreEqual(1, brain.Memories.Count, "its lessons are kept");
            Assert.IsFalse(brain.AdoptNetwork(new byte[] { 1, 2, 3 }), "not a network: nothing changes");
            Assert.AreEqual("trained elsewhere", brain.Policy.Origin);

            // When background training ends, the brain it saved is loaded and what the app learned meanwhile carries over.
            var final = new LearningBrain();
            Assert.IsTrue(final.Policy.FromBytes(bytes));
            brain.AddSkillPoint(new LearningBrain.SkillPoint { When = DateTime.Now, Source = "game", Result = -1 });
            brain.IncrementCounters(0, 1, 30);
            final.CarryOver(brain);
            Assert.AreEqual(1, final.Memories.Count);
            Assert.AreEqual(1, final.SkillHistory().Count);
            Assert.AreEqual(1, final.GamesVsYou);
            Assert.AreEqual(0, brain.PendingGames.Count, "the kept games were learned again (once)");
            Assert.Less(Prob(final.Policy, steps[0].Input, 1), untouched);
        }
    }
}
