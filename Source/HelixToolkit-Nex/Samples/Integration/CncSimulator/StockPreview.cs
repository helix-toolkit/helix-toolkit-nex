using System.Numerics;
using Crater;

namespace CncSimulator;

/// <summary>
/// Draws the stock with the move that is going on, in the background.
/// </summary>
/// <remarks>
/// That move is always cut again from its start, and the result is only shown. Otherwise every frame would leave
/// the outline of the tool in the mesh, and it would grow without need.
/// </remarks>
internal sealed class StockPreview(Vector3 stockSize, IReadOnlyDictionary<MillingTool, Vector3[]> outlines)
    : IAsyncDisposable
{
    private static readonly Vector4 _stockColor = new(0.3f, 0.31f, 0.33f, 1f);
    private static readonly Vector4 _machinedColor = new(0.06f, 0.2f, 0.42f, 1f);

    private readonly List<Mesh> _oldStocks = [];
    private Task<PaintedMesh>? _running;
    private (Mesh Stock, ToolMove? Move, Vector3 Position) _last;

    /// <summary>
    /// Returns a picture that is finished since the last call, and starts the next one if something has changed.
    /// </summary>
    public PaintedMesh? Update(Mesh stock, ToolMove? move, Vector3 position)
    {
        PaintedMesh? result = null;
        if (_running is { } task)
        {
            if (!task.IsCompleted)
            {
                return null;
            }
            _running = null;
            result = task.GetAwaiter().GetResult();
        }
        DisposeOldStocks();

        var next = move is null || move.From == position || StockCutter.IsAbove(stock, move.From, position)
            ? (stock, null, Vector3.Zero)
            : (stock, move, position);
        if (next != _last)
        {
            _last = next;
            _running = Task.Run(() => Paint(next.stock, next.move, next.Item3));
        }
        return result;
    }

    /// <summary>Disposes a mesh as soon as no picture needs it.</summary>
    public void DisposeLater(Mesh stock) => _oldStocks.Add(stock);

    private PaintedMesh Paint(Mesh stock, ToolMove? move, Vector3 position)
    {
        if (move is not null)
        {
            try
            {
                using var sweep = SweptVolume.Create(outlines[move.Tool], move.From, position);
                using var cut = Cpu.Subtract(stock, sweep); // Nothing is cut out of it again, so holes do not matter
                return PaintedMesh.Create(cut, GetColor);
            }
            catch (CraterException)
            {
                // The next frame has another position
            }
        }
        return PaintedMesh.Create(stock, GetColor);
    }

    /// <summary>Everything that is not on a side of the original block anymore has been cut.</summary>
    private Vector4 GetColor(Vector3 a, Vector3 b, Vector3 c)
    {
        const float Tolerance = 1e-3f;
        var half = new Vector3(stockSize.X / 2f, stockSize.Y / 2f, 0f);
        var isOriginal =
            IsOn(a.X, b.X, c.X, -half.X)
            || IsOn(a.X, b.X, c.X, half.X)
            || IsOn(a.Y, b.Y, c.Y, -half.Y)
            || IsOn(a.Y, b.Y, c.Y, half.Y)
            || IsOn(a.Z, b.Z, c.Z, 0f)
            || IsOn(a.Z, b.Z, c.Z, -stockSize.Z);
        return isOriginal ? _stockColor : _machinedColor;

        static bool IsOn(float a, float b, float c, float side)
        {
            return MathF.Abs(a - side) < Tolerance && MathF.Abs(b - side) < Tolerance && MathF.Abs(c - side) < Tolerance;
        }
    }

    private void DisposeOldStocks()
    {
        _oldStocks.ForEach(static stock => stock.Dispose());
        _oldStocks.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (_running is Task running)
        {
            await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        DisposeOldStocks();
    }
}
