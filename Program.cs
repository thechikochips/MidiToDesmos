using System.Buffers.Binary;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace MidiToDesmos;

public enum TimbrePreset
{
    SuperBright,
    Bright,
    Clean,
    Saw,
    Square,
    Piano,
    Sine
}

public sealed record MidiNote(
    int Pitch,
    int Velocity,
    int Channel,
    long StartTick,
    long EndTick,
    double StartSeconds,
    double EndSeconds
)
{
    public double FrequencyHz => 440.0 * Math.Pow(2.0, (Pitch - 69) / 12.0);
    public double DurationSeconds => Math.Max(0.0, EndSeconds - StartSeconds);
}

public sealed record TempoEvent(long Tick, uint MicrosecondsPerQuarterNote)
{
    public double Bpm => 60_000_000.0 / MicrosecondsPerQuarterNote;
}

public sealed record TimedTempoEvent(long Tick, double Seconds, double Bpm);

public sealed class MidiSong
{
    public int Format { get; init; }
    public int TrackCount { get; init; }
    public int TicksPerQuarterNote { get; init; }
    public bool HasExplicitTempo { get; init; }
    public List<TempoEvent> TempoEvents { get; init; } = [];
    public List<TimedTempoEvent> TempoMap { get; init; } = [];
    public List<MidiNote> Notes { get; init; } = [];
    public double TotalDurationSeconds => Notes.Count == 0 ? 0.0 : Notes.Max(n => n.EndSeconds);
}

public sealed record CliOptions(
    string InputPath,
    string OutputPath,
    bool IncludeDrums,
    bool PerNoteMode,
    int MaxNotes,
    double GainScale,
    int? HarmonicsOverride,
    double GapMs,
    bool UseEnvelope,
    int OctaveShift,
    TimbrePreset Timbre,
    int MinVelocity
);

