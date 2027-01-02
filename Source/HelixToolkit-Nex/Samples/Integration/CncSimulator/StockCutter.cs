using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Crater;

namespace CncSimulator;

/// <summary>The stock after a move.</summary>
/// <param name="Stock">The mesh. It is the same one as before if the move has not cut anything.</param>
/// <param name="Volume">Its volume in cubic millimeters.</param>
/// <param name="IsCrash">Whether it was a rapid move that went through the stock.</param>
/// <param name="IsSkipped">Whether the cut did not work, so that the material is still there.</param>
/// <param name="Milliseconds">How long the cut took.</param>
internal sealed record CutStep(Mesh Stock, double Volume, bool IsCrash, bool IsSkipped, double Milliseconds);

/// <summary>
/// Cuts the moves of a program in the background, ahead of the tool.
/// </summary>
/// <remarks>
/// Some cuts take many times longer than others. Because the results wait here until the tool gets there, nobody
/// notices it.
/// </remarks>
internal sealed class StockCutter : IAsyncDisposable
{
    /// <summary>How many moves are cut in advance. Each of them can keep a mesh in memory.</summary>
    private const int MaxReadyMoves = 128;

    /// <summary>
    /// How much smaller the tool is when rapid moves are checked. So they may slide along finished surfaces.
    /// </summary>
    private const float CrashClearance = 0.02f;

    /// <summary>A rapid move that removes more than this many cubic millimeters is a crash.</summary>
    private const double CrashVolume = 0.1;

    private readonly Dictionary<MillingTool, Vector3[]> _outlines;
    private readonly ConcurrentQueue<CutStep> _ready = new();
    private readonly SemaphoreSlim _freePlaces = new(MaxReadyMoves);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly StockPreview _preview;
    private readonly Task _cutting;

    public StockCutter(GCodeProgram program)
    {
        var size = program.StockSize;
        using var box = Cpu.Box(size.X, size.Y, size.Z);
        using var placed = box.Transform(Matrix4x4.CreateTranslation(0f, 0f, -size.Z / 2f));
        Stock = new Mesh(placed.Positions, placed.Indices);
        OriginalVolume = Volume = Cpu.Inspect(Stock).Volume;
        // A program can define the same tool number again, so its final list of tools is not enough
        _outlines = program.Moves.Select(static move => move.Tool).Distinct().ToDictionary(
            static tool => tool,
            static tool => tool.CreateOutline()
        );
        _preview = new StockPreview(size, _outlines);
        var (stock, volume) = (Stock, Volume);
        _cutting = Task.Run(() => CutAllAsync(program.Moves, stock, volume));
    }

    /// <summary>Gets the stock at the start of the current move.</summary>
    public Mesh Stock { get; private set; }

    /// <summary>Gets the volume of <see cref="Stock"/>.</summary>
    public double Volume { get; private set; }

    public double OriginalVolume { get; }

    /// <summary>Gets how many moves are cut already, starting with the current one.</summary>
    public int ReadyMoves => _ready.Count;

    /// <summary>Gets how much of the space for ready moves is in use, from 0 to 1.</summary>
    public float ReadyShare => (float)_ready.Count / MaxReadyMoves;

    /// <summary>Gets whether no more moves are going to be ready, because of the end of the program or an error.</summary>
    public bool IsComplete => _cutting.IsCompleted;

    /// <summary>Gets the error that has stopped the cutter, or <see langword="null"/>.</summary>
    public string? Error => _cutting.Exception?.InnerException?.Message;

    /// <summary>Goes on with the stock after the current move, which has to be ready.</summary>
    public CutStep FinishMove()
    {
        if (!_ready.TryDequeue(out var step))
        {
            throw new InvalidOperationException("The move is not ready.");
        }
        _freePlaces.Release();
        if (step.Stock != Stock)
        {
            _preview.DisposeLater(Stock);
        }
        (Stock, Volume) = (step.Stock, step.Volume);
        return step;
    }

    /// <summary>
    /// Call once per frame. Returns a new picture of the stock if one is ready.
    /// </summary>
    /// <param name="move">The move that is going on, or <see langword="null"/> after the last one.</param>
    /// <param name="position">How far the tool has come.</param>
    public PaintedMesh? UpdatePreview(ToolMove? move, Vector3 position) => _preview.Update(Stock, move, position);

    /// <summary>Gets whether a move is above the stock, where there is nothing to cut.</summary>
    public static bool IsAbove(Mesh stock, Vector3 from, Vector3 to)
    {
        return stock.TriangleCount == 0 || MathF.Min(from.Z, to.Z) >= 0f;
    }

    private async Task CutAllAsync(IReadOnlyList<ToolMove> moves, Mesh stock, double volume)
    {
        foreach (var move in moves)
        {
            await _freePlaces.WaitAsync(_cancellation.Token).ConfigureAwait(false);
            var step = Cut(stock, volume, move);
            (stock, volume) = (step.Stock, step.Volume);
            _ready.Enqueue(step); // From here on the mesh can be disposed once a newer one is in the queue
        }
    }

    private CutStep Cut(Mesh stock, double volume, ToolMove move)
    {
        var start = Stopwatch.GetTimestamp();
        var hits = move.IsRapid ? HitsStock(stock, move) : null;
        if (IsAbove(stock, move.From, move.To) || hits == false)
        {
            return new CutStep(stock, volume, false, false, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        var next = SolidCutter.TryCut(stock, _outlines[move.Tool], move.From, move.To, out var nextVolume);
        var isCrash = move.IsRapid && (hits ?? (next is not null && volume - nextVolume > CrashVolume));
        return new CutStep(
            next ?? stock,
            next is null ? volume : nextVolume,
            isCrash,
            next is null,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds
        );
    }

    /// <summary>Checks a rapid move. Returns <see langword="null"/> if that did not work.</summary>
    private bool? HitsStock(Mesh stock, ToolMove move)
    {
        if (IsAbove(stock, move.From, move.To))
        {
            return false;
        }
        try
        {
            var outline = SolidCutter.Grow(_outlines[move.Tool], -CrashClearance);
            using var sweep = SweptVolume.Create(outline, move.From, move.To);
            using var hit = Cpu.Intersect(stock, sweep);
            return hit.TriangleCount > 0 && Cpu.Inspect(hit).Volume > CrashVolume;
        }
        catch (CraterException)
        {
            return null;
        }
    }

    /// <summary>
    /// Stops after the cut that is going on. That can take longer than a frame, so the thread that renders should not
    /// wait for it. Do not use the cutter anymore after this call.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        await _cutting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _preview.DisposeAsync().ConfigureAwait(false);
        foreach (var step in _ready)
        {
            step.Stock.Dispose();
        }
        Stock.Dispose();
        _freePlaces.Dispose();
        _cancellation.Dispose();
    }
}
