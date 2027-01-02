using System.Globalization;
using System.Numerics;

namespace CncSimulator;

/// <summary>A straight move of the tool tip. Arcs are split into several of them.</summary>
/// <param name="From">The start in millimeters.</param>
/// <param name="To">The end in millimeters.</param>
/// <param name="Tool">The tool in the spindle.</param>
/// <param name="Speed">The speed in millimeters per minute.</param>
/// <param name="IsRapid">Whether it is a G0 move, which must not touch the stock.</param>
/// <param name="Line">The index of the line in the program.</param>
internal sealed record ToolMove(
    Vector3 From,
    Vector3 To,
    MillingTool Tool,
    float Speed,
    bool IsRapid,
    int Line
)
{
    public float Seconds { get; } = Vector3.Distance(From, To) / Speed * 60f;
}

/// <summary>The program uses something that is wrong or not supported.</summary>
internal sealed class GCodeException(int line, string message) : Exception($"Line {line + 1}: {message}");

/// <summary>
/// Reads the G-code that 3-axis mills have in common: G0 to G3, G17, G20, G21, G28, G90, G91 and tool changes.
/// </summary>
/// <remarks>
/// The origin is the center of the top face of the stock, with +Z up. Two kinds of comments describe what the
/// G-code itself does not: <c>(STOCK X100 Y70 Z20)</c> and <c>(TOOL T1 FLAT D10)</c>, where the shape is FLAT,
/// BALL, VBIT or DRILL, and A is the angle of a pointed tip.
/// </remarks>
internal sealed class GCodeProgram
{
    public const float RapidSpeed = 6000f;

    /// <summary>How far an arc may be away from its straight pieces.</summary>
    private const float ArcTolerance = 0.02f;

    /// <summary>Larger numbers could become infinite later, for example in a distance.</summary>
    private const float MaxNumber = 1e9f;

    private const float MillimetersPerInch = 25.4f;

    /// <summary>Where the tool starts, and where G28 goes to.</summary>
    public static readonly Vector3 Home = new(0f, 0f, 40f);

    private readonly List<ToolMove> _moves = [];
    private readonly Dictionary<int, MillingTool> _tools = [];

    private Vector3 _position = Home;
    private MillingTool? _tool;
    private int _selectedTool = -1;
    private int _motion = -1;
    private float _feed;
    private float _unit = 1f;
    private bool _isRelative;
    private bool _hasEnded;

    private GCodeProgram(string name, string[] lines)
    {
        Name = name;
        Lines = lines;
        for (var i = 0; i < lines.Length && !_hasEnded; ++i)
        {
            ReadLine(lines[i], i);
        }
    }

    public string Name { get; }

    public IReadOnlyList<string> Lines { get; }

    public IReadOnlyList<ToolMove> Moves => _moves;

    public IReadOnlyCollection<MillingTool> Tools => _tools.Values;

    /// <summary>Gets the size of the stock in millimeters.</summary>
    public Vector3 StockSize { get; private set; } = new(100f, 70f, 20f);

    /// <exception cref="GCodeException">The program has an error.</exception>
    public static GCodeProgram Parse(string name, string text) => new(name, text.ReplaceLineEndings("\n").Split('\n'));

    /// <exception cref="GCodeException">The program has an error.</exception>
    public static GCodeProgram Load(string path) => Parse(Path.GetFileName(path), File.ReadAllText(path));

    private readonly record struct Word(char Letter, float Value);

    private void ReadLine(string line, int index)
    {
        List<Word> words = [];
        var i = 0;
        while (i < line.Length)
        {
            var letter = char.ToUpperInvariant(line[i]);
            if (char.IsWhiteSpace(letter))
            {
                ++i;
            }
            else if (letter == '(')
            {
                var end = line.IndexOf(')', i);
                if (end < 0)
                {
                    throw new GCodeException(index, "The comment has no end.");
                }
                ReadComment(line[(i + 1)..end], index);
                i = end + 1;
            }
            else if (letter is ';' or '%' || (letter == '/' && words.Count == 0))
            {
                break;
            }
            else if (char.IsAsciiLetter(letter))
            {
                ++i;
                while (i < line.Length && char.IsWhiteSpace(line[i]))
                {
                    ++i;
                }
                var start = i;
                while (i < line.Length && (char.IsAsciiDigit(line[i]) || line[i] is '.' or '-' or '+'))
                {
                    ++i;
                }
                words.Add(new Word(letter, ParseNumber(line.AsSpan(start, i - start), letter, index)));
            }
            else
            {
                throw new GCodeException(index, $"Unexpected character '{line[i]}'.");
            }
        }
        if (words.Count > 0)
        {
            Execute(words, index);
        }
    }

