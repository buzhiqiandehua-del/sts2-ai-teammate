// The way from a question of the mod to the advice.
#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;
using SpireHost.Obs.Schema;

namespace SpireNet.Brain;

/// <summary>
/// Bytes in, answer out. Nothing is remembered between two questions, so the same question always gets the same answer. For one thread at a time: the work space
/// is used again, only the answer itself is new, because the game's main thread reads it later.
/// </summary>
internal sealed class Scorer
{
    private const int Shown = 16; // likely rows in an answer
    private const int Planned = 48; // and rows that only the plan of the turn wants

    private readonly int _vocabulary;
    private readonly RowEncoder _rows;
    private readonly Net _net;
    private readonly Judge _judge;
    private float[] _scores = new float[256];

    /// <summary>Which tables the encoder of the mod has to fill for this network.</summary>
    internal int ResetFlags { get; }

    /// <param name="points">null: file missing, no points of win chance</param>
    /// <param name="plan">null: no order of the turn for this network</param>
    /// <param name="winners">null: no ratings in the style of people who won</param>
    internal Scorer(NetFile f, Net net, Rules rules, CardPoints points, TurnPlan plan, Winners winners)
    {
        (_vocabulary, ResetFlags) = (f.Int("vocab_hash"), f.Int("reset_flags"));
        (_rows, _net, _judge) = (new RowEncoder(f), net, new Judge(rules, points, plan, winners));
    }

    /// <summary>
    /// Before the first real question: finds the best number of threads, then made-up rows of two lengths, because .NET translates the loops when they first run.
    /// Returns what was measured, for the log.
    /// </summary>
    internal string Warm()
    {
        string tuned = _net.Tune();
        foreach (int tokens in new[] { 60, 60, 140, 140 })
        {
            _rows.MakeUp(tokens);
            _net.Score(_rows, _scores);
        }
        return tuned;
    }

    internal Answer Score(byte[] frame)
    {
        ReadOnlySpan<int> words = MemoryMarshal.Cast<byte, int>(frame);
        if (words.Length < SchemaV1.DataOffsetWords || words[Hd.Magic] != SchemaV1.FrameMagic || words[Hd.FrameBytes] != frame.Length)
        {
            throw new InvalidDataException("this is not a question");
        }
        if (words[Hd.VocabHash] != _vocabulary)
        {
            throw new InvalidDataException("the question was built with other names than the network was taught");
        }
        _rows.Encode(frame);
        int actions = _rows.Actions;
        if (_scores.Length < actions + Kernels.Strip) // the loops write whole strips
        {
            _scores = new float[2 * actions + Kernels.Strip];
        }
        float win = _net.Score(_rows, _scores);
        return _judge.Decide(words, _scores.AsSpan(0, actions), _net.ActionRows, win);
    }

    /// <summary>Everything that happens to the scores. A part of its own, so that it can be checked with scores that come from elsewhere.</summary>
    internal sealed class Judge
    {
        private readonly Rules _rules;
        private readonly CardPoints _points;
        private readonly TurnPlan _plan;
        private readonly Winners _winners;
        private double[] _chance = new double[256];
        private float[] _later = new float[256];

        internal Judge(Rules rules, CardPoints points, TurnPlan plan, Winners winners) => (_rules, _points, _plan, _winners) = (rules, points, plan, winners);

        /// <param name="scores">one per action; forbidden ones are set to minus infinity here</param>
        /// <param name="actionRows">what went into the network's last step, for the plan of the turn</param>
        /// <param name="win">the network's win chance before the sigmoid</param>
        internal Answer Decide(ReadOnlySpan<int> words, Span<float> scores, float[] actionRows, float win)
        {
            var q = new Question(words);
            _rules.Forbid(q, scores);
            var a = new Answer { Step = words[Hd.StepId], Win = (float)(1 / (1 + Math.Exp(-(double)win))) };
            if (_chance.Length < scores.Length)
            {
                (_chance, _later) = (new double[2 * scores.Length], new float[2 * scores.Length]);
            }
            for (int i = 0; i < scores.Length; i++)
            {
                a.Row = float.IsFinite(scores[i]) && (a.Row < 0 || scores[i] > scores[a.Row]) ? i : a.Row;
            }
            if (a.Row < 0)
            {
                return a; // no legal action
            }
            Likely(a, scores);
            if (_plan != null)
            {
                WithPlan(a, scores, actionRows);
            }
            a.NoCurseRow = _rules.WithoutCurse(q, scores, a.Row);
            a.Winners = _winners?.Rate(q, scores);
            a.Points = _points?.Rate(q, scores);
            return a;
        }

        /// <summary>The best rows with their chances (softmax); equal ones stay in the order of the actions.</summary>
        private void Likely(Answer a, ReadOnlySpan<float> scores)
        {
            double sum = 0;
            for (int i = 0; i < scores.Length; i++)
            {
                _chance[i] = float.IsFinite(scores[i]) ? Math.Exp((double)scores[i] - scores[a.Row]) : 0;
                sum += _chance[i];
            }
            for (int i = 0; i < scores.Length; i++)
            {
                _chance[i] /= sum;
                int at = a.Top.Count;
                while (at > 0 && _chance[i] > _chance[a.Top[at - 1].Row])
                {
                    at--;
                }
                if (_chance[i] > 0 && at < Shown)
                {
                    a.Top.Insert(at, (i, (float)_chance[i]));
                    if (a.Top.Count > Shown)
                    {
                        a.Top.RemoveAt(Shown);
                    }
                }
            }
        }

        /// <summary>The first card of a good turn often makes the next ones unlikely for now. The mod shows the whole turn, so they are added.</summary>
        private void WithPlan(Answer a, ReadOnlySpan<float> scores, float[] actionRows)
        {
            _plan.Chances(actionRows, scores.Length, _later);
            int likely = a.Top.Count;
            for (int i = 0; i < scores.Length && a.Top.Count < likely + Planned; i++)
            {
                bool there = false;
                for (int k = 0; k < likely; k++)
                {
                    there |= a.Top[k].Row == i;
                }
                if (!there && float.IsFinite(scores[i]) && _later[i] >= _plan.Least)
                {
                    a.Top.Add((i, (float)_chance[i]));
                }
            }
            a.Plan = new float[a.Top.Count];
            for (int k = 0; k < a.Plan.Length; k++)
            {
                a.Plan[k] = _later[a.Top[k].Row];
            }
        }
    }
}
