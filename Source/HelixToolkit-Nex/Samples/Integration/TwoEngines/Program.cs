using TwoEngines;

// TwoEngines [--threads]              two windows, each drawn by its own engine
// TwoEngines --test [frames] [rounds] offscreen self-check; the exit code is the number of failures
if (args.Contains("--test"))
{
    var numbers = args.Where(a => int.TryParse(a, out _)).Select(int.Parse).ToArray();
    return SelfTest.Run(numbers.ElementAtOrDefault(0), numbers.ElementAtOrDefault(1));
}
using var app = new TwoWindowsApp(args.Contains("--threads"));
app.Run();
return 0;
