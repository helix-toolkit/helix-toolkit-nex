using System.Diagnostics;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Maths;

namespace TwoEngines;

/// <summary>
/// Draws the scenes of both engines alone, then together, and compares every frame. With perfect
/// isolation the images are the same.
/// </summary>
internal static class SelfTest
{
    private static readonly Size _size = new(256, 192);

    public static int Run(int frames, int rounds)
    {
        frames = frames > 0 ? frames : 60;
        rounds = rounds > 0 ? rounds : 2;
        var expected = new[] { RenderAlone(0, frames), RenderAlone(1, frames) };
        var failures = 0;

        // Without these the comparison below could not find anything
        failures += Report(
            "The reference images are not empty and differ between the engines",
            expected.All(images => images[^1].Distinct().Count() > 16)
                && CountDifferentPixels(expected[0][^1], expected[1][^1]) > 1000
        );
        failures += Report(
            "Drawing alone is repeatable",
            CountDifferentFrames(expected[0], RenderAlone(0, frames)).Count == 0
        );

        for (var round = 1; round <= rounds; ++round)
        {
            failures += Check($"One thread, round {round}", expected, RenderTogether(frames, false));
            failures += Check($"Two threads, round {round}", expected, RenderTogether(frames, true));
            failures += Check(
                $"Two threads and a third one dispatching their events, round {round}",
                expected,
                RenderWithDispatcher(frames)
            );
        }
        failures += Report("One engine keeps working after the other is disposed", DisposeOne(expected));
        Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
        return failures;
    }

    private static EngineView CreateView(int variant) =>
        new(
            VulkanBuilder.CreateHeadless(
                new VulkanContextConfig { TerminateOnValidationError = true }
            ),
            variant,
            _size,
            offscreen: true
        );

    private static byte[][] RenderAlone(int variant, int frames)
    {
        using var view = CreateView(variant);
        return RenderFrames(view, frames);
    }

    private static byte[][] RenderFrames(EngineView view, int frames)
    {
        var images = new byte[frames][];
        for (var i = 0; i < frames; ++i)
        {
            view.RenderFrame();
            images[i] = view.ReadPixels();
        }
        return images;
    }

    private static byte[][][] RenderTogether(
        int frames,
        bool threads,
        bool dispatchEvents = false
    )
    {
        using var a = CreateView(0);
        using var b = CreateView(1);
        var views = new[] { a, b };
        if (threads)
        {
            using var stop = new CancellationTokenSource();
            var dispatcher = Task.Factory.StartNew(
                () =>
                {
                    while (dispatchEvents && !stop.IsCancellationRequested)
                    {
                        a.Events.ProcessEvents();
                        b.Events.ProcessEvents();
                    }
                },
                TaskCreationOptions.LongRunning
            );
            using var start = new Barrier(2);
            var tasks = views
                .Select(view =>
                    Task.Factory.StartNew(
                        () =>
                        {
                            start.SignalAndWait();
                            return RenderFrames(view, frames);
                        },
                        TaskCreationOptions.LongRunning
                    )
                )
                .ToArray();
            try
            {
                Task.WaitAll(tasks);
            }
            finally
            {
                stop.Cancel();
                dispatcher.Wait();
            }
            return [.. tasks.Select(t => t.Result)];
        }

        var images = new[] { new byte[frames][], new byte[frames][] };
        for (var i = 0; i < frames; ++i)
        {
            for (var v = 0; v < 2; ++v)
            {
                views[v].RenderFrame();
                images[v][i] = views[v].ReadPixels();
            }
        }
        return images;
    }

    /// <summary>
    /// The channel of an engine can be processed by any thread. A thread that does nothing else makes it
    /// likely that events are handled there while the engine draws. No change may be lost or late.
    /// </summary>
    private static byte[][][] RenderWithDispatcher(int frames)
    {
        return RenderTogether(frames, true, dispatchEvents: true);
    }

    private static bool DisposeOne(byte[][][] expected)
    {
        using var b = CreateView(1);
        using (var a = CreateView(0))
        {
            a.RenderFrame();
        }
        return CountDifferentFrames(expected[1], RenderFrames(b, expected[1].Length)).Count == 0;
    }

    private static int Check(string name, byte[][][] expected, byte[][][] actual)
    {
        var failures = 0;
        for (var v = 0; v < 2; ++v)
        {
            var wrong = CountDifferentFrames(expected[v], actual[v]);
            var details =
                wrong.Count == 0
                    ? ""
                    : $" ({wrong.Count} of {expected[v].Length} frames differ: "
                        + string.Join(", ", wrong.Take(8).Select(f => f + 1))
                        + (wrong.Count > 8 ? ", ..." : "")
                        + ")";
            failures += Report($"{name}, engine {(v == 0 ? "A" : "B")}{details}", wrong.Count == 0);
        }
        return failures;
    }

    private static int Report(string name, bool passed)
    {
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")}  {name}");
        return passed ? 0 : 1;
    }

    private static List<int> CountDifferentFrames(byte[][] expected, byte[][] actual) =>
        [
            .. Enumerable
                .Range(0, expected.Length)
                .Where(i => CountDifferentPixels(expected[i], actual[i]) > 0),
        ];

    private static int CountDifferentPixels(byte[] a, byte[] b)
    {
        Debug.Assert(a.Length == b.Length);
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
        {
            // Tolerates rounding
            if (
                Math.Abs(a[i] - b[i]) > 2
                || Math.Abs(a[i + 1] - b[i + 1]) > 2
                || Math.Abs(a[i + 2] - b[i + 2]) > 2
            )
            {
                ++count;
            }
        }
        return count;
    }
}