public static class Program
{
    public static int Main(string[] args)
    {
        if(args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        if(!TryParseArgs(args, out var options, out var error))
        {
            Console.Error.WriteLine($"Error: {error}");
            PrintUsage();
            return 1;
        }

        if(!File.Exists(options.InputPath))
        {
            Console.Error.WriteLine($"Error: Input file not found: {options.InputPath}");
            return 1;
        }

        try
        {
            var midiBytes = File.ReadAllBytes(options.InputPath);
            var song = MidiParser.Parse(midiBytes, options.IncludeDrums);

            var rawCount = song.Notes.Count;
            List<MidiNote> notes = [.. song.Notes
                .Where(n => n.Velocity >= options.MinVelocity && n.DurationSeconds >= 0.015)
                .Select(n => options.OctaveShift == 0
                    ? n
                    : n with { Pitch = Math.Clamp(n.Pitch + (options.OctaveShift * 12), 12, 127) })
                .Select(n => ApplyArticulationGap(n, options.GapMs / 1000.0))
                .OrderBy(n => n.StartSeconds)
                .ThenBy(n => n.Pitch)];

            if(notes.Count < rawCount)
                Console.WriteLine($"Filtered out {rawCount - notes.Count} tiny/inaudible ghost note(s) (< 15ms or velocity < {options.MinVelocity}).");

            if(options.MaxNotes > 0 && notes.Count > options.MaxNotes)
            {
                Console.WriteLine($"Note: Capping {notes.Count} notes down to {options.MaxNotes} (--max-notes).");
                notes = [.. notes.Take(options.MaxNotes)];
            }

            if(notes.Count == 0)
            {
                Console.Error.WriteLine("Error: No playable MIDI notes were found (try --include-drums if it is a drum track).");
                return 1;
            }

            var js = DesmosGenerator.GenerateConsoleScript(
                notes,
                song.TempoMap,
                song.HasExplicitTempo,
                options,
                Path.GetFileName(options.InputPath)
            );

            File.WriteAllText(options.OutputPath, js, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var duration = notes.Max(n => n.EndSeconds);
            var harmonicCount = DesmosGenerator.GetPartials(options.Timbre, options.HarmonicsOverride).Count;

            var bpmSummary = !song.HasExplicitTempo
                ? "120 (default, no Set Tempo event found in MIDI)"
                : song.TempoMap.Count == 1
                ? $"{song.TempoMap[0].Bpm.ToString("0.##", CultureInfo.InvariantCulture)} (constant, from MIDI)"
                : $"{song.TempoMap.Min(t => t.Bpm).ToString("0.##", CultureInfo.InvariantCulture)}–{song.TempoMap.Max(t => t.Bpm).ToString("0.##", CultureInfo.InvariantCulture)} (dynamic, {song.TempoMap.Count} tempo entries)";

            Console.WriteLine($"Parsed SMF Format {song.Format}, {song.TrackCount} track(s).");
            Console.WriteLine($"BPM: {bpmSummary}");
            Console.WriteLine($"Exported {notes.Count} note(s) spanning {duration.ToString("0.00", CultureInfo.InvariantCulture)}s.");
            Console.WriteLine($"Mode: {(options.PerNoteMode ? "per-note" : "vectorized")} | Timbre: {options.Timbre.ToString().ToLowerInvariant()} ({harmonicCount} partials) | Envelope: {(options.UseEnvelope ? (options.Timbre == TimbrePreset.SuperBright ? "2ms/8ms" : "6ms/15ms") : "off")}");
            Console.WriteLine($"Output written to: {Path.GetFullPath(options.OutputPath)}");
            Console.WriteLine("Paste the contents of the .js file into the Desmos browser DevTools console, press Alt+M to unmute, and play slider t.");
            return 0;
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine($"Failed to convert MIDI: {ex.Message}");
            return 1;
        }
    }

    private static MidiNote ApplyArticulationGap(MidiNote note, double gapSeconds)
    {
        if(gapSeconds <= 0)
            return note;
        var minDuration = Math.Min(note.DurationSeconds, 0.025);
        var newEnd = Math.Max(note.StartSeconds + minDuration, note.EndSeconds - gapSeconds);
        return note with { EndSeconds = newEnd };
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: MidiToDesmos <input.mid> [output.js] [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --timbre <name>      Preset: superbright, bright (default), clean, saw, square, piano, sine.");
        Console.WriteLine("  --harmonics <1-10>   Override how many partials from the timbre preset to emit.");
        Console.WriteLine("  --gain-scale <x>     Multiplier for velocity-derived gain in (0, 2] (default: 0.95).");
        Console.WriteLine("  --gap-ms <ms>        Gap trimmed off note ends (default: 0; micro-fades prevent pops).");
        Console.WriteLine("  --min-velocity <n>   Skip quiet ghost notes below this MIDI velocity (default: 8).");
        Console.WriteLine("  --no-envelope        Disable micro-fade window.");
        Console.WriteLine("  --octave-shift <n>   Shift all notes by n octaves (e.g. 1 or -1, default: 0).");
        Console.WriteLine("  --include-drums      Include MIDI channel 10 (index 9) percussion notes.");
        Console.WriteLine("  --per-note           Emit one Desmos expression per note instead of parallel lists.");
        Console.WriteLine("  --max-notes <n>      Maximum number of notes to export (default: 0 = unlimited).");
        Console.WriteLine("  -h, --help           Show this help text.");
    }

    private static bool TryParseArgs(string[] args, out CliOptions options, out string error)
    {
        options = new CliOptions("", "", false, false, 0, 0.95, null, 0.0, true, 0, TimbrePreset.Bright, 8);
        error = "";

        string? inputPath = null;
        string? outputPath = null;
        var includeDrums = false;
        var perNote = false;
        var maxNotes = 0;
        var gainScale = 0.95;
        int? harmonicsOverride = null;
        var gapMs = 0.0;
        var useEnvelope = true;
        var octaveShift = 0;
        var timbre = TimbrePreset.Bright;
        var minVelocity = 8;

        for(var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch(arg)
            {
                case "--include-drums":
                    includeDrums = true;
                    break;
                case "--per-note":
                    perNote = true;
                    break;
                case "--no-envelope":
                    useEnvelope = false;
                    break;
                case "--timbre":
                    if(i + 1 >= args.Length || !TryParseTimbre(args[++i], out timbre))
                    {
                        error = "--timbre must be one of: superbright, bright, clean, saw, square, piano, sine.";
                        return false;
                    }
                    break;
                case "--max-notes":
                    if(i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out maxNotes) || maxNotes < 0)
                    {
                        error = "--max-notes expects a non-negative integer.";
                        return false;
                    }
                    break;
                case "--min-velocity":
                    if(i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out minVelocity) || minVelocity < 0 || minVelocity > 127)
                    {
                        error = "--min-velocity expects an integer between 0 and 127.";
                        return false;
                    }
                    break;
                case "--gain-scale":
                    if(i + 1 >= args.Length || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out gainScale) || gainScale <= 0 || gainScale > 2.0)
                    {
                        error = "--gain-scale expects a positive number (recommended 0.5 to 1.2).";
                        return false;
                    }
                    break;
                case "--harmonics":
                    if(i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) || h < 1 || h > 10)
                    {
                        error = "--harmonics expects an integer between 1 and 10.";
                        return false;
                    }
                    harmonicsOverride = h;
                    break;
                case "--gap-ms":
                    if(i + 1 >= args.Length || !double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out gapMs) || gapMs < 0 || gapMs > 200)
                    {
                        error = "--gap-ms expects a number between 0 and 200.";
                        return false;
                    }
                    break;
                case "--octave-shift":
                    if(i + 1 >= args.Length || !int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out octaveShift) || octaveShift < -4 || octaveShift > 4)
                    {
                        error = "--octave-shift expects an integer between -4 and 4.";
                        return false;
                    }
                    break;
                default:
                    if(arg.StartsWith("--", StringComparison.Ordinal))
                    {
                        error = $"Unknown option: {arg}";
                        return false;
                    }
                    if(inputPath is null)
                    {
                        inputPath = arg;
                    }
                    else if(outputPath is null)
                    {
                        outputPath = arg;
                    }
                    else
                    {
                        error = $"Unexpected positional argument: {arg}";
                        return false;
                    }
                    break;
            }
        }

        if(string.IsNullOrWhiteSpace(inputPath))
        {
            error = "Missing input MIDI file path.";
            return false;
        }

        outputPath ??= Path.ChangeExtension(inputPath, null) + "_desmos.js";
        options = new CliOptions(inputPath, outputPath, includeDrums, perNote, maxNotes, gainScale, harmonicsOverride, gapMs, useEnvelope, octaveShift, timbre, minVelocity);
        return true;
    }

    private static bool TryParseTimbre(string raw, out TimbrePreset preset)
    {
        switch(raw.Trim().ToLowerInvariant())
        {
            case "superbright":
            case "super-bright":
                preset = TimbrePreset.SuperBright;
                return true;
            case "bright":
                preset = TimbrePreset.Bright;
                return true;
            case "clean":
                preset = TimbrePreset.Clean;
                return true;
            case "saw":
                preset = TimbrePreset.Saw;
                return true;
            case "square":
                preset = TimbrePreset.Square;
                return true;
            case "piano":
                preset = TimbrePreset.Piano;
                return true;
            case "sine":
                preset = TimbrePreset.Sine;
                return true;
            default:
                preset = TimbrePreset.Bright;
                return false;
        }
    }
}

