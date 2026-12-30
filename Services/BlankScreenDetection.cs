using System.Drawing;
using System.Diagnostics;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal enum BlankClassification
{
    Unknown,
    Content,
    BlankCandidate,
    ProfileTransition
}

internal sealed record BlankFrameFeatures(
    double Red, double Green, double Blue,
    double ColorVariation, double EdgeDetail,
    double? FrameDifference, byte[] Samples);

internal sealed record BlankFrameAssessment(BlankClassification Classification, Guid? ProfileId);

internal static class BlankScreenDetection
{
    public static bool AudioMatches(BlankAudioCalibration? calibration, AudioSourceInfo? source, AudioMeasurement? audio)
    {
        if (calibration?.Source is null || source is null || source.Kind == AudioSourceKind.None ||
            !calibration.Source.Matches(source) || !ValidCalibration(calibration) ||
            audio is null || !ValidAudio(audio) || audio.HasMeaningfulActivity)
        {
            return false;
        }

        return audio.LeftPeakDb <= calibration.LeftPeakDb + 6 &&
               audio.RightPeakDb <= calibration.RightPeakDb + 6 &&
               audio.LeftRmsDb <= calibration.LeftRmsDb + 3 &&
               audio.RightRmsDb <= calibration.RightRmsDb + 3;
    }

    public static string? BlockReason(bool enabled, bool calibrating, BlankScreenProfile? profile,
        AudioSourceInfo? source, BlankClassification classification, long frameTimestamp,
        AudioMeasurement? audio, TimeSpan maximumAge, bool requireStable)
    {
        if (!enabled) return "auto-stop disabled";
        if (calibrating) return "calibration in progress";
        if (requireStable && classification != BlankClassification.BlankCandidate) return "video not stable blank";
        if (profile is null) return "no matching active profile";
        if (frameTimestamp == 0) return "video unavailable";
        TimeSpan frameAge = Stopwatch.GetElapsedTime(frameTimestamp);
        if (frameAge < TimeSpan.Zero || frameAge > maximumAge) return "video stale";
        if (audio is null) return "audio unavailable or invalid";
        if (!audio.IsFresh(maximumAge)) return "audio stale";
        if (profile.AudioCalibration is null) return "blank screen needs learning";
        if (profile.AudioCalibration.Source is null || source is null ||
            !profile.AudioCalibration.Source.Matches(source)) return "blank screen needs learning for this audio source";
        if (!ValidCalibration(profile.AudioCalibration)) return "blank screen needs learning";
        if (!ValidAudio(audio)) return "audio measurement invalid";
        if (audio.HasMeaningfulActivity) return "meaningful audio activity";
        if (!AudioMatches(profile.AudioCalibration, source, audio)) return "audio exceeds calibrated background";
        return null;
    }

    public static bool ValidCalibration(BlankAudioCalibration? calibration) =>
        calibration?.Source is not null &&
        ValidFloor(calibration.LeftPeakDb, -51) && ValidFloor(calibration.RightPeakDb, -51) &&
        ValidFloor(calibration.LeftRmsDb, -58) && ValidFloor(calibration.RightRmsDb, -58) &&
        calibration.LeftRmsDb <= calibration.LeftPeakDb && calibration.RightRmsDb <= calibration.RightPeakDb;

    public static bool ValidAudio(AudioMeasurement? audio) => audio is not null &&
        ValidChannel(audio.LeftPeakDb, audio.LeftRmsDb) && ValidChannel(audio.RightPeakDb, audio.RightRmsDb);

    private static bool ValidFloor(double value, double maximum) =>
        double.IsFinite(value) && value >= -120 && value <= maximum;

    private static bool ValidLevel(double value) =>
        double.IsNegativeInfinity(value) || (double.IsFinite(value) && value >= -1000 && value <= 100);

    private static bool ValidChannel(double peak, double rms) =>
        ValidLevel(peak) && ValidLevel(rms) && rms <= peak + 0.0001;

