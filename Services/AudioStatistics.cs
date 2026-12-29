using System.Diagnostics;
using System.Globalization;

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

internal static class DirectShowAudioClock
{
    public static bool TryGetOrigin(string line, long segmentStart, long arrival, out long origin)
    {
        origin = 0;
        if (segmentStart == 0 || arrival < segmentStart ||
            !line.TrimStart().StartsWith("Duration:", StringComparison.Ordinal))
        {
            return false;
        }

        int position = line.IndexOf("start:", StringComparison.Ordinal);
        if (position < 0)
        {
            return false;
        }
        string value = line[(position + "start:".Length)..].TrimStart().Split(',', ' ', '\t')[0];
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
            !double.IsFinite(seconds) || seconds <= 0 ||
            seconds > (double)long.MaxValue / Stopwatch.Frequency)
        {
            return false;
        }

        long candidate = (long)Math.Round(seconds * Stopwatch.Frequency);
        if (candidate < segmentStart || candidate > arrival)
        {
            return false;
        }
        origin = candidate;
        return true;
    }
}

internal sealed class AudioStatisticsParser
{
    private readonly double?[] _values = new double?[4];
    private double? _mediaStartSeconds;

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
