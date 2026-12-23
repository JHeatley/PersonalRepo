using System;
using System.Collections.Generic;
using System.Linq;
using PokemonTCG.AI;
using PokemonTCG.Cards;
using PokemonTCG.Core;
using UnityEngine;

namespace PokemonTCG.Presentation
{
    /// <summary>
    /// The AI deck advice dialog's "Solve the format" (v179): the AI works out which deck to bring in the deck's format and what
    /// its list should be, by playing games between your library's decks and decks it builds itself (see FormatSolver). You
    /// pick how hard it works, who plays the games, and whether you want a deck that takes skill to pilot or an easier one;
    /// then load any deck it measured into the editor, or save it to your decks.
    /// </summary>
    public sealed partial class DeckBuilderScreen
    {
        private const int SolveMode = 3;
        private static readonly string[] SolveEffortNames = { "Quick", "Normal", "Thorough" };
        private static readonly string[] SolvePilotNames = { "Either", "Takes skill to pilot", "Easier to pilot" };
        private static readonly string[] SolvePlayerNames = { "Classic bot (faster)", "Neural AI" };

        private int solveEffort = 1;
        private int solvePilot;
        private int solvePlayer;
        private FormatSolver solver;
        private SolverStatus solverStatus;
        private DeckFormat solverFormat;
        private int solveShown = -1;
        private string solveNote = "";

        /// <summary>The solver is playing its games.</summary>
        private bool SolverRunning
        {
            get
            {
                var s = solver;
                return s != null && s.Status().Running;
            }
        }

        /// <summary>Solve the format is playing its games (the black screen's line says so).</summary>
        public bool SolveRunning { get { return SolverRunning; } }

        private void StopSolver()
        {
            if (solver != null) solver.Cancel();
        }

        private void StartSolver()
        {
            if (SolverRunning) return;
            if (deckFmt.IsCustom)
            {
                solveNote = "Solve works with Standard, Expanded and Unlimited. Pick one of those as the deck's format first.";
                return;
            }
            var settings = SolverSettings.ForEffort(solveEffort);
            settings.Pilot = (PilotStyle)solvePilot;
            settings.Seed = Environment.TickCount & 0x7FFFFF;
            // Half the CPU's threads at most, so the rest of the app (and the PC) stays responsive.
            settings.Threads = Mathf.Clamp(SystemInfo.processorCount / 2, 1, 4);
            var s = new FormatSolver(db, format, AdviceLibrary(), Brain, StandardCards.CreateRegistry(), settings);
            if (solvePlayer == 1)
            {
                if (Brain == null || Brain.Policy == null || !Brain.Policy.Trained)
                {
                    solveNote = "The Neural AI has no network yet; the classic bot will play the games.";
                    solvePlayer = 0;
                }
                else
                {
                    // A copy of the network, so the AI learning from your games meanwhile doesn't change it under the solver.
                    var net = new PolicyNet();
                    if (net.FromBytes(Brain.Policy.ToBytes()))
                    {
                        s.AgentFactory = (seat, seed, deck) => new PolicyAgent(net, seed, seat, deck) { Greedy = true };
                        s.PlayedBy = "the Neural AI";
                    }
                }
            }
            if (solvePlayer == 0) solveNote = "";
            solver = s;
            solverFormat = format;
            solverStatus = null;
            solveShown = -1;
            s.Start();
        }

        private void UpdateSolver()
        {
            solverStatus = solver == null ? null : solver.Status();
        }

        private void LoadSolvedDeck(SolvedDeck d)
        {
            if (d == null || d.Cards.Count == 0) return;
            SetCards(Decklist.Group(d.Cards));
            editing = null;
            deckName = d.Name;
            SetFormat(solverFormat);
            adviceOpen = false;
            SetStatus("Loaded " + d.Name + " from the solver into the editor. Save it to keep it.", false);
        }

        private void SaveSolvedDeck(SolvedDeck d)
        {
            if (d == null || d.Cards.Count == 0) return;
            string name = UniqueName(d.Name);
            var text = Decklist.Format(name, Decklist.Group(d.Cards), solverFormat);
            DeckLibrary.Save(name, text);
            Reload();
            adviceLibrary = null;
            SetStatus("Saved \"" + name + "\" to " + DeckLibrary.UserFolder + ".", false);
        }

