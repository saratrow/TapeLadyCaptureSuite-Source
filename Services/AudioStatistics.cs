using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace TapeLadyCaptureSuite.Services;

internal sealed record AudioMeasurement(
    double LeftPeakDb,
    double LeftRmsDb,
    double RightPeakDb,
    double RightRmsDb,
    long Timestamp,
    double? MediaStartSeconds = null,
    long SegmentGeneration = 0)
{
    public bool IsFresh(TimeSpan maximumAge)
    {
        TimeSpan age = Stopwatch.GetElapsedTime(Timestamp);
        return age >= TimeSpan.Zero && age <= maximumAge;
    }

    public bool HasMeaningfulActivity =>
        LeftRmsDb > -55 || RightRmsDb > -55 || LeftPeakDb > -45 || RightPeakDb > -45;

    public bool IsDigitalSilence =>
        double.IsNegativeInfinity(LeftPeakDb) && double.IsNegativeInfinity(LeftRmsDb) &&
        double.IsNegativeInfinity(RightPeakDb) && double.IsNegativeInfinity(RightRmsDb);
}

internal enum RecordingAudioAvailability
{
    Waiting,
    Unavailable,
    Available
}

internal static class RecordingAudioMonitoring
{
    public static RecordingAudioAvailability GetAvailability(
        AudioMeasurement? measurement, TimeSpan maximumAge, TimeSpan recordingElapsed, TimeSpan gracePeriod)
    {
        if (measurement is not null && measurement.IsFresh(maximumAge))
        {
            return RecordingAudioAvailability.Available;
        }
        return recordingElapsed < gracePeriod
            ? RecordingAudioAvailability.Waiting
            : RecordingAudioAvailability.Unavailable;
    }
}

internal enum DirectShowClockFailure
{
    None,
    Malformed,
    DelayedLog,
    GraphMismatch,
    DeviceTimestampAhead,
    ClockUnavailable
}

internal static class DirectShowAudioClock
{
    private const double ClockToleranceSeconds = 0.25;
    private const double ConservativeClockBiasSeconds = 0.75;
    private static readonly Regex PacketClockPattern = new(
        @"passing through packet of type (audio|video).*? timestamp\s+(\d+).*? graph timestamp\s+(\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool TryValidatePacket(string line, long referenceTime, DateTime localNow)
        => ValidatePacket(line, referenceTime, localNow) == DirectShowClockFailure.None;

    public static DirectShowClockFailure ValidatePacket(string line, long referenceTime, DateTime localNow)
    {
        Match packet = PacketClockPattern.Match(line);
        if (!packet.Success || line.Length < 23 ||
            !DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime loggedAt) ||
            !long.TryParse(packet.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long chosen) ||
            !long.TryParse(packet.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long graph))
            return DirectShowClockFailure.Malformed;
        double logDelay = (localNow - loggedAt).TotalSeconds;
        double graphAge = (referenceTime - graph) / 10_000_000d;
        double chosenAhead = (chosen - referenceTime) / 10_000_000d;
        if (logDelay < -0.002 || logDelay > ClockToleranceSeconds) return DirectShowClockFailure.DelayedLog;
        if (graphAge < -ClockToleranceSeconds || graphAge > ClockToleranceSeconds) return DirectShowClockFailure.GraphMismatch;
        return chosenAhead > ClockToleranceSeconds ? DirectShowClockFailure.DeviceTimestampAhead : DirectShowClockFailure.None;
    }

    public static bool TryGetReferenceOrigin(string line, long segmentStart, long arrival,
        long referenceSampleTicks, long referenceTime, out long origin)
    {
        origin = 0;
        if (segmentStart == 0 || arrival < segmentStart || referenceSampleTicks < segmentStart ||
            referenceSampleTicks > arrival || referenceTime <= 0 ||
            !TryParseStart(line, out double seconds))
            return false;
        double ticks = referenceSampleTicks +
            (seconds - referenceTime / 10_000_000d - ConservativeClockBiasSeconds) * Stopwatch.Frequency;
        if (!double.IsFinite(ticks) || ticks < segmentStart || ticks > arrival || ticks > long.MaxValue)
            return false;
        origin = (long)Math.Floor(ticks);
        return true;
    }

    public static bool TryGetOrigin(string line, long segmentStart, long arrival, out long origin)
    {
        origin = 0;
        if (segmentStart == 0 || arrival < segmentStart || !TryParseStart(line, out double seconds))
            return false;

        long candidate = (long)Math.Round(seconds * Stopwatch.Frequency);
        if (candidate < segmentStart || candidate > arrival)
        {
            return false;
        }
        origin = candidate;
        return true;
    }