public static class MidiParser
{
    private const uint DefaultMicrosecondsPerQuarterNote = 500_000;

    private readonly record struct RawNote(int Pitch, int Velocity, int Channel, long StartTick, long EndTick);

    public static MidiSong Parse(byte[] data, bool includeDrums)
    {
        var offset = 0;
        if(data.Length < 14)
            throw new InvalidDataException("File is too short to be a valid Standard MIDI File.");

        var headerId = Encoding.ASCII.GetString(data, offset, 4);
        offset += 4;
        if(headerId != "MThd")
            throw new InvalidDataException($"Invalid MIDI header '{headerId}' (expected 'MThd').");

        var headerLength = ReadUInt32BE(data, ref offset);
        if(headerLength < 6 || offset + headerLength > data.Length)
            throw new InvalidDataException("Invalid MIDI header length.");

        var format = ReadUInt16BE(data, ref offset);
        var trackCount = ReadUInt16BE(data, ref offset);
        var division = ReadUInt16BE(data, ref offset);

        if((division & 0x8000) != 0)
            throw new NotSupportedException("SMPTE timecode division is not supported; use PPQ (ticks per quarter note) MIDI files.");

        int ticksPerQuarterNote = division;
        if(ticksPerQuarterNote <= 0)
            throw new InvalidDataException("Invalid ticks per quarter note in MIDI header.");

        offset += (int)(headerLength - 6);

        var tempoEvents = new List<TempoEvent>();
        var rawNotes = new List<RawNote>();

        for(var t = 0; t < trackCount; t++)
        {
            if(offset + 8 > data.Length)
                throw new InvalidDataException($"Unexpected end of file before track {t}.");

            var chunkId = Encoding.ASCII.GetString(data, offset, 4);
            offset += 4;
            var chunkLength = ReadUInt32BE(data, ref offset);

            var trackEnd = offset + (int)chunkLength;
            if(trackEnd > data.Length)
                throw new InvalidDataException($"Track {t} extends past end of file.");

            if(chunkId != "MTrk")
            {
                offset = trackEnd;
                continue;
            }

            ParseTrack(data, ref offset, trackEnd, includeDrums, tempoEvents, rawNotes);
            offset = trackEnd;
        }

        var hasExplicitTempo = tempoEvents.Count > 0;

        var sortedTempos = tempoEvents
            .GroupBy(e => e.Tick)
            .Select(g => g.Last())
            .OrderBy(e => e.Tick)
            .ToList();

        if(sortedTempos.Count == 0 || sortedTempos[0].Tick > 0)
            sortedTempos.Insert(0, new TempoEvent(0, DefaultMicrosecondsPerQuarterNote));

        var tempoMap = new List<TimedTempoEvent>(sortedTempos.Count);
        foreach(var ev in sortedTempos)
        {
            var sec = TicksToSeconds(ev.Tick, ticksPerQuarterNote, sortedTempos);
            if(tempoMap.Count == 0 || Math.Abs(tempoMap[^1].Bpm - ev.Bpm) > 0.01)
                tempoMap.Add(new TimedTempoEvent(ev.Tick, sec, ev.Bpm));
        }

        var notes = rawNotes
            .Select(rn => new MidiNote(
                rn.Pitch,
                rn.Velocity,
                rn.Channel,
                rn.StartTick,
                rn.EndTick,
                TicksToSeconds(rn.StartTick, ticksPerQuarterNote, sortedTempos),
                TicksToSeconds(rn.EndTick, ticksPerQuarterNote, sortedTempos)
            ))
            .Where(n => n.EndSeconds > n.StartSeconds)
            .ToList();

        return new MidiSong
        {
            Format = format,
            TrackCount = trackCount,
            TicksPerQuarterNote = ticksPerQuarterNote,
            HasExplicitTempo = hasExplicitTempo,
            TempoEvents = sortedTempos,
            TempoMap = tempoMap,
            Notes = notes
        };
    }