    public static BlankAudioCalibration? LearnAudio(IReadOnlyList<AudioMeasurement> measurements, AudioSourceInfo? source)
    {
        if (source is null || source.Kind == AudioSourceKind.None || measurements.Count < 5 ||
            measurements.Any(item => !ValidChannel(item.LeftPeakDb, item.LeftRmsDb) ||
                !ValidChannel(item.RightPeakDb, item.RightRmsDb) || item.HasMeaningfulActivity))
            return null;

        double Floor(double value) => Math.Max(-120, value);
        bool Stable(Func<AudioMeasurement, double> select, double maximumRange) =>
            measurements.Max(item => Floor(select(item))) - measurements.Min(item => Floor(select(item))) <= maximumRange;
        if (!Stable(item => item.LeftPeakDb, 12) || !Stable(item => item.RightPeakDb, 12) ||
            !Stable(item => item.LeftRmsDb, 6) || !Stable(item => item.RightRmsDb, 6))
            return null;
        var result = new BlankAudioCalibration
        {
            Source = AudioSourcePreference.From(source),
            LeftPeakDb = measurements.Max(item => Floor(item.LeftPeakDb)),
            LeftRmsDb = measurements.Max(item => Floor(item.LeftRmsDb)),
            RightPeakDb = measurements.Max(item => Floor(item.RightPeakDb)),
            RightRmsDb = measurements.Max(item => Floor(item.RightRmsDb))
        };
        if (!ValidFloor(result.LeftPeakDb, -51) || !ValidFloor(result.RightPeakDb, -51) ||
            !ValidFloor(result.LeftRmsDb, -58) || !ValidFloor(result.RightRmsDb, -58))
            return null;
        return result;
    }

    public static BlankFrameFeatures Analyze(Bitmap frame, BlankFrameFeatures? previous)
    {
        const int columns = 32;
        const int rows = 24;
        var samples = new byte[columns * rows * 3];
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                Color pixel = frame.GetPixel(
                    Math.Min(frame.Width - 1, (x * frame.Width + frame.Width / 2) / columns),
                    Math.Min(frame.Height - 1, (y * frame.Height + frame.Height / 2) / rows));
                int offset = (y * columns + x) * 3;
                samples[offset] = pixel.R;
                samples[offset + 1] = pixel.G;
                samples[offset + 2] = pixel.B;
            }
        }
        return AnalyzeSamples(samples, previous);
    }

    public static BlankFrameFeatures AnalyzeSamples(byte[] samples, BlankFrameFeatures? previous)
    {
        const int columns = 32;
        const int rows = 24;
        if (samples.Length != columns * rows * 3)
            throw new ArgumentException("Expected a 32 by 24 RGB frame.", nameof(samples));
        double[] sums = new double[3];
        double[] squares = new double[3];
        double edges = 0;
        double difference = 0;
        int edgeCount = 0;

        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                int offset = (y * columns + x) * 3;
                for (int channel = 0; channel < 3; channel++)
                {
                    int value = samples[offset + channel];
                    sums[channel] += value;
                    squares[channel] += value * value;
                    if (x > 0)
                    {
                        edges += Math.Abs(value - samples[offset - 3 + channel]);
                        edgeCount++;
                    }
                    if (y > 0)
                    {
                        edges += Math.Abs(value - samples[offset - columns * 3 + channel]);
                        edgeCount++;
                    }
                    if (previous is not null && previous.Samples.Length == samples.Length)
                    {
                        difference += Math.Abs(value - previous.Samples[offset + channel]);
                    }
                }
            }
        }

        int count = columns * rows;
        double variation = 0;
        for (int channel = 0; channel < 3; channel++)
        {
            double mean = sums[channel] / count;
            variation += Math.Sqrt(Math.Max(0, squares[channel] / count - mean * mean));
        }

        return new BlankFrameFeatures(
            sums[0] / count, sums[1] / count, sums[2] / count,
            variation / 3, edges / edgeCount,
            previous is null ? null : difference / samples.Length, samples);
    }

    public static BlankClassification Classify(BlankFrameFeatures frame, BlankScreenProfile? profile)
    {
        if (profile is null)
        {
            return BlankClassification.Unknown;
        }

        BlankClassification result = Assess(frame, [profile], null).Classification;
        return result == BlankClassification.ProfileTransition ? BlankClassification.Content : result;
    }

    public static BlankFrameAssessment Assess(
        BlankFrameFeatures frame, IReadOnlyList<BlankScreenProfile> profiles, Guid? preferredProfileId)
    {
        if (!frame.FrameDifference.HasValue || !profiles.Any(profile => profile.Version == 1))
        {
            return new BlankFrameAssessment(BlankClassification.Unknown, null);
        }

        BlankScreenProfile? match = profiles.FirstOrDefault(profile =>
            profile.Id == preferredProfileId && MatchesAppearance(frame, profile))
            ?? profiles.FirstOrDefault(profile => MatchesAppearance(frame, profile));
        if (match is null)
        {
            return new BlankFrameAssessment(BlankClassification.Content, null);
        }
        return new BlankFrameAssessment(
            frame.FrameDifference.Value <= 3 ? BlankClassification.BlankCandidate : BlankClassification.ProfileTransition,
            match.Id);
    }

    private static bool MatchesAppearance(BlankFrameFeatures frame, BlankScreenProfile profile) =>
        profile.Version == 1 &&
        Math.Abs(frame.Red - profile.Red) <= 8 &&
        Math.Abs(frame.Green - profile.Green) <= 8 &&
        Math.Abs(frame.Blue - profile.Blue) <= 8 &&
        frame.ColorVariation <= Math.Min(18, profile.ColorVariation + 4) &&
        frame.EdgeDetail <= Math.Min(18, profile.EdgeDetail + 4);

    public static bool HasFreshEvidence(
        bool enabled, bool profileValid, BlankClassification classification,
        long frameTimestamp, AudioMeasurement? audio, TimeSpan maximumAge)
    {
        if (!enabled || !profileValid || classification != BlankClassification.BlankCandidate ||
            frameTimestamp == 0 || audio is null)
        {
            return false;
        }
        TimeSpan frameAge = Stopwatch.GetElapsedTime(frameTimestamp);
        return frameAge >= TimeSpan.Zero && frameAge <= maximumAge &&
               audio.IsFresh(maximumAge) && audio.IsDigitalSilence;
    }

    public static bool HasContinuousFrames(long previous, long current, TimeSpan maximumAge) =>
        previous != 0 && current > previous && Stopwatch.GetElapsedTime(previous, current) <= maximumAge;

    public static bool HadAudioActivity(long blankStarted, long lastAudioActivity) =>
        blankStarted != 0 && lastAudioActivity >= blankStarted;
}

