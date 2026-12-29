using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal static class RecordingQualityPolicy
{
    public static bool IsUnresolved(CaptureHistoryItem item)
    {
        RecordingQualityResult? quality = item.Quality;
        if (quality is null || quality.AwaitingFinalization ||
            quality.State is not (QualityState.Passed or QualityState.Warning) ||
            !quality.AnalyzedAt.HasValue || !quality.HasVideo ||
            (quality.AudioExpected && !quality.HasAudio) ||
            (quality.State == QualityState.Passed && (quality.SilenceWarning || quality.OtherWarning)) ||
            (quality.State == QualityState.Warning && !quality.SilenceWarning && !quality.OtherWarning))
        {
            return true;
        }
        if (!MatchesFile(item, quality))
        {
            return true;
        }
        return quality.OtherWarning || (quality.SilenceWarning && !quality.SilentSourceVerified);
    }

    public static bool MatchesFile(CaptureHistoryItem item, RecordingQualityResult quality)
    {
        try
        {
            var file = new FileInfo(item.OutputPath);
            return file.Exists && file.Length == quality.FileSizeBytes && file.LastWriteTimeUtc == quality.FileModifiedUtc;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    public static List<CaptureHistoryItem> UnresolvedForProject(
        CustomerProject project, IEnumerable<CaptureHistoryItem> history) =>
        history.Where(item => item.ProjectId == project.Id && IsUnresolved(item)).ToList();

    public static bool CanRecoverPromotedRecording(CaptureHistoryItem item)
    {
        RecordingQualityResult? quality = item.Quality;
        if (quality is not { AwaitingFinalization: true } ||
            string.IsNullOrWhiteSpace(quality.PromotionStagingPath) ||
            File.Exists(quality.PromotionStagingPath))
        {
            return false;
        }
        try
        {
            var output = new FileInfo(item.OutputPath);
            return output.Exists && output.Length == quality.PromotionSizeBytes &&
                output.LastWriteTimeUtc == quality.PromotionModifiedUtc &&
                !(quality.PreviousSizeBytes == quality.PromotionSizeBytes &&
                  quality.PreviousModifiedUtc == quality.PromotionModifiedUtc);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }
}

internal sealed class RecordingQualityService
{
    public async Task<RecordingQualityResult> AnalyzeAsync(
        string ffmpegPath, string path, bool audioExpected, CancellationToken cancellationToken)
    {
        var result = new RecordingQualityResult { AudioExpected = audioExpected };
        var original = new FileInfo(path);
        if (!original.Exists || original.Length == 0)
        {
            throw new FileNotFoundException("The recording is missing or empty.", path);
        }
        long length = original.Length;
        DateTime modified = original.LastWriteTimeUtc;
        string probePath = Path.Combine(Path.GetDirectoryName(ffmpegPath) ?? "", "ffprobe.exe");
        if (!File.Exists(probePath))
        {
            throw new FileNotFoundException("ffprobe is required for recording quality analysis.", probePath);
        }

        var probeInfo = NewProcess(probePath);
        foreach (string argument in new[] { "-v", "error", "-show_entries", "stream=codec_type,duration,channels:format=duration", "-of", "json", path })
        {
            probeInfo.ArgumentList.Add(argument);
        }
        string probeOutput = await RunProbeAsync(probeInfo, cancellationToken);
        using JsonDocument document = JsonDocument.Parse(probeOutput);
        if (!document.RootElement.TryGetProperty("streams", out JsonElement streams))
        {
            throw new InvalidDataException("ffprobe returned no stream information.");
        }
        foreach (JsonElement stream in streams.EnumerateArray())
        {
            string? type = stream.TryGetProperty("codec_type", out JsonElement typeElement) ? typeElement.GetString() : null;
            double? duration = ReadDuration(stream);
            if (type == "video")
            {
                result.HasVideo = true;
                result.VideoDurationSeconds ??= duration;
            }
            else if (type == "audio")
            {
                result.HasAudio = true;
                result.AudioDurationSeconds ??= duration;
            }
        }
        if (!result.HasVideo)
        {
            result.State = QualityState.Failed;
            result.OtherWarning = true;
            result.Details = "No video stream found.";
            return result;
        }
        if (!result.HasAudio)
        {
            result.OtherWarning = audioExpected;
            result.SilenceWarning = !audioExpected;
        }

        var info = NewProcess(ffmpegPath);
        foreach (string argument in new[] { "-hide_banner", "-nostats", "-v", "info", "-xerror", "-threads", "1", "-filter_threads", "1", "-i", path, "-map", "0:v:0" })
        {
            info.ArgumentList.Add(argument);
        }
        if (result.HasAudio)
        {
            info.ArgumentList.Add("-map");
            info.ArgumentList.Add("0:a:0");
            info.ArgumentList.Add("-af");
            info.ArgumentList.Add("aresample=48000,aformat=channel_layouts=stereo,asetnsamples=n=48000:p=0," +
                "astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print");
        }
        info.ArgumentList.Add("-progress");
        info.ArgumentList.Add("pipe:1");
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("null");
        info.ArgumentList.Add("-");

        var parser = new AudioStatisticsParser();
        int samples = 0;
        int silentRun = 0;
        int silentStart = 0;
        int leftRun = 0, leftStart = 0, rightRun = 0, rightStart = 0, activeWindows = 0;
        double leftPower = 0, rightPower = 0;
        double leftPeak = -120, rightPeak = -120;
        long decodedVideoFrames = await RunDecodeAsync(info, line =>
        {
            AudioMeasurement? measurement = parser.Parse(line);
            if (measurement is null)
            {
                return;
            }
            samples++;
            double leftRms = Math.Max(-120, measurement.LeftRmsDb);
            double rightRms = Math.Max(-120, measurement.RightRmsDb);
            leftPower += Math.Pow(10, leftRms / 10);
            rightPower += Math.Pow(10, rightRms / 10);
            leftPeak = Math.Max(leftPeak, measurement.LeftPeakDb);
            rightPeak = Math.Max(rightPeak, measurement.RightPeakDb);
            if (measurement.LeftRmsDb <= -55 && measurement.LeftPeakDb <= -45)
            {
                if (leftRun == 0) leftStart = samples - 1;
                leftRun++;
            }
            else
            {
                AddSilentSection(result, leftStart, leftRun, "Left");
                leftRun = 0;
            }
            if (measurement.RightRmsDb <= -55 && measurement.RightPeakDb <= -45)
            {
                if (rightRun == 0) rightStart = samples - 1;
                rightRun++;
            }
            else
            {
                AddSilentSection(result, rightStart, rightRun, "Right");
                rightRun = 0;
            }
            if (!measurement.HasMeaningfulActivity)
            {
                if (silentRun == 0) silentStart = samples - 1;
                silentRun++;
            }
            else
            {
                activeWindows++;
                AddSilentSection(result, silentStart, silentRun, "Both");
                silentRun = 0;
            }
        }, cancellationToken);
        if (decodedVideoFrames <= 0)
        {
            throw new InvalidDataException("No video frames could be decoded.");
        }
        AddSilentSection(result, silentStart, silentRun, "Both");
        AddSilentSection(result, leftStart, leftRun, "Left");
        AddSilentSection(result, rightStart, rightRun, "Right");

        if (result.HasAudio)
        {
            if (samples == 0)
            {
                throw new InvalidDataException("No decoded audio statistics were produced.");
            }
            result.LeftPeakDb = leftPeak;
            result.RightPeakDb = rightPeak;
            result.LeftRmsDb = 10 * Math.Log10(leftPower / samples);
            result.RightRmsDb = 10 * Math.Log10(rightPower / samples);
            result.SilenceWarning = activeWindows == 0 || result.SilentSections.Count > 0;
            if (!result.VideoDurationSeconds.HasValue || !result.AudioDurationSeconds.HasValue)
            {
                result.OtherWarning = true;
            }
            if (result.AudioDurationSeconds.HasValue && samples + 1 < result.AudioDurationSeconds.Value)
            {
                throw new InvalidDataException("Audio statistics do not cover the complete audio stream.");
            }
            if (result.VideoDurationSeconds.HasValue && result.AudioDurationSeconds.HasValue &&
                Math.Abs(result.VideoDurationSeconds.Value - result.AudioDurationSeconds.Value) > 2)
            {
                result.OtherWarning = true;
            }
        }
        original.Refresh();
        if (!original.Exists || original.Length != length || original.LastWriteTimeUtc != modified)
        {
            throw new IOException("The recording changed while quality analysis was running.");
        }
        result.FileSizeBytes = length;
        result.FileModifiedUtc = modified;
        result.AnalyzedAt = DateTime.UtcNow;
        result.State = result.OtherWarning || result.SilenceWarning ? QualityState.Warning : QualityState.Passed;
        result.Details = result.OtherWarning
            ? "Audio stream missing or audio/video durations differ; verification required."
            : result.SilenceWarning
                ? "Silent or extremely quiet audio detected; verify the original source."
                : "Video and audio decoded successfully.";
        return result;
    }

    private static void AddSilentSection(RecordingQualityResult result, int start, int duration, string channel)
    {
        if (duration >= 5 && result.SilentSections.Count < 500)
        {
            result.SilentSections.Add($"{channel}: {start}s - {start + duration}s");
        }
    }

    private static double? ReadDuration(JsonElement element)
    {
        if (element.TryGetProperty("duration", out JsonElement duration) &&
            double.TryParse(duration.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value) && value > 0)
        {
            return value;
        }
        return null;
    }

    private static ProcessStartInfo NewProcess(string executable) => new()
    {
        FileName = executable,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static async Task<string> RunProbeAsync(ProcessStartInfo info, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var job = new QualityProcessJob();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("ffprobe could not start.");
        await AttachOrStopAsync(job, process);
        Task<string> output = process.StandardOutput.ReadToEndAsync(token);
        Task<string> error = process.StandardError.ReadToEndAsync(token);
        using CancellationTokenRegistration registration = token.Register(() => TryStop(process));
        try
        {
            await process.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            string text = await output;
            string diagnostics = await error;
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"ffprobe failed: {diagnostics}");
            }
            return text;
        }
        finally
        {
            if (token.IsCancellationRequested)
            {
                await EnsureStoppedAsync(process);
            }
        }
    }

    internal static async Task<long> RunDecodeAsync(ProcessStartInfo info, Action<string> onLine, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var job = new QualityProcessJob();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg quality analysis could not start.");
        await AttachOrStopAsync(job, process);
        using CancellationTokenRegistration registration = token.Register(() => TryStop(process));
        try
        {
            Task<long> stdout = ReadProgressAsync(process.StandardOutput, token);
            var errors = new StringBuilder();
            while (await process.StandardError.ReadLineAsync(token) is { } line)
            {
                onLine(line);
                if (line.Contains("error", StringComparison.OrdinalIgnoreCase) && errors.Length < 4096)
                {
                    errors.AppendLine(line);
                }
            }
            await process.WaitForExitAsync(token);
            long frames = await stdout;
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                throw new InvalidDataException($"FFmpeg decoding failed ({process.ExitCode}): {errors}");
            }
            return frames;
        }
        finally
        {
            if (token.IsCancellationRequested)
            {
                await EnsureStoppedAsync(process);
            }
        }
    }

    private static async Task<long> ReadProgressAsync(StreamReader reader, CancellationToken token)
    {
        long frames = 0;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("frame=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(6).Trim(), out long value))
            {
                frames = Math.Max(frames, value);
            }
        }
        return frames;
    }

    private static void TryStop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static async Task EnsureStoppedAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task AttachOrStopAsync(QualityProcessJob job, Process process)
    {
        try
        {
            job.Attach(process);
        }
        catch
        {
            await EnsureStoppedAsync(process);
            throw;
        }
    }
}