        private void DrawSolveInputs(UiStyles ui, List<System.Action> actions)
        {
            GUILayout.Label(Loc.T("Works out which " + Formats.Label(format) + " deck to bring and what its list should be, by playing games: "
                            + "your library's decks and decks the AI builds itself each play every other deck, the AI works out the field "
                            + "players would settle on, tests how much each top deck needs skill to play well, and tunes the best lists with "
                            + "swaps that the games back up. Nobody cheats: the players only see what a player at the table sees."), AdviceSmall(ui));
            var status = solverStatus;
            bool running = status != null && status.Running;
            GUI.enabled = !running;
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("Effort"), GUILayout.Width(140));
            int effort = GUILayout.Toolbar(solveEffort, Loc.T(SolveEffortNames), GUILayout.Width(360));
            if (effort != solveEffort) actions.Add(() => solveEffort = effort);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("Deck to pilot"), GUILayout.Width(140));
            int pilot = GUILayout.Toolbar(solvePilot, Loc.T(SolvePilotNames), GUILayout.Width(520));
            if (pilot != solvePilot) actions.Add(() => solvePilot = pilot);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            GUILayout.Label(Loc.T("Games played by"), GUILayout.Width(140));
            int player = GUILayout.Toolbar(solvePlayer, Loc.T(SolvePlayerNames), GUILayout.Width(360));
            if (player != solvePlayer) actions.Add(() => solvePlayer = player);
            GUILayout.EndHorizontal();
            GUILayout.Label(Loc.T(solveEffort == 0 ? "Quick: about 1,000 games (under a minute with the classic bot)."
                : solveEffort == 2 ? "Thorough: about 12,000 games (several minutes with the classic bot, longer with the Neural AI)."
                : "Normal: about 3,000 games (a minute or two with the classic bot, longer with the Neural AI)."), AdviceSmall(ui));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Loc.T("Solve " + Formats.Label(format)), GUILayout.Height(30))) actions.Add(() => StartSolver());
            GUI.enabled = running;
            if (GUILayout.Button(Loc.T("Stop"), GUILayout.Width(80), GUILayout.Height(30))) actions.Add(() => StopSolver());
            GUI.enabled = true;
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(solveNote)) GUILayout.Label(Loc.T(solveNote), ui.Error);
        }

        private void DrawSolveResult(UiStyles ui, List<System.Action> actions)
        {
            var status = solverStatus;
            if (status == null) return;
            if (status.Running)
            {
                GUILayout.Label(Loc.T(status.Stage), AdviceBold(ui));
                if (status.Total > 0) GUILayout.Label(Loc.T("Playing… " + status.Done + " / " + status.Total + " games"), AdviceSmall(ui));
                for (int i = Math.Max(0, status.Log.Count - 6); i < status.Log.Count - 1; i++) GUILayout.Label(Loc.T(status.Log[i]), AdviceSmall(ui));
                if (status.Errors > 0) GUILayout.Label(Loc.T(status.Errors + " game(s) hit an error: " + status.LastError), ui.Error);
                return;
            }
            var result = status.Result;
            if (result == null) return;
            if (result.Error != null)
            {
                GUILayout.Label(Loc.T(result.Error), ui.Error);
                if (result.Ranked.Count == 0) return;
            }
            foreach (var note in result.Notes) GUILayout.Label(Loc.T(note), AdviceSmall(ui));
            if (status.Errors > 0) GUILayout.Label(Loc.T(status.Errors + " game(s) hit an error and weren't counted: " + status.LastError), ui.Error);
            GUILayout.Space(6);
            for (int i = 0; i < result.Ranked.Count; i++)
            {
                var d = result.Ranked[i];
                int index = i;
                GUILayout.BeginHorizontal();
                GUILayout.Label(Loc.T((i + 1) + ". " + d.Name + (i == 0 ? "  (its pick)" : "")), AdviceBold(ui));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button(Loc.T(solveShown == index ? "Hide list" : "Show list"), GUILayout.Width(100))) actions.Add(() => solveShown = solveShown == index ? -1 : index);
                if (GUILayout.Button(Loc.T("Load into the editor"), GUILayout.Width(170))) actions.Add(() => LoadSolvedDeck(d));
                if (GUILayout.Button(Loc.T("Save to my decks"), GUILayout.Width(150))) actions.Add(() => SaveSolvedDeck(d));
                GUILayout.EndHorizontal();
                foreach (var line in SolvedLines(d)) GUILayout.Label(Loc.T(line), AdviceSmall(ui));
                foreach (var c in d.Changes) GUILayout.Label(Loc.T("Tuned: " + c), ui.Good);
                if (solveShown == index)
                {
                    foreach (var m in d.Matchups.OrderBy(x => x.WinRate))
                        GUILayout.Label(Loc.T("vs " + m.Opponent + ": " + FormatSolver.Pct(m.WinRate) + " of " + m.Games + " games"), AdviceSmall(ui));
                    GUILayout.Label(Loc.T(d.Text.Trim()), AdviceWrap(ui));
                }
                GUILayout.Space(4);
            }
        }

        /// <summary>A measured deck's numbers, a line each (so each one translates).</summary>
        private static List<string> SolvedLines(SolvedDeck d)
        {
            var lines = new List<string>
            {
                FormatSolver.Pct(d.Power) + " against the field it expects (" + FormatSolver.Pct(d.VsEveryone) + " against every deck alike)"
            };
            if (d.WorstOpponent != null) lines.Add("Worst matchup: " + d.WorstOpponent + " " + FormatSolver.Pct(d.WorstWinRate));
            lines.Add("Never got going in " + FormatSolver.Pct(d.Bricks) + " of games; a mulligan in " + FormatSolver.Pct(d.Mulligans));
            if (d.SkillTested) lines.Add("Played carelessly: " + FormatSolver.Pct(d.CarelessRate) + " (" + Loc.T(d.SkillLabel) + ")");
            lines.Add("Share of the field it expects: " + FormatSolver.Pct(d.FieldShare) + " · " + Loc.T(d.Source));
            return lines;
        }
    }
}
