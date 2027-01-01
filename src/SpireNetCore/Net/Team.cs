// The threads.
#nullable disable
using System;
using System.Threading;

namespace SpireNet.Brain;

/// <summary>
/// The thread that asks (in the game the network's own background thread) and its helpers. The helpers are awake only between Open and Close, that is during
/// the layers of one question; the rest of the time they sleep and cost nothing. Parts are taken one by one, so a helper that the system holds up costs one
/// part and not the whole step. Makes no objects while it runs. Only one thread may call Open, Run and Close.
/// </summary>
internal sealed class Team
{
    private const long WorthSharing = 400_000; // multiplications; below that the hand-over costs more than it saves

    private readonly AutoResetEvent[] _bells; // one for every helper, so that exactly the wanted number of them wakes up
    private Job _job;
    private long _claim; // number of the step << 32 | parts nobody has taken yet: one number, so that both change together
    private long _step;
    private int _done; // finished parts of this step
    private int _threads; // changes only while the team is closed
    private int _rounds;
    private volatile int _round; // 0: closed; otherwise the number of this opening, so that a late helper cannot mistake the next one for its own
    private volatile Exception _error;

    /// <summary>
    /// The largest number of threads that makes sense on this computer: never more than 6, and two logical processors are left to the game. On Mac and Linux
    /// .NET ignores that these threads are less important than the game's: at most 4 there. In the mod: new Team(Team.Most - 1), then Trunk.Tune once.
    /// </summary>
    internal static int Most => Math.Clamp(Environment.ProcessorCount - 2, 1, OperatingSystem.IsWindows() ? 6 : 4);

    /// <summary>Threads that exist, the asking one included. The work spaces are counted by this.</summary>
    internal int Workers => 1 + _bells.Length;

    /// <summary>Threads that work together from the next Open on, the asking one included: 1 .. Workers. Trunk.Tune finds the best number.</summary>
    internal int Threads
    {
        get => _threads;
        set => _threads = Math.Clamp(value, 1, Workers);
    }

    internal Team(int helpers)
    {
        _bells = new AutoResetEvent[Math.Max(0, helpers)];
        _threads = Workers;
        for (int i = 0; i < _bells.Length; i++)
        {
            _bells[i] = new AutoResetEvent(false);
        }
        for (int i = 1; i <= _bells.Length; i++)
        {
            int me = i; // every thread keeps its own number
            new Thread(() => HelpSafely(me)) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "SpireCoach helper " + me }.Start();
        }
    }

    /// <summary>Wakes the helpers. It does not wait for them: who comes late takes the parts that are left.</summary>
    internal void Open(bool shared)
    {
        if (!shared || _threads == 1)
        {
            return;
        }
        _rounds = _rounds == int.MaxValue ? 1 : _rounds + 1;
        _round = _rounds;
        for (int i = 0; i < _threads - 1; i++)
        {
            _bells[i].Set();
        }
    }

    internal void Close() => _round = 0;

    /// <summary>All parts of a job, shared out if the team is open and the job is large enough ("size" in multiplications). Comes back when all are done.</summary>
    internal void Run(Job job, int parts, long size)
    {
        if (_round == 0 || parts < 2 || size < WorthSharing)
        {
            for (int p = 0; p < parts; p++)
            {
                job.Part(p, 0);
            }
            return;
        }
        _job = job;
        _done = 0;
        Volatile.Write(ref _claim, (++_step << 32) | (uint)parts); // from here on the helpers can take parts
        while (Take(0))
        {
        }
        SpinWait wait = default;
        while (Volatile.Read(ref _done) < parts)
        {
            wait.SpinOnce(-1);
        }
        Exception e = _error;
        if (e != null)
        {
            _error = null;
            throw new InvalidOperationException("a part of the network failed: " + e.Message, e);
        }
    }

    /// <summary>Takes one part and works it out. False: nothing is left. The number of the step inside _claim makes sure that nobody takes a part of a step
    /// that is over, and Run does not leave a step before every part that was taken is finished.</summary>
    private bool Take(int worker)
    {
        long c = Volatile.Read(ref _claim);
        int left = (int)(c & 0x7FFFFFFF);
        if (left == 0)
        {
            return false;
        }
        if (Interlocked.CompareExchange(ref _claim, c - 1, c) == c)
        {
            try
            {
                _job.Part(left - 1, worker);
            }
            catch (Exception e)
            {
                _error = e; // Run throws it again: an exception that leaves a thread of its own would end the game
            }
            Interlocked.Increment(ref _done);
        }
        return true;
    }

    /// <summary>An exception that leaves a thread of its own would end the game. Without a helper the others do its parts.</summary>
    private void HelpSafely(int me)
    {
        try
        {
            Help(me);
        }
        catch (Exception)
        {
            // it takes no part any more
        }
    }

    private void Help(int me)
    {
        while (true)
        {
            _bells[me - 1].WaitOne();
            int round = _round;
            SpinWait wait = default;
            while (round != 0 && round == _round && me < _threads)
            {
                if (Take(me))
                {
                    wait.Reset();
                }
                else
                {
                    wait.SpinOnce(-1); // gives the core away again and again, but never sleeps a whole millisecond: the next step comes at once
                }
            }
        }
    }
}