    private static void ParseTrack(
        byte[] data,
        ref int offset,
        int trackEnd,
        bool includeDrums,
        List<TempoEvent> tempoEvents,
        List<RawNote> rawNotes)
    {
        long tick = 0;
        byte runningStatus = 0;

        var active = new Dictionary<(int Channel, int Pitch), Queue<(long StartTick, int Velocity)>>();

        while(offset < trackEnd)
        {
            var delta = ReadVarLen(data, ref offset, trackEnd);
            tick += delta;

            if(offset >= trackEnd)
                break;

            var statusByte = data[offset];
            byte status;
            if((statusByte & 0x80) != 0)
            {
                status = statusByte;
                offset++;
                if(status < 0xF0)
                    runningStatus = status;
            }
            else
            {
                if(runningStatus == 0)
                    throw new InvalidDataException($"Encountered running-status data byte without prior status at offset {offset}.");
                status = runningStatus;
            }

            if(status == 0xFF)
            {
                if(offset >= trackEnd)
                    break;
                var metaType = data[offset++];
                var metaLen = ReadVarLen(data, ref offset, trackEnd);
                var metaEnd = Math.Min(trackEnd, offset + (int)metaLen);

                if(metaType == 0x51 && metaLen == 3 && offset + 3 <= trackEnd)
                {
                    var mpqn = ((uint)data[offset] << 16) | ((uint)data[offset + 1] << 8) | data[offset + 2];
                    if(mpqn > 0)
                        tempoEvents.Add(new TempoEvent(tick, mpqn));
                }

                offset = metaEnd;
                continue;
            }

            if(status is 0xF0 or 0xF7)
            {
                var sysexLen = ReadVarLen(data, ref offset, trackEnd);
                offset = Math.Min(trackEnd, offset + (int)sysexLen);
                continue;
            }

            var eventType = status & 0xF0;
            var channel = status & 0x0F;

            switch(eventType)
            {
                case 0x80:
                    {
                        if(offset + 2 > trackEnd)
                        { offset = trackEnd; break; }
                        var pitch = data[offset++] & 0x7F;
                        _ = data[offset++] & 0x7F;
                        CloseNote(active, channel, pitch, tick, rawNotes);
                        break;
                    }
                case 0x90:
                    {
                        if(offset + 2 > trackEnd)
                        { offset = trackEnd; break; }
                        var pitch = data[offset++] & 0x7F;
                        var velocity = data[offset++] & 0x7F;

                        if(!includeDrums && channel == 9)
                            break;

                        if(velocity == 0)
                        {
                            CloseNote(active, channel, pitch, tick, rawNotes);
                        }
                        else
                        {
                            var key = (channel, pitch);
                            if(!active.TryGetValue(key, out var queue))
                            {
                                queue = new Queue<(long, int)>();
                                active[key] = queue;
                            }
                            queue.Enqueue((tick, velocity));
                        }
                        break;
                    }
                case 0xA0:
                case 0xB0:
                case 0xE0:
                    offset = Math.Min(trackEnd, offset + 2);
                    break;
                case 0xC0:
                case 0xD0:
                    offset = Math.Min(trackEnd, offset + 1);
                    break;
                default:
                    break;
            }
        }

        foreach(var (key, queue) in active)
        {
            while(queue.Count > 0)
            {
                var (startTick, velocity) = queue.Dequeue();
                if(tick > startTick)
                    rawNotes.Add(new RawNote(key.Pitch, velocity, key.Channel, startTick, tick));
            }
        }
    }

