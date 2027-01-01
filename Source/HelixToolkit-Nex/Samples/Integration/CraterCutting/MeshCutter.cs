using System.Diagnostics;
using System.Numerics;
using Crater;

namespace CraterCutting;

internal enum CutOperation
{
    Subtract,
    Union,
    Intersect,
    Split,
}

/// <summary>A finished cut. <paramref name="Front"/> is only set by a split that has two parts.</summary>
internal sealed record CutResult(Mesh Main, Mesh? Front, double Milliseconds) : IDisposable
{
    public void Dispose()
    {
        Main.Dispose();
        Front?.Dispose();
    }
}

/// <summary>
/// Runs the cuts in the background, one at a time. When the tool moves faster than Crater can cut, the
/// steps in between are skipped, so the result never lags behind by more than one cut.
/// </summary>
/// <param name="body">The mesh to cut. The cutter takes ownership of it.</param>
internal sealed class MeshCutter(Mesh body) : IDisposable
{
    private readonly Mesh _original = body;
    private Mesh _body = body;
    private Task<CutResult>? _running;
    private bool _discardRunning;
    private bool _requested = true;

    /// <summary>Gets the error of the last cut, or <see langword="null"/> if it worked.</summary>
    public string? Error { get; private set; }

    /// <summary>Asks for a new cut, because the tool or the operation has changed.</summary>
    public void Invalidate() => _requested = true;

    /// <summary>
    /// Call once per frame. Returns a cut that has finished since the last call, and starts the next one
    /// if something has changed. The caller has to dispose the result.
    /// </summary>
    public CutResult? Update(CutOperation operation, Mesh tool, CuttingTool placement)
    {
        CutResult? finished = null;
        if (_running is { IsCompleted: true } task)
        {
            _running = null;
            finished = Finish(task);
        }
        if (_requested && _running is null)
        {
            _requested = false;
            _running = CutAsync(operation, _body, tool, placement);
        }
        return finished;
    }

    /// <summary>Continues with the given mesh, which the cutter takes ownership of.</summary>
    public void SetBody(Mesh body)
    {
        if (_body != _original)
        {
            _body.Dispose(); // A running cut keeps its memory alive
        }
        _body = body;
        _discardRunning = _running is not null;
        _requested = true;
    }

    /// <summary>Goes back to the mesh from the start.</summary>
    public void Reset() => SetBody(_original);

    private CutResult? Finish(Task<CutResult> task)
    {
        var discard = _discardRunning;
        _discardRunning = false;
        try
        {
            var result = task.GetAwaiter().GetResult();
            Error = null;
            if (!discard)
            {
                return result;
            }
            result.Dispose();
        }
        catch (CraterException exception)
        {
            Error = exception.Message;
        }
        return null;
    }

    // The meshes never change, and Crater copies the placement before the first await. So the caller can go
    // on using everything that it passes here.
    private static async Task<CutResult> CutAsync(
        CutOperation operation,
        Mesh body,
        Mesh tool,
        CuttingTool placement
    )
    {
        var start = Stopwatch.GetTimestamp();
        var placed = new Placed(tool, placement.GetMeshTransform());
        Mesh main;
        Mesh? front = null;
        switch (operation)
        {
            case CutOperation.Union:
                main = await Cpu.UnionAsync(body, placed).ConfigureAwait(false);
                break;
            case CutOperation.Intersect:
                main = await Cpu.IntersectAsync(body, placed).ConfigureAwait(false);
                break;
            case CutOperation.Split:
                var halves = await Cpu.SplitAsync(body, placement.Position, placement.Up).ConfigureAwait(false);
                // Beside the body the plane leaves only one part
                main =
                    halves.Back
                    ?? halves.Front
                    ?? throw new InvalidOperationException("The body has no triangles.");
                front = halves.Back is null ? null : halves.Front;
                break;
            default:
                main = await Cpu.SubtractAsync(body, placed).ConfigureAwait(false);
                break;
        }
        return new CutResult(main, front, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    public void Dispose()
    {
        try
        {
            _running?.GetAwaiter().GetResult().Dispose();
        }
        catch (CraterException)
        {
            // Nobody is going to see the result
        }
        if (_body != _original)
        {
            _body.Dispose();
        }
        _original.Dispose();
    }
}