internal sealed class BlankScreenTimer
{
    private long _started;
    private long _runningSince;
    private long _elapsedTicks;
    private Guid? _transitionTarget;

    public bool IsActive => _started != 0;
    public bool IsTransitioning => _transitionTarget.HasValue;
    public Guid? LastProfileId { get; private set; }
    public Guid? AudioProfileId => _transitionTarget ?? LastProfileId;

    public string? ObserveAudio(AudioMeasurement? audio, BlankScreenProfile? profile,
        AudioSourceInfo? source, long segmentGeneration, TimeSpan maximumAge)
    {
        if (!IsActive) return null;
        if (audio is null || audio.SegmentGeneration != segmentGeneration || !audio.IsFresh(maximumAge))
        {
            Reset();
            return "audio unavailable, invalid, stale, or wrong session";
        }
        if (!BlankScreenDetection.AudioMatches(profile?.AudioCalibration, source, audio))
        {
            Reset();
            if (!BlankScreenDetection.ValidCalibration(profile?.AudioCalibration)) return "audio calibration missing or invalid";
            if (!BlankScreenDetection.ValidAudio(audio)) return "audio measurement invalid";
            if (audio.HasMeaningfulActivity) return "meaningful audio activity";
            return "audio exceeds calibrated background";
        }
        return null;
    }

    public void ValidateEvidence(bool freshEvidence, long lastAudioActivity)
    {
        if (!freshEvidence || BlankScreenDetection.HadAudioActivity(_started, lastAudioActivity))
        {
            Reset();
        }
    }

    public void Update(BlankFrameAssessment assessment, bool contentDetected, bool freshEvidence,
        long lastAudioActivity, long now)
    {
        ValidateEvidence(freshEvidence, lastAudioActivity);
        if (!freshEvidence || !contentDetected || now <= 0)
        {
            Reset();
            return;
        }

        if (assessment.Classification == BlankClassification.BlankCandidate && assessment.ProfileId.HasValue)
        {
            if (IsTransitioning && assessment.ProfileId != _transitionTarget)
            {
                Reset();
            }
            if (!IsActive)
            {
                _started = now;
                _runningSince = now;
            }
            else if (IsTransitioning)
            {
                _runningSince = now;
            }
            LastProfileId = assessment.ProfileId;
            _transitionTarget = null;
            return;
        }

        if (assessment.Classification == BlankClassification.ProfileTransition && assessment.ProfileId.HasValue &&
            IsActive && !IsTransitioning && assessment.ProfileId != LastProfileId && now >= _runningSince)
        {
            _elapsedTicks += now - _runningSince;
            _runningSince = 0;
            _transitionTarget = assessment.ProfileId;
            return;
        }

        Reset();
    }

    public TimeSpan GetElapsed(long now)
    {
        if (!IsActive) return TimeSpan.Zero;
        long ticks = _elapsedTicks + (_runningSince != 0 && now >= _runningSince ? now - _runningSince : 0);
        return TimeSpan.FromSeconds((double)ticks / Stopwatch.Frequency);
    }

    public bool ShouldStop(bool contentDetected, bool freshEvidence, TimeSpan duration, long now) =>
        contentDetected && freshEvidence && IsActive && !IsTransitioning && GetElapsed(now) >= duration;

    public void Reset()
    {
        _started = 0;
        _runningSince = 0;
        _elapsedTicks = 0;
        _transitionTarget = null;
        LastProfileId = null;
    }
}
