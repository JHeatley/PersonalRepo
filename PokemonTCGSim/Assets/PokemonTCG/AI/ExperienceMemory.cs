using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PokemonTCG.AI
{
    /// <summary>
    /// v178: what the Neural AI remembers from its real games (against you): lessons such as "against Garchomp, benching
    /// Lumineon V early went badly". After each game, the moves that swung it most (better or worse than the network expected)
    /// are kept as moments under a lesson: the kind of move, the card, the stage of the game and the opponent's deck.
    ///
    /// A lesson isn't believed from one game (that may have been luck): it's trusted only once at least MinGames games agree on
    /// it (most of them pointing the same way). Trusted lessons are rehearsed after later games: the network practises those
    /// remembered moments again (a small learning step), so the lesson becomes part of how it plays, in similar situations too,
    /// rather than a rule bolted on beside it. Every lesson fades a little with each game, so one that later games don't back up
    /// (or contradict) loses its trust and is eventually forgotten.
    ///
    /// Saved next to the brain (LearningBrain.MemoryPath), with cards by key so it survives the network being retrained.
    /// Thread-safe.
    /// </summary>
    public sealed class ExperienceMemory
    {
        public sealed class Moment
        {
            public PolicyInput Input;
            public int Action;
            public float Credit;
            /// <summary>
            /// How likely the network thought the move was when it was played (log): rehearsing measures how far it has moved
            /// since, so a lesson already taken in isn't pushed further and further (PolicyTrainer's clip).
            /// </summary>
            public float LogP;
            /// <summary>Game number (Games when it was kept).</summary>
            public int Game;
        }

        public sealed class Lesson
        {
            /// <summary>Opponent's deck, kind of move (PolicyStep.Verb), card ("" for none) and stage (0 early, 1 middle, 2 late).</summary>
            public string Opponent, Verb, Card;
            public int Phase;
            /// <summary>Games it came up in, and those where it went better / worse than expected (all fading: Fade).</summary>
            public double Seen, Good, Bad;
            /// <summary>Sum of the games' credit (fading too): Mean is the typical credit.</summary>
            public double Sum;
            /// <summary>Sum of the squares of the games' credit (fading): how much the games disagree (Spread).</summary>
            public double SumSq;
            public int FirstGame, LastGame;
            /// <summary>Times it was rehearsed.</summary>
            public int Rehearsed;
            public readonly List<Moment> Moments = new List<Moment>();

            public string Key { get { return Opponent + "\u0001" + Verb + "\u0001" + Card + "\u0001" + Phase; } }
            public double Mean { get { return Seen > 0 ? Sum / Seen : 0; } }
            /// <summary>Share of its games pointing the way of its mean (1: they all agree).</summary>
            public double Agreement { get { double n = Good + Bad; return n <= 0 ? 0 : Math.Max(Good, Bad) / n; } }
            /// <summary>How sure it can be that the lesson isn't luck: its typical credit over its uncertainty (2.5+: quite sure).</summary>
            public double Sureness
            {
                get
                {
                    if (Seen <= 1) return 0;
                    double mean = Mean, variance = Math.Max(1e-6, SumSq / Seen - mean * mean);
                    return Math.Abs(mean) / Math.Sqrt(variance / Seen);
                }
            }
        }

        /// <summary>Games that must agree before a lesson is trusted, and how much they must agree (share of them).</summary>
        public int MinGames = 5;
        public double MinAgreement = 0.8;
        /// <summary>And its Sureness must be at least this (one lucky streak isn't enough).</summary>
        public double MinSureness = 2.5;
        /// <summary>A lesson's typical credit must be at least this big to be trusted (small ones are noise).</summary>
        public double MinCredit = 0.05;
        /// <summary>Each game, every lesson keeps this share of its weight (0.97: half its weight after about 23 games).</summary>
        public double Fade = 0.97;
        /// <summary>A lesson whose fading weight falls below this is forgotten.</summary>
        public double ForgetBelow = 0.4;
        /// <summary>Most lessons kept (the weakest go first), moments kept per lesson, and moments kept per game.</summary>
        public int MaxLessons = 400, MomentsPerLesson = 3, MomentsPerGame = 12;
        /// <summary>A decision becomes a moment only if it swung the game at least this much (credit).</summary>
        public double MinMoment = 0.1;
        /// <summary>Most moments rehearsed after a game.</summary>
        public int RehearseMoments = 48;

        private readonly object sync = new object();
        private readonly Dictionary<string, Lesson> lessons = new Dictionary<string, Lesson>(StringComparer.Ordinal);
        /// <summary>Real games remembered (the clock lessons fade by).</summary>
        public int Games { get; private set; }
        /// <summary>Lessons forgotten so far (they faded, or room was needed).</summary>
        public int Forgotten { get; private set; }

        public int Count { get { lock (sync) return lessons.Count; } }

        public bool IsTrusted(Lesson l)
        {
            return l.Seen + 1e-9 >= MinGames && l.Good + l.Bad + 1e-9 >= MinGames && l.Agreement >= MinAgreement && Math.Abs(l.Mean) >= MinCredit
                   && l.Sureness >= MinSureness;
        }

        /// <summary>Copies of the lessons (strongest first), for showing what it remembers.</summary>
        public List<Lesson> Lessons()
        {
            lock (sync)
                return lessons.Values.OrderByDescending(l => IsTrusted(l) ? 1 : 0).ThenByDescending(l => l.Seen * Math.Abs(l.Mean))
                    .Select(Copy).ToList();
        }

        private static Lesson Copy(Lesson l)
        {
            var c = new Lesson
            {
                Opponent = l.Opponent, Verb = l.Verb, Card = l.Card, Phase = l.Phase, Seen = l.Seen, Good = l.Good, Bad = l.Bad, Sum = l.Sum, SumSq = l.SumSq,
                FirstGame = l.FirstGame, LastGame = l.LastGame, Rehearsed = l.Rehearsed
            };
            c.Moments.AddRange(l.Moments);
            return c;
        }

        public int TrustedCount
        {
            get
            {
                lock (sync) return lessons.Values.Count(IsTrusted);
            }
        }

        public void Clear()
        {
            lock (sync)
            {
                lessons.Clear();
                Games = 0;
                Forgotten = 0;
            }
        }

        /// <summary>
        /// Remembers one real game: steps are the network's decisions (with PolicyStep.Verb set), credit how each turned out
        /// (PolicyTrainer.Credits). Every lesson fades a little first; then the moves that swung the game most are kept, and each
        /// lesson they belong to counts this game once (its moments' average credit). Returns the lessons it touched.
        /// </summary>
        public int Remember(string opponent, IList<PolicyStep> steps, IList<float> credit)
        {
            if (steps == null || credit == null || steps.Count != credit.Count) return 0;
            opponent = (opponent ?? "").Trim();
            lock (sync)
            {
                Games++;
                var gone = new List<string>();
                foreach (var kv in lessons)
                {
                    var l = kv.Value;
                    l.Seen *= Fade;
                    l.Good *= Fade;
                    l.Bad *= Fade;
                    l.Sum *= Fade;
                    l.SumSq *= Fade;
                    if (l.Seen < ForgetBelow) gone.Add(kv.Key);
                }
                foreach (var k in gone) lessons.Remove(k);
                Forgotten += gone.Count;

                var picks = new List<int>();
                for (int i = 0; i < steps.Count; i++)
                    if (steps[i] != null && steps[i].Verb != null && steps[i].Input != null && Math.Abs(credit[i]) >= MinMoment) picks.Add(i);
                picks = picks.OrderByDescending(i => Math.Abs(credit[i])).Take(MomentsPerGame).ToList();
                var byLesson = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                foreach (int i in picks)
                {
                    var probe = new Lesson { Opponent = opponent, Verb = steps[i].Verb, Card = steps[i].Card ?? "", Phase = steps[i].Phase };
                    List<int> list;
                    if (!byLesson.TryGetValue(probe.Key, out list)) byLesson[probe.Key] = list = new List<int>();
                    list.Add(i);
                }
                foreach (var kv in byLesson)
                {
                    var first = steps[kv.Value[0]];
                    Lesson l;
                    if (!lessons.TryGetValue(kv.Key, out l))
                    {
                        l = new Lesson { Opponent = opponent, Verb = first.Verb, Card = first.Card ?? "", Phase = first.Phase, FirstGame = Games };
                        lessons[kv.Key] = l;
                    }
                    double mean = kv.Value.Average(i => (double)credit[i]);
                    l.Seen += 1;
                    l.Sum += mean;
                    l.SumSq += mean * mean;
                    if (mean > 0) l.Good += 1;
                    else l.Bad += 1;
                    l.LastGame = Games;
                    foreach (int i in kv.Value)
                        l.Moments.Add(new Moment { Input = steps[i].Input, Action = steps[i].Action, Credit = credit[i], LogP = steps[i].LogP, Game = Games });
                    while (l.Moments.Count > MomentsPerLesson) l.Moments.RemoveAt(0);
                }
                if (lessons.Count > MaxLessons)
                {
                    foreach (var k in lessons.Values.OrderBy(x => IsTrusted(x) ? 1 : 0).ThenBy(x => x.Seen).Take(lessons.Count - MaxLessons).Select(x => x.Key).ToList())
                    {
                        lessons.Remove(k);
                        Forgotten++;
                    }
                }
                return byLesson.Count;
            }
        }

        /// <summary>
        /// The remembered moments to rehearse now: those of trusted lessons (the strongest first, the current opponent's first
        /// when given), each with its lesson's credit (how surely it worked or was punished, at most 1 either way).
        /// </summary>
        public List<KeyValuePair<Moment, float>> ToRehearse(string opponent)
        {
            opponent = (opponent ?? "").Trim();
            var list = new List<KeyValuePair<Moment, float>>();
            lock (sync)
            {
                foreach (var l in lessons.Values.Where(IsTrusted)
                             .OrderByDescending(x => x.Opponent == opponent ? 1 : 0).ThenByDescending(x => x.Seen * Math.Abs(x.Mean) * x.Agreement))
                {
                    float c = (float)(Math.Sign(l.Mean) * Math.Min(1.0, Math.Abs(l.Mean) * l.Agreement / 0.3));
                    foreach (var m in l.Moments)
                    {
                        if (list.Count >= RehearseMoments) return list;
                        list.Add(new KeyValuePair<Moment, float>(m, c));
                    }
                    l.Rehearsed++;
                }
            }
            return list;
        }

        // ------------------------------------------------------------------ Saving

        private const int FileVersion = 1;
        private const uint Magic = 0x4D454D31; // "MEM1"

        public byte[] ToBytes(PolicyNet net)
        {
            var keys = net.RowKeys();
            using (var ms = new MemoryStream())
            {
                using (var w = new BinaryWriter(ms))
                {
                    w.Write(Magic);
                    w.Write(FileVersion);
                    lock (sync)
                    {
                        w.Write(Games);
                        w.Write(Forgotten);
                        w.Write(lessons.Count);
                        foreach (var l in lessons.Values)
                        {
                            w.Write(l.Opponent ?? "");
                            w.Write(l.Verb ?? "");
                            w.Write(l.Card ?? "");
                            w.Write(l.Phase);
                            w.Write(l.Seen);
                            w.Write(l.Good);
                            w.Write(l.Bad);
                            w.Write(l.Sum);
                            w.Write(l.SumSq);
                            w.Write(l.FirstGame);
                            w.Write(l.LastGame);
                            w.Write(l.Rehearsed);
                            w.Write(l.Moments.Count);
                            foreach (var m in l.Moments)
                            {
                                w.Write(m.Action);
                                w.Write(m.Credit);
                                w.Write(m.LogP);
                                w.Write(m.Game);
                                WriteInput(w, m.Input, keys);
                            }
                        }
                    }
                }
                return ms.ToArray();
            }
        }

        /// <summary>Reads a saved memory for this network (its cards by key); false when the bytes aren't one.</summary>
        public bool FromBytes(byte[] bytes, PolicyNet net)
        {
            try
            {
                var read = new Dictionary<string, Lesson>(StringComparer.Ordinal);
                int games, forgotten;
                using (var r = new BinaryReader(new MemoryStream(bytes)))
                {
                    if (r.ReadUInt32() != Magic) return false;
                    int version = r.ReadInt32();
                    if (version < 1 || version > FileVersion) return false;
                    games = r.ReadInt32();
                    forgotten = r.ReadInt32();
                    int n = r.ReadInt32();
                    for (int i = 0; i < n; i++)
                    {
                        var l = new Lesson
                        {
                            Opponent = r.ReadString(), Verb = r.ReadString(), Card = r.ReadString(), Phase = r.ReadInt32(),
                            Seen = r.ReadDouble(), Good = r.ReadDouble(), Bad = r.ReadDouble(), Sum = r.ReadDouble(), SumSq = r.ReadDouble(),
                            FirstGame = r.ReadInt32(), LastGame = r.ReadInt32(), Rehearsed = r.ReadInt32()
                        };
                        int moments = r.ReadInt32();
                        for (int k = 0; k < moments; k++)
                        {
                            var m = new Moment { Action = r.ReadInt32(), Credit = r.ReadSingle(), LogP = r.ReadSingle(), Game = r.ReadInt32() };
                            m.Input = ReadInput(r, net);
                            if (m.Input != null && m.Action >= 0 && m.Action < m.Input.Count) l.Moments.Add(m);
                        }
                        read[l.Key] = l;
                    }
                }
                lock (sync)
                {
                    lessons.Clear();
                    foreach (var kv in read) lessons[kv.Key] = kv.Value;
                    Games = games;
                    Forgotten = forgotten;
                }
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        private static void WriteCard(BinaryWriter w, int row, Dictionary<int, string> keys)
        {
            string key;
            w.Write(row > 0 && keys.TryGetValue(row, out key) ? key : "");
        }

        /// <summary>A card's row in this network, or -1 when it has none (the moment is dropped: it can't be rebuilt).</summary>
        private static int ReadCard(BinaryReader r, PolicyNet net)
        {
            string key = r.ReadString();
            return key.Length == 0 ? 0 : net.RowOfKey(key);
        }

        private static void WriteInput(BinaryWriter w, PolicyInput x, Dictionary<int, string> keys)
        {
            for (int i = 0; i < PolicyInput.NumSlots; i++)
            {
                WriteCard(w, x.SlotCard[i], keys);
                WriteCard(w, x.SlotTool[i], keys);
            }
            WriteFloats(w, x.SlotFeat);
            for (int b = 0; b < PolicyInput.BagCount; b++)
            {
                w.Write(x.Bags[b].Length);
                foreach (int c in x.Bags[b]) WriteCard(w, c, keys);
            }
            WriteCard(w, x.Stadium, keys);
            WriteCard(w, x.Source, keys);
            WriteFloats(w, x.Globals);
            WriteFloats(w, x.TurnFeats);
            w.Write(x.Count);
            for (int i = 0; i < x.Count; i++)
            {
                w.Write(x.OptKind[i]);
                WriteCard(w, x.OptCard[i], keys);
                w.Write(x.OptTarget[i]);
            }
            WriteFloats(w, x.OptFeat);
        }

        private static PolicyInput ReadInput(BinaryReader r, PolicyNet net)
        {
            var x = new PolicyInput();
            bool ok = true;
            for (int i = 0; i < PolicyInput.NumSlots; i++)
            {
                x.SlotCard[i] = Fix(ReadCard(r, net), ref ok);
                x.SlotTool[i] = Fix(ReadCard(r, net), ref ok);
            }
            ok &= ReadFloats(r, x.SlotFeat);
            for (int b = 0; b < PolicyInput.BagCount; b++)
            {
                int n = r.ReadInt32();
                if (n < 0 || n > 1000) throw new IOException("bad memory file");
                var bag = new int[n];
                for (int k = 0; k < n; k++) bag[k] = Fix(ReadCard(r, net), ref ok);
                x.Bags[b] = bag;
            }
            x.Stadium = Fix(ReadCard(r, net), ref ok);
            x.Source = Fix(ReadCard(r, net), ref ok);
            ok &= ReadFloats(r, x.Globals);
            ok &= ReadFloats(r, x.TurnFeats);
            int count = r.ReadInt32();
            if (count < 0 || count > 1000) throw new IOException("bad memory file");
            x.SetOptions(count);
            for (int i = 0; i < count; i++)
            {
                x.OptKind[i] = r.ReadInt32();
                x.OptCard[i] = Fix(ReadCard(r, net), ref ok);
                x.OptTarget[i] = r.ReadInt32();
            }
            ok &= ReadFloats(r, x.OptFeat);
            return ok ? x : null;
        }

        /// <summary>
        /// v178: a copy of a decision with its card rows moved from one network's numbering (fromKeys: RowKeys of that network) to
        /// another's, by card key, for decisions kept while the network was swapped for one trained elsewhere (background
        /// training). A card the new network has no row for becomes "no card" (ok is false then: the copy is only roughly right).
        /// </summary>
        public static PolicyInput Remap(PolicyInput x, Dictionary<int, string> fromKeys, PolicyNet to, out bool ok)
        {
            ok = true;
            if (x == null) return null;
            bool good = true;
            Func<int, int> map = row =>
            {
                if (row <= 0) return row;
                string key;
                int r = fromKeys.TryGetValue(row, out key) ? to.RowOfKey(key) : -1;
                if (r >= 0) return r;
                good = false;
                return 0;
            };
            var y = new PolicyInput();
            for (int i = 0; i < PolicyInput.NumSlots; i++)
            {
                y.SlotCard[i] = map(x.SlotCard[i]);
                y.SlotTool[i] = map(x.SlotTool[i]);
            }
            Array.Copy(x.SlotFeat, y.SlotFeat, Math.Min(x.SlotFeat.Length, y.SlotFeat.Length));
            for (int b = 0; b < PolicyInput.BagCount; b++) y.Bags[b] = x.Bags[b].Select(map).ToArray();
            y.Stadium = map(x.Stadium);
            y.Source = map(x.Source);
            Array.Copy(x.Globals, y.Globals, Math.Min(x.Globals.Length, y.Globals.Length));
            Array.Copy(x.TurnFeats, y.TurnFeats, Math.Min(x.TurnFeats.Length, y.TurnFeats.Length));
            y.SetOptions(x.Count);
            for (int i = 0; i < x.Count; i++)
            {
                y.OptKind[i] = x.OptKind[i];
                y.OptCard[i] = map(x.OptCard[i]);
                y.OptTarget[i] = x.OptTarget[i];
            }
            Array.Copy(x.OptFeat, y.OptFeat, Math.Min(x.OptFeat.Length, y.OptFeat.Length));
            ok = good;
            return y;
        }

        /// <summary>v178: the same memory with its cards renumbered for another network (by key, as saving does).</summary>
        public void MoveTo(PolicyNet from, PolicyNet to)
        {
            var bytes = ToBytes(from);
            FromBytes(bytes, to);
        }

        private static int Fix(int row, ref bool ok)
        {
            if (row >= 0) return row;
            ok = false;
            return 0;
        }

        private static void WriteFloats(BinaryWriter w, float[] a)
        {
            w.Write(a.Length);
            foreach (float f in a) w.Write(f);
        }

        /// <summary>Reads floats into a (false when the saved count differs: an input of another size of network).</summary>
        private static bool ReadFloats(BinaryReader r, float[] a)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > 100000) throw new IOException("bad memory file");
            for (int i = 0; i < n; i++)
            {
                float f = r.ReadSingle();
                if (i < a.Length) a[i] = f;
            }
            return n == a.Length;
        }
    }
}