    private static void CloseNote(
        Dictionary<(int Channel, int Pitch), Queue<(long StartTick, int Velocity)>> active,
        int channel,
        int pitch,
        long endTick,
        List<RawNote> rawNotes)
    {
        var key = (channel, pitch);
        if(active.TryGetValue(key, out var queue) && queue.Count > 0)
        {
            var (startTick, velocity) = queue.Dequeue();
            if(endTick > startTick)
                rawNotes.Add(new RawNote(pitch, velocity, channel, startTick, endTick));
        }
    }

    private static double TicksToSeconds(long targetTick, int ticksPerQuarterNote, List<TempoEvent> sortedTempos)
    {
        var seconds = 0.0;
        long prevTick = 0;
        var currentMpqn = sortedTempos[0].MicrosecondsPerQuarterNote;

        for(var i = 1; i < sortedTempos.Count; i++)
        {
            var ev = sortedTempos[i];
            if(ev.Tick >= targetTick)
                break;

            var deltaTicks = ev.Tick - prevTick;
            seconds += deltaTicks * (currentMpqn / 1_000_000.0) / ticksPerQuarterNote;
            prevTick = ev.Tick;
            currentMpqn = ev.MicrosecondsPerQuarterNote;
        }

        var remainingTicks = targetTick - prevTick;
        seconds += remainingTicks * (currentMpqn / 1_000_000.0) / ticksPerQuarterNote;
        return seconds;
    }