    private static bool TryParseStart(string line, out double seconds)
    {
        seconds = 0;
        int duration = line.IndexOf("Duration:", StringComparison.Ordinal);
        int position = line.IndexOf("start:", StringComparison.Ordinal);
        if (duration < 0 || position < duration) return false;
        string value = line[(position + "start:".Length)..].TrimStart().Split(',', ' ', '\t')[0];
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) &&
            double.IsFinite(seconds) && seconds > 0 && seconds <= (double)long.MaxValue / Stopwatch.Frequency;
    }
}

[ComImport, Guid("56A86897-0AD4-11CE-B03A-0020AF0BA770"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDirectShowReferenceClock
{
    [PreserveSig]
    int GetTime(out long time);
}

internal sealed class DirectShowSystemClock : IDisposable
{
    private readonly object _instance;
    private readonly IDirectShowReferenceClock _clock;

    public DirectShowSystemClock()
    {
        Type type = Type.GetTypeFromCLSID(new Guid("E436EBB1-524F-11CE-9F53-0020AF0BA770"), throwOnError: true)!;
        _instance = Activator.CreateInstance(type) ?? throw new COMException("DirectShow system clock unavailable.");
        _clock = (IDirectShowReferenceClock)_instance;
    }

    public bool TrySample(out long timestamp, out long referenceTime)
    {
        timestamp = Stopwatch.GetTimestamp();
        return _clock.GetTime(out referenceTime) >= 0;
    }

    public void Dispose() => Marshal.ReleaseComObject(_instance);
}

internal sealed class AudioStatisticsParser
{
    private readonly double?[] _values = new double?[4];
    private double? _mediaStartSeconds;
    public bool InvalidWindow { get; private set; }

    public AudioMeasurement? Parse(string line)
    {
        if (!line.Contains("Parsed_ametadata_", StringComparison.Ordinal))
        {
            return null;
        }

        if (line.Contains("] frame:", StringComparison.Ordinal))
        {
            Array.Clear(_values);
            _mediaStartSeconds = null;
            InvalidWindow = false;
            int position = line.IndexOf("pts_time:", StringComparison.Ordinal);
            if (position >= 0)
            {
                string timeText = line[(position + "pts_time:".Length)..].Trim().Split(' ', '\t')[0];
                if (double.TryParse(timeText, NumberStyles.Float, CultureInfo.InvariantCulture, out double time) &&
                    double.IsFinite(time) && time >= 0)
                {
                    _mediaStartSeconds = time;
                }
            }
            return null;
        }

        int keyStart = line.IndexOf("lavfi.astats.", StringComparison.Ordinal);
        if (keyStart < 0)
        {
            return null;
        }

        string entry = line[keyStart..].Trim();
        int separator = entry.IndexOf('=');
        if (separator < 0)
        {
            return null;
        }

        int index = entry[..separator] switch
        {
            "lavfi.astats.1.Peak_level" => 0,
            "lavfi.astats.1.RMS_level" => 1,
            "lavfi.astats.2.Peak_level" => 2,
            "lavfi.astats.2.RMS_level" => 3,
            _ => -1
        };
        if (index < 0)
        {
            return null;
        }

        string text = entry[(separator + 1)..];
        if (string.Equals(text, "-inf", StringComparison.OrdinalIgnoreCase))
        {
            _values[index] = double.NegativeInfinity;
        }
        else if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                 double.IsFinite(value) && value >= -1000 && value <= 100)
        {
            _values[index] = value;
        }
        else
        {
            Array.Clear(_values);
            InvalidWindow = true;
            return null;
        }

        if (_values.Any(value => !value.HasValue))
        {
            return null;
        }

        var result = new AudioMeasurement(
            _values[0]!.Value, _values[1]!.Value,
            _values[2]!.Value, _values[3]!.Value,
            Stopwatch.GetTimestamp(), _mediaStartSeconds);
        Array.Clear(_values);
        return result;
    }

    public static AudioMeasurement? VerifyRecordingFreshness(
        AudioMeasurement measurement, long mediaOrigin, TimeSpan maximumAge)
    {
        if (mediaOrigin == 0 || !measurement.MediaStartSeconds.HasValue ||
            !double.IsFinite(measurement.MediaStartSeconds.Value) ||
            measurement.MediaStartSeconds.Value < 0)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        long arrival = measurement.Timestamp;
        double start = measurement.MediaStartSeconds.Value;
        if (arrival < mediaOrigin || arrival > now ||
            start > Stopwatch.GetElapsedTime(mediaOrigin, arrival).TotalSeconds ||
            Stopwatch.GetElapsedTime(mediaOrigin, now).TotalSeconds - start > maximumAge.TotalSeconds)
        {
            return null;
        }

        // PTS identifies the beginning of the statistics window, not its arrival or end.
        // Dating the entire window from that boundary conservatively includes buffering delay.
        long startTicks = mediaOrigin + (long)(start * Stopwatch.Frequency);
        return measurement with { Timestamp = Math.Min(arrival, startTicks) };
    }
}
