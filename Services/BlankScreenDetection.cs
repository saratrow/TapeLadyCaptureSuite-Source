using System.Drawing;
using System.Diagnostics;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal enum BlankClassification
{
    Unknown,
    Content,
    BlankCandidate
}

internal sealed record BlankFrameFeatures(
    double Red, double Green, double Blue,
    double ColorVariation, double EdgeDetail,
    double? FrameDifference, byte[] Samples);

internal static class BlankScreenDetection
{
    public static BlankFrameFeatures Analyze(Bitmap frame, BlankFrameFeatures? previous)
    {
        const int columns = 32;
        const int rows = 24;
        var samples = new byte[columns * rows * 3];
        double[] sums = new double[3];
        double[] squares = new double[3];
        double edges = 0;
        double difference = 0;
        int edgeCount = 0;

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
        if (profile is null || profile.Version != 1 || !frame.FrameDifference.HasValue)
        {
            return BlankClassification.Unknown;
        }

        bool matches = Math.Abs(frame.Red - profile.Red) <= 8 &&
                       Math.Abs(frame.Green - profile.Green) <= 8 &&
                       Math.Abs(frame.Blue - profile.Blue) <= 8 &&
                       frame.ColorVariation <= Math.Min(18, profile.ColorVariation + 4) &&
                       frame.EdgeDetail <= Math.Min(18, profile.EdgeDetail + 4) &&
                       frame.FrameDifference.Value <= 3;
        return matches ? BlankClassification.BlankCandidate : BlankClassification.Content;
    }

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
