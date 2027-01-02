using System.Numerics;

namespace CncSimulator;

/// <summary>
/// Moves the tool along the program.
/// </summary>
internal sealed class Machine(GCodeProgram program, StockCutter cutter)
{
    /// <summary>
    /// The machine slows down when the cutter is ahead by less than this, unless it has many short moves ready. So it
    /// does not stop all of a sudden when the cutter cannot keep up.
    /// </summary>
    private const float LeadSeconds = 0.5f;

    private readonly List<ToolMove> _crashes = [];
    private readonly List<ToolMove> _skipped = [];
    private float _secondsInMove;

    /// <summary>Gets the index of the move that is going on.</summary>
    public int MoveIndex { get; private set; }

    /// <summary>Gets the time since the start of the program, in machine time.</summary>
    public double Seconds { get; private set; }

    public Vector3 Position { get; private set; } = GCodeProgram.Home;

    public bool HasEnded => MoveIndex >= program.Moves.Count;

    /// <summary>Gets whether the machine cannot go on, because of the end of the program or an error of the cutter.</summary>
    public bool IsFinished => HasEnded || (cutter.IsComplete && cutter.ReadyMoves == 0);

    /// <summary>Gets the move that is going on, or the last one.</summary>
    public ToolMove? Move => program.Moves.Count == 0 ? null : program.Moves[Math.Min(MoveIndex, program.Moves.Count - 1)];

    /// <summary>Gets the rapid moves that went through the stock.</summary>
    public IReadOnlyList<ToolMove> Crashes => _crashes;

    /// <summary>Gets the moves that could not be cut, so their material is still there.</summary>
    public IReadOnlyList<ToolMove> Skipped => _skipped;

    /// <summary>Gets how long the last cut took that the tool has reached.</summary>
    public double CutMilliseconds { get; private set; }

    /// <summary>Goes on for the given time, or less if the cutter does not keep up.</summary>
    /// <param name="seconds">The time since the last call.</param>
    /// <param name="speed">How much faster than a real machine it is.</param>
    /// <param name="stopAtCrash">Whether to stop after a move that is a crash.</param>
    /// <returns>Whether it has stopped because of a crash.</returns>
    public bool Advance(float seconds, float speed, bool stopAtCrash)
    {
        var rest = seconds * speed;
        if (!cutter.IsComplete)
        {
            // Very short moves can fill all places of the cutter with less than the lead, so half of them is enough
            var lead = MathF.Max(GetLead() / (LeadSeconds * speed), cutter.ReadyShare * 2f);
            rest *= MathF.Min(1f, lead);
        }
        while (rest > 0f && !HasEnded && cutter.ReadyMoves > 0)
        {
            var move = program.Moves[MoveIndex];
            var restOfMove = move.Seconds - _secondsInMove;
            if (rest < restOfMove)
            {
                _secondsInMove += rest;
                Seconds += rest;
                Position = Vector3.Lerp(move.From, move.To, _secondsInMove / move.Seconds);
                break;
            }
            rest -= restOfMove;
            Seconds += restOfMove;
            _secondsInMove = 0f;
            Position = move.To;
            ++MoveIndex;

            var step = cutter.FinishMove();
            CutMilliseconds = step.Milliseconds;
            if (step.IsSkipped)
            {
                _skipped.Add(move);
            }
            if (step.IsCrash)
            {
                _crashes.Add(move);
                if (stopAtCrash)
                {
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Gets how much machine time the cutter is ahead.</summary>
    private float GetLead()
    {
        var lead = -_secondsInMove;
        var end = MoveIndex + cutter.ReadyMoves;
        for (var i = MoveIndex; i < end; ++i)
        {
            lead += program.Moves[i].Seconds;
        }
        return MathF.Max(0f, lead);
    }
}