    private static uint ReadVarLen(byte[] data, ref int offset, int limit)
    {
        uint value = 0;
        for(var i = 0; i < 4; i++)
        {
            if(offset >= limit)
                throw new InvalidDataException("Unexpected end of MIDI variable-length quantity.");
            var b = data[offset++];
            value = (value << 7) | (uint)(b & 0x7F);
            if((b & 0x80) == 0)
                return value;
        }
        throw new InvalidDataException("MIDI variable-length quantity exceeded 4 bytes.");
    }

    private static uint ReadUInt32BE(byte[] data, ref int offset)
    {
        var v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        offset += 4;
        return v;
    }

    private static ushort ReadUInt16BE(byte[] data, ref int offset)
    {
        var v = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
        offset += 2;
        return v;
    }
}

public static class DesmosGenerator
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public readonly record struct Partial(int Harmonic, double Weight);

    public static List<Partial> GetPartials(TimbrePreset preset, int? maxCountOverride)
    {
        List<Partial> partials = preset switch
        {
            TimbrePreset.SuperBright =>
            [
                new(1, 0.40),
                new(2, 0.90),
                new(3, 0.85),
                new(4, 0.72),
                new(5, 0.60),
                new(6, 0.48),
                new(7, 0.38),
                new(8, 0.30)
            ],
            TimbrePreset.Bright =>
            [
                new(1, 0.68),
                new(2, 0.78),
                new(3, 0.65),
                new(4, 0.50),
                new(5, 0.38)
            ],
            TimbrePreset.Clean =>
            [
                new(1, 0.78),
                new(2, 0.62),
                new(3, 0.40)
            ],
            TimbrePreset.Saw =>
            [
                new(1, 0.85),
                new(2, 0.58),
                new(3, 0.44),
                new(4, 0.35),
                new(5, 0.28),
                new(6, 0.22)
            ],
            TimbrePreset.Square =>
            [
                new(1, 0.85),
                new(3, 0.55),
                new(5, 0.38),
                new(7, 0.26)
            ],
            TimbrePreset.Piano =>
            [
                new(1, 0.90),
                new(2, 0.68),
                new(3, 0.45),
                new(4, 0.28)
            ],
            _ => [new(1, 1.0)]
        };

        return maxCountOverride.HasValue ? [.. partials.Take(Math.Min(maxCountOverride.Value, partials.Count))] : partials;
    }

    public static string GenerateConsoleScript(
        List<MidiNote> notes,
        List<TimedTempoEvent> tempoMap,
        bool hasExplicitTempo,
        CliOptions options,
        string sourceFileName)
    {
        var isSuperBright = options.Timbre == TimbrePreset.SuperBright;
        var attackSec = isSuperBright ? 0.002 : 0.006;
        var releaseSec = isSuperBright ? 0.008 : 0.015;
        var polyExponent = isSuperBright ? "-0.12" : "-0.25";

        var totalDuration = Math.Ceiling(notes.Max(n => n.EndSeconds) * 100.0) / 100.0;
        var partials = GetPartials(options.Timbre, options.HarmonicsOverride);
        var expressions = new List<string>
        {
            BuildExpressionObject(
            latex: "t=0",
            extraProperties:
                $"    slider: {{ hardMin: true, hardMax: true, min: \"0\", max: {JsString(Fmt(totalDuration))}, loopMode: \"LOOP_FORWARD\", animationPeriod: {Math.Max(1000, (int)Math.Round(totalDuration * 1000))} }}"
        )
        };

        if(tempoMap.Count <= 1)
        {
            var bpm = tempoMap.Count == 1 ? tempoMap[0].Bpm : 120.0;
            expressions.Add(BuildExpressionObject($"b_{{pm}}={Fmt(bpm, "0.##")}"));
        }
        else
        {
            var tempoTimes = string.Join(",", tempoMap.Select(tm => Fmt(tm.Seconds, "0.##")));
            var tempoBpms = string.Join(",", tempoMap.Select(tm => Fmt(tm.Bpm, "0.##")));
            expressions.Add(BuildExpressionObject($@"T_{{s}}=\left[{tempoTimes}\right]"));
            expressions.Add(BuildExpressionObject($@"T_{{bpm}}=\left[{tempoBpms}\right]"));
            expressions.Add(BuildExpressionObject(@"b_{pm}=T_{bpm}\left[\operatorname{count}\left(T_{s}\left[T_{s}\le t\right]\right)\right]"));
        }

        if(options.PerNoteMode)
        {
            foreach(var n in notes)
            {
                var start = Fmt(n.StartSeconds, "0.##");
                var end = Fmt(n.EndSeconds, "0.##");
                var baseGain = ComputeBaseGain(n.Velocity, n.FrequencyHz, options.GainScale, isSuperBright);

                foreach(var p in partials)
                {
                    var hFreq = n.FrequencyHz * p.Harmonic;
                    if(hFreq > 12000.0)
                        break;

                    var hGain = Math.Min(baseGain * p.Weight, DesmosMaxGain(hFreq));
                    var gainExpr = options.UseEnvelope
                        ? $@"{Fmt(hGain, "0.###")}\cdot\max\left(0,\min\left(1,\frac{{t-{start}}}{{{Fmt(attackSec, "0.###")}}},\frac{{{end}-t}}{{{Fmt(releaseSec, "0.###")}}}\right)\right)"
                        : Fmt(hGain, "0.###");

                    var latex = $@"\left\{{{start}\le t<{end}:\operatorname{{tone}}\left({Fmt(hFreq, "0.##")},{gainExpr}\right)\right\}}";
                    expressions.Add(BuildExpressionObject(latex));
                }
            }
        }
        else
        {
            var starts = string.Join(",", notes.Select(n => Fmt(n.StartSeconds, "0.##")));
            var ends = string.Join(",", notes.Select(n => Fmt(n.EndSeconds, "0.##")));
            var freqs = string.Join(",", notes.Select(n => Fmt(n.FrequencyHz, "0.##")));
            var gains = string.Join(",", notes.Select(n => Fmt(ComputeBaseGain(n.Velocity, n.FrequencyHz, options.GainScale, isSuperBright), "0.###")));

            expressions.Add(BuildExpressionObject($@"S=\left[{starts}\right]"));
            expressions.Add(BuildExpressionObject($@"E=\left[{ends}\right]"));
            expressions.Add(BuildExpressionObject($@"F=\left[{freqs}\right]"));
            expressions.Add(BuildExpressionObject($@"G=\left[{gains}\right]"));

            expressions.Add(BuildExpressionObject(@"I=\left[1...\operatorname{count}\left(S\right)\right]\left[S\le t<E\right]"));
            expressions.Add(BuildExpressionObject(@"f_{0}=F\left[I\right]"));

            var polyNorm = $@"\max\left(1,\operatorname{{count}}\left(I\right)\right)^{{{polyExponent}}}";

            var fadeWindow = options.UseEnvelope
                ? $@"\cdot\max\left(0,\min\left(1,\frac{{t-S\left[I\right]}}{{{Fmt(attackSec, "0.###")}}},\frac{{E\left[I\right]-t}}{{{Fmt(releaseSec, "0.###")}}}\right)\right)"
                : "";

            expressions.Add(BuildExpressionObject($@"g_{{0}}=G\left[I\right]\cdot {polyNorm}{fadeWindow}"));

            foreach(var p in partials)
            {
                var weight = Fmt(p.Weight, "0.##");
                var freqExpr = p.Harmonic == 1 ? "f_{0}" : $"{p.Harmonic}f_{{0}}";
                var rawGain = $"{weight}g_{{0}}";
                var safeGain = $@"\min\left(10,\frac{{660}}{{{freqExpr}}},{rawGain}\right)";

                expressions.Add(BuildExpressionObject($@"\operatorname{{tone}}\left({freqExpr},{safeGain}\right)"));
            }
        }

        var bpmComment = !hasExplicitTempo
            ? "120 (default, no Set Tempo event)"
            : tempoMap.Count == 1
                ? Fmt(tempoMap[0].Bpm, "0.##")
                : $"{Fmt(tempoMap.Min(x => x.Bpm), "0.##")}-{Fmt(tempoMap.Max(x => x.Bpm), "0.##")} ({tempoMap.Count} changes)";

        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        var sb = new StringBuilder();
        sb.AppendLine($"// Made with MidiToDesmos v{version}");
        sb.AppendLine($"// Generated from: {sourceFileName}");
        sb.AppendLine($"// Notes: {notes.Count} | Duration: {Fmt(totalDuration, "0.00")}s | BPM: {bpmComment} | Timbre: {options.Timbre.ToString().ToLowerInvariant()} ({partials.Count} partials)");
        sb.AppendLine("// Steps on getting it to work after pasting:");
        sb.AppendLine("// Unmute desmos audio with Alt+M and press play on slider t.");
        sb.AppendLine("state = Calc.getState();");
        sb.AppendLine("state = Calc.getState();");
        sb.AppendLine("state.expressions.list = [];");
        sb.AppendLine($"state.expressions.list.push({{ type: \"text\", text: \"Made with MidiToDesmos! (v{version})\" }});");
        sb.AppendLine($"state.expressions.list.push({{ type: \"text\", text: \"Learn more at:\\nhttps://github.com/thechikochips/MidiToDesmos/\" }});");
        sb.AppendLine("state.expressions.list.push(");
        sb.AppendLine(string.Join(",\n", expressions));
        sb.AppendLine(");");
        sb.AppendLine("Calc.setState(state);");
        return sb.ToString();
    }

    private static double ComputeBaseGain(int velocity, double frequencyHz, double gainScale, bool isSuperBright)
    {
        var normalized = Math.Clamp(velocity / 127.0, 0.0, 1.0) * gainScale;
        var bassTrim = isSuperBright
            ? (frequencyHz < 380.0 ? Math.Clamp(Math.Pow(frequencyHz / 380.0, 1.35), 0.18, 1.0) : 1.0)
            : (frequencyHz < 300.0 ? Math.Clamp(Math.Pow(frequencyHz / 300.0, 0.9), 0.30, 1.0) : 1.0);
        return Math.Min(normalized * bassTrim, DesmosMaxGain(frequencyHz));
    }

    private static double DesmosMaxGain(double frequencyHz) =>
        Math.Min(10.0, 660.0 / Math.Max(frequencyHz, 20.0));

    private static string BuildExpressionObject(string latex, string? extraProperties = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("  {");
        sb.AppendLine("    type: \"expression\",");
        if(extraProperties is not null)
        {
            sb.AppendLine($"    latex: {JsString(latex)},");
            sb.AppendLine(extraProperties);
        }
        else
        {
            sb.AppendLine($"    latex: {JsString(latex)}");
        }
        sb.Append("  }");
        return sb.ToString();
    }

    private static string JsString(string value) => JsonSerializer.Serialize(value);

    private static string Fmt(double value, string format = "0.###") => value.ToString(format, Inv);
}