    private static float ParseNumber(ReadOnlySpan<char> text, char letter, int line)
    {
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            throw new GCodeException(line, $"{letter} needs a number.");
        }
        return MathF.Abs(value) <= MaxNumber ? value : throw new GCodeException(line, $"{letter} is too large.");
    }

    private void ReadComment(string comment, int line)
    {
        var parts = comment.ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["STOCK", ['X', >= '0' and <= '9', ..], _, _])
        {
            StockSize = new Vector3(Read('X'), Read('Y'), Read('Z'));
        }
        else if (parts is ["TOOL", ['T', >= '0' and <= '9', ..], var shapeName, _, ..])
        {
            ToolShape shape = shapeName switch
            {
                "FLAT" => ToolShape.Flat,
                "BALL" => ToolShape.Ball,
                "VBIT" => ToolShape.VBit,
                "DRILL" => ToolShape.Drill,
                _ => throw new GCodeException(line, $"Unknown tool shape {shapeName}."),
            };
            var angle = shape switch
            {
                _ when parts.Any(static part => part[0] == 'A') => Read('A'),
                ToolShape.Drill => 118f,
                _ => 90f,
            };
            if (angle >= 180f)
            {
                throw new GCodeException(line, "The tip angle has to be below 180 degrees.");
            }
            var number = (int)Read('T');
            _tools[number] = new MillingTool(number, shape, Read('D'), angle);
        }

        float Read(char letter)
        {
            var part = parts.FirstOrDefault(part => part[0] == letter && part.Length > 1 && !char.IsAsciiLetter(part[1]));
            var value = part is null
                ? throw new GCodeException(line, $"{letter} is missing in the comment.")
                : ParseNumber(part.AsSpan(1), letter, line);
            return value > 0f ? value : throw new GCodeException(line, $"{letter} has to be above 0.");
        }
    }

    private void Execute(List<Word> words, int line)
    {
        var goHome = words.Contains(new Word('G', 28f));
        var isDwell = words.Contains(new Word('G', 4f));
        var changeTool = false;
        foreach (var (letter, value) in words)
        {
            switch (letter)
            {
                case 'G':
                    ExecuteG(value, line);
                    break;
                case 'M' when value is 6f:
                    changeTool = true;
                    break;
                case 'M' when value is 2f or 30f:
                    _hasEnded = true;
                    break;
                case 'M' when value is 0f or 1f or 3f or 4f or 5f or 7f or 8f or 9f:
                    break; // Stops, spindle and coolant
                case 'M':
                    throw new GCodeException(line, $"M{value.ToString(CultureInfo.InvariantCulture)} is not supported.");
                case 'T':
                    _selectedTool = (int)value;
                    break;
                case 'P' or 'U' when isDwell:
                case 'X' or 'Y' or 'Z' or 'I' or 'J' or 'R' or 'F':
                case 'S' or 'H' or 'D' or 'N' or 'O':
                    break;
                default:
                    throw new GCodeException(line, $"{letter} is not supported here.");
            }
        }
        // The unit of the line has to be known first
        foreach (var (letter, value) in words)
        {
            if (letter == 'F')
            {
                _feed = value * _unit;
            }
        }
        if (changeTool)
        {
            _tool = _tools.TryGetValue(_selectedTool, out var tool)
                ? tool
                : throw new GCodeException(line, $"There is no (TOOL T{_selectedTool} ...) comment before this line.");
        }

        if (isDwell)
        {
            return; // Here X is a time
        }

        var target = _position;
        var home = _position;
        var hasTarget = false;
        foreach (var (letter, value) in words)
        {
            if (letter is 'X' or 'Y' or 'Z')
            {
                hasTarget = true;
                var axis = letter - 'X';
                var start = _isRelative ? _position[axis] : 0f;
                target[axis] = start + value * _unit;
                home[axis] = Home[axis];
            }
        }
        if (goHome)
        {
            AddMove(target, true, line); // It goes through this point first, which can be a crash
            AddMove(hasTarget ? home : Home, true, line);
        }
        else if (hasTarget || (_motion is 2 or 3 && Find(words, 'I', 'J')))
        {
            switch (_motion)
            {
                case 0:
                case 1:
                    AddMove(target, _motion == 0, line);
                    break;
                case 2:
                case 3:
                    AddArc(target, words, line);
                    break;
                default:
                    throw new GCodeException(line, "A position needs G0, G1, G2 or G3.");
            }
        }
    }

    private void ExecuteG(float code, int line)
    {
        switch (code)
        {
            case 0f or 1f or 2f or 3f:
                _motion = (int)code;
                break;
            case 20f:
                _unit = MillimetersPerInch;
                break;
            case 21f:
                _unit = 1f;
                break;
            case 90f:
                _isRelative = false;
                break;
            case 91f:
                _isRelative = true;
                break;
            case 4f or 17f or 28f or 40f or 43f or 49f or 54f or 64f or 80f or 91.1f or 94f:
                break; // They change nothing here. The tip of each tool is at the programmed position.
            default:
                throw new GCodeException(line, $"G{code.ToString(CultureInfo.InvariantCulture)} is not supported.");
        }
    }

    private static bool Find(List<Word> words, char first, char second)
    {
        return words.Exists(word => word.Letter == first || word.Letter == second);
    }

    private void AddMove(Vector3 target, bool isRapid, int line)
    {
        if (target == _position)
        {
            return;
        }
        if (_tool is null)
        {
            throw new GCodeException(line, "There is no tool in the spindle. Use T and M6 first.");
        }
        if (!isRapid && _feed <= 0f)
        {
            throw new GCodeException(line, "The feed rate F is missing.");
        }
        _moves.Add(new ToolMove(_position, target, _tool, isRapid ? RapidSpeed : _feed, isRapid, line));
        _position = target;
    }

    /// <summary>Adds an arc in the XY plane. With a change in Z it becomes a helix.</summary>
    private void AddArc(Vector3 target, List<Word> words, int line)
    {
        var isClockwise = _motion == 2;
        var start = new Vector2(_position.X, _position.Y);
        var end = new Vector2(target.X, target.Y);
        var center = GetArcCenter(start, end, isClockwise, words, line);
        var radius = Vector2.Distance(start, center);
        if (radius <= 0f || MathF.Abs(Vector2.Distance(end, center) - radius) > 0.05f)
        {
            throw new GCodeException(line, "The start and the end of the arc have different distances to its center.");
        }

        var startAngle = MathF.Atan2(start.Y - center.Y, start.X - center.X);
        var sweep = MathF.Atan2(end.Y - center.Y, end.X - center.X) - startAngle;
        if (Vector2.Distance(start, end) < 1e-4f)
        {
            sweep = isClockwise ? -MathF.Tau : MathF.Tau; // The same start and end means a full circle
        }
        else if (isClockwise && sweep >= 0f)
        {
            sweep -= MathF.Tau;
        }
        else if (!isClockwise && sweep <= 0f)
        {
            sweep += MathF.Tau;
        }

        var maxStep = 2f * MathF.Acos(MathF.Max(0f, 1f - ArcTolerance / radius));
        var count = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(sweep) / MathF.Min(maxStep, MathF.PI / 8f)));
        var startZ = _position.Z;
        for (var i = 1; i < count; ++i)
        {
            var share = (float)i / count;
            var (sin, cos) = MathF.SinCos(startAngle + sweep * share);
            var z = float.Lerp(startZ, target.Z, share);
            AddMove(new Vector3(center.X + cos * radius, center.Y + sin * radius, z), false, line);
        }
        AddMove(target, false, line);
    }

    private Vector2 GetArcCenter(Vector2 start, Vector2 end, bool isClockwise, List<Word> words, int line)
    {
        if (Find(words, 'I', 'J'))
        {
            var center = start;
            foreach (var (letter, value) in words)
            {
                if (letter is 'I' or 'J')
                {
                    center[letter - 'I'] += value * _unit;
                }
            }
            return center;
        }

        var index = words.FindIndex(static word => word.Letter == 'R');
        var chord = end - start;
        if (index < 0 || chord == Vector2.Zero)
        {
            throw new GCodeException(line, "The arc needs I and J, or R and another end.");
        }
        var radius = words[index].Value * _unit;
        var half = chord.Length() / 2f;
        if (MathF.Abs(radius) < half - 0.05f)
        {
            throw new GCodeException(line, "The radius is too small for the distance.");
        }
        // A negative radius means the longer one of the two possible arcs
        var height = MathF.Sqrt(MathF.Max(0f, radius * radius - half * half));
        var isLeft = isClockwise == radius < 0f;
        var normal = Vector2.Normalize(new Vector2(-chord.Y, chord.X));
        return start + chord / 2f + normal * (isLeft ? height : -height);
    }
}
