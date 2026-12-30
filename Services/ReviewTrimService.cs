using System.Diagnostics;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal sealed record TrimRequest(
    CaptureHistoryItem HistoryItem,
    TimeSpan Start,
    TimeSpan End,
    TrimMethod Method,
    double OriginalDurationSeconds);

internal sealed record TrimResult(
    string BackupPath,
    double FinalDurationSeconds,
    string? StagingPath = null);

internal sealed class ReviewTrimService
{
    public async Task<TrimResult> TrimAsync(
        string ffmpegPath,
        TrimRequest request,
        CancellationToken cancellationToken)
    {
        string sourcePath = request.HistoryItem.OutputPath;
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException("The completed recording is no longer available.", sourcePath);
        }

        if (request.Start < TimeSpan.Zero || request.End <= request.Start)
        {
            throw new InvalidOperationException("Trim Start must be before Trim End.");
        }

        bool originalsFirst = !string.IsNullOrWhiteSpace(request.HistoryItem.FinishedOutputPath) &&
            string.Equals(Path.GetFullPath(sourcePath),
                Path.GetFullPath(CaptureFileLayout.OriginalPath(request.HistoryItem.FinishedOutputPath)),
                StringComparison.OrdinalIgnoreCase);
        string folder = Path.GetDirectoryName(originalsFirst ? request.HistoryItem.FinishedOutputPath! : sourcePath)
            ?? throw new InvalidOperationException("The recording folder is invalid.");
        string extension = Path.GetExtension(sourcePath);
        string temporaryPath = originalsFirst
            ? Path.Combine(folder, $".tlcs-review-{Guid.NewGuid():N}{extension}")
            : Path.Combine(folder, $".{Path.GetFileNameWithoutExtension(sourcePath)}.trim-{Guid.NewGuid():N}{extension}");
        string? backupPath = null;
        var sourceInfo = new FileInfo(sourcePath);
        long sourceLength = sourceInfo.Length;
        DateTime sourceModified = sourceInfo.LastWriteTimeUtc;

        try
        {
            Directory.CreateDirectory(folder);
            if (originalsFirst && File.Exists(request.HistoryItem.FinishedOutputPath))
                throw new IOException("A finished recording already exists at the destination; no file was overwritten.");
            await RunFfmpegAsync(ffmpegPath, sourcePath, temporaryPath, request, cancellationToken);
            VerifyOutput(temporaryPath);
            sourceInfo.Refresh();
            if (!sourceInfo.Exists || sourceInfo.Length != sourceLength || sourceInfo.LastWriteTimeUtc != sourceModified)
                throw new IOException("The original changed during trimming; no output was promoted.");
            if (originalsFirst)
                return new TrimResult(sourcePath, Math.Max(0, (request.End - request.Start).TotalSeconds), temporaryPath);

            string originalsFolder = Path.Combine(folder, "Originals");
            Directory.CreateDirectory(originalsFolder);
            backupPath = CreateUniquePath(originalsFolder, Path.GetFileName(sourcePath));

            File.Move(sourcePath, backupPath);
            try
            {
                File.Move(temporaryPath, sourcePath);
            }
            catch
            {
                if (!File.Exists(sourcePath) && File.Exists(backupPath))
                {
                    File.Move(backupPath, sourcePath);
                }

                throw;
            }

            return new TrimResult(backupPath, Math.Max(0, (request.End - request.Start).TotalSeconds));
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    private static async Task RunFfmpegAsync(
        string ffmpegPath,
        string sourcePath,
        string temporaryPath,
        TrimRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Method == TrimMethod.FastLossless && request.Start > TimeSpan.Zero)
        {
            if (await TryRunHybridFastTrimAsync(ffmpegPath, sourcePath, temporaryPath, request, cancellationToken))
            {
                return;
            }

            await RunExactEncodeAsync(ffmpegPath, sourcePath, temporaryPath, request, cancellationToken);
            return;
        }

        var startInfo = CreateFfmpegStartInfo(ffmpegPath);

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-y");

        if (request.Method == TrimMethod.FastLossless)
        {
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(FormatTime(request.Start));
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add(FormatTime(request.End - request.Start));
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(sourcePath);
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("copy");
            startInfo.ArgumentList.Add("-avoid_negative_ts");
            startInfo.ArgumentList.Add("make_zero");
        }
        else
        {
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(sourcePath);
            startInfo.ArgumentList.Add("-ss");
            startInfo.ArgumentList.Add(FormatTime(request.Start));
            startInfo.ArgumentList.Add("-t");
            startInfo.ArgumentList.Add(FormatTime(request.End - request.Start));
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0:v:0");
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0:a:0?");
            startInfo.ArgumentList.Add("-c:v");
            startInfo.ArgumentList.Add("libx264");
            startInfo.ArgumentList.Add("-preset");
            startInfo.ArgumentList.Add("veryfast");
            startInfo.ArgumentList.Add("-crf");
            startInfo.ArgumentList.Add("18");
            startInfo.ArgumentList.Add("-c:a");
            startInfo.ArgumentList.Add("aac");
            startInfo.ArgumentList.Add("-b:a");
            startInfo.ArgumentList.Add("160k");
        }

        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(temporaryPath);

        await RunProcessAsync(startInfo, cancellationToken, "FFmpeg could not trim the completed recording.");
    }

    private static async Task<bool> TryRunHybridFastTrimAsync(
        string ffmpegPath,
        string sourcePath,
        string temporaryPath,
        TrimRequest request,
        CancellationToken cancellationToken)
    {
        string? ffprobePath = FindFfprobe(ffmpegPath);
        if (ffprobePath is null)
        {
            return false;
        }

        (double? firstKeyframe, double? lastKeyframe) = await FindBoundaryKeyframesAsync(
            ffprobePath,
            sourcePath,
            request.Start.TotalSeconds,
            request.End.TotalSeconds,
            cancellationToken);
        if (!firstKeyframe.HasValue || !lastKeyframe.HasValue ||
            lastKeyframe.Value - firstKeyframe.Value <= 0.03)
        {
            return false;
        }

        var firstKeyframeTime = TimeSpan.FromSeconds(firstKeyframe.Value);
        var lastKeyframeTime = TimeSpan.FromSeconds(lastKeyframe.Value);
        var headDuration = firstKeyframeTime - request.Start;
        var copiedDuration = lastKeyframeTime - firstKeyframeTime;
        var tailDuration = request.End - lastKeyframeTime;
        if (headDuration <= TimeSpan.Zero || copiedDuration <= TimeSpan.Zero || tailDuration < TimeSpan.Zero)
        {
            return false;
        }

        string workFolder = Path.Combine(
            Path.GetDirectoryName(temporaryPath)!,
            $".hybridtrim-{Guid.NewGuid():N}");
        string headPath = Path.Combine(workFolder, "head.ts");
        string copiedPath = Path.Combine(workFolder, "middle.ts");
        string tailPath = Path.Combine(workFolder, "tail.ts");
        string concatList = Path.Combine(workFolder, "concat.txt");

        try
        {
            Directory.CreateDirectory(workFolder);
            await CreateEncodedTsSegmentAsync(
                ffmpegPath, sourcePath, headPath, request.Start, headDuration, cancellationToken,
                "FFmpeg could not create the exact-start trim segment.");
            await CreateCopiedTsSegmentAsync(
                ffmpegPath, sourcePath, copiedPath, firstKeyframeTime, copiedDuration, cancellationToken);

            var segments = new List<string> { headPath, copiedPath };
            if (tailDuration > TimeSpan.FromMilliseconds(30))
            {
                await CreateEncodedTsSegmentAsync(
                    ffmpegPath, sourcePath, tailPath, lastKeyframeTime, tailDuration, cancellationToken,
                    "FFmpeg could not create the exact-end trim segment.");
                segments.Add(tailPath);
            }

            await File.WriteAllTextAsync(
                concatList,
                string.Join(Environment.NewLine, segments.Select(path => $"file '{EscapeConcatPath(path)}'")) + Environment.NewLine,
                cancellationToken);

            var join = CreateFfmpegStartInfo(ffmpegPath);
            join.ArgumentList.Add("-hide_banner");
            join.ArgumentList.Add("-y");
            join.ArgumentList.Add("-f");
            join.ArgumentList.Add("concat");
            join.ArgumentList.Add("-safe");
            join.ArgumentList.Add("0");
            join.ArgumentList.Add("-i");
            join.ArgumentList.Add(concatList);
            join.ArgumentList.Add("-c");
            join.ArgumentList.Add("copy");
            join.ArgumentList.Add("-bsf:a");
            join.ArgumentList.Add("aac_adtstoasc");
            join.ArgumentList.Add("-movflags");
            join.ArgumentList.Add("+faststart");
            join.ArgumentList.Add(temporaryPath);
            await RunProcessAsync(join, cancellationToken, "FFmpeg could not join the hybrid trim segments.");

            return File.Exists(temporaryPath) && new FileInfo(temporaryPath).Length > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            TryDelete(temporaryPath);
            return false;
        }
        finally
        {
            TryDelete(headPath);
            TryDelete(copiedPath);
            TryDelete(tailPath);
            TryDelete(concatList);
            try
            {
                Directory.Delete(workFolder, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static async Task CreateEncodedTsSegmentAsync(
        string ffmpegPath,
        string sourcePath,
        string segmentPath,
        TimeSpan start,
        TimeSpan duration,
        CancellationToken cancellationToken,
        string failurePrefix)
    {
        var startInfo = CreateFfmpegStartInfo(ffmpegPath);
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-y");
        AddExactEncodeArguments(startInfo.ArgumentList, sourcePath, start, duration);
        startInfo.ArgumentList.Add("-mpegts_flags");
        startInfo.ArgumentList.Add("+resend_headers");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("mpegts");
        startInfo.ArgumentList.Add(segmentPath);
        await RunProcessAsync(startInfo, cancellationToken, failurePrefix);
    }

    private static async Task CreateCopiedTsSegmentAsync(
        string ffmpegPath,
        string sourcePath,
        string segmentPath,
        TimeSpan start,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateFfmpegStartInfo(ffmpegPath);
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-ss");
        startInfo.ArgumentList.Add(FormatTime(start));
        startInfo.ArgumentList.Add("-t");
        startInfo.ArgumentList.Add(FormatTime(duration));
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(sourcePath);
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:v:0");
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:a:0?");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("copy");
        startInfo.ArgumentList.Add("-bsf:v");
        startInfo.ArgumentList.Add("h264_mp4toannexb");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("mpegts");
        startInfo.ArgumentList.Add(segmentPath);
        await RunProcessAsync(startInfo, cancellationToken, "FFmpeg could not create the lossless trim segment.");
    }

    private static async Task RunExactEncodeAsync(
        string ffmpegPath,
        string sourcePath,
        string temporaryPath,
        TrimRequest request,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateFfmpegStartInfo(ffmpegPath);
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-y");
        AddExactEncodeArguments(startInfo.ArgumentList, sourcePath, request.Start, request.End - request.Start);
        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(temporaryPath);
        await RunProcessAsync(startInfo, cancellationToken, "FFmpeg could not perform the exact trim.");
    }

    private static void AddExactEncodeArguments(
        System.Collections.ObjectModel.Collection<string> args,
        string sourcePath,
        TimeSpan start,
        TimeSpan duration)
    {
        args.Add("-i");
        args.Add(sourcePath);
        args.Add("-ss");
        args.Add(FormatTime(start));
        args.Add("-t");
        args.Add(FormatTime(duration));
        args.Add("-map");
        args.Add("0:v:0");
        args.Add("-map");
        args.Add("0:a:0?");
        args.Add("-c:v");
        args.Add("libx264");
        args.Add("-preset");
        args.Add("ultrafast");
        args.Add("-b:v");
        args.Add("1100k");
        args.Add("-maxrate");
        args.Add("1250k");
        args.Add("-bufsize");
        args.Add("2500k");
        args.Add("-pix_fmt");
        args.Add("yuv420p");
        args.Add("-c:a");
        args.Add("aac");
        args.Add("-b:a");
        args.Add("128k");
        args.Add("-ar");
        args.Add("48000");
        args.Add("-ac");
        args.Add("2");
    }

    private static ProcessStartInfo CreateFfmpegStartInfo(string executablePath) => new()
    {
        FileName = executablePath,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardError = true,
        RedirectStandardOutput = true
    };

    private static async Task RunProcessAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken,
        string failurePrefix)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("FFmpeg could not start the trim operation.");
        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        string error = await stderrTask;
        _ = await stdoutTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{failurePrefix} {error}");
        }
    }

    private static string? FindFfprobe(string ffmpegPath)
    {
        string directory = Path.GetDirectoryName(ffmpegPath) ?? string.Empty;
        string candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        return File.Exists(candidate) ? candidate : null;
    }

    private static async Task<(double? First, double? Last)> FindBoundaryKeyframesAsync(
        string ffprobePath,
        string sourcePath,
        double startSeconds,
        double endSeconds,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-select_streams");
        startInfo.ArgumentList.Add("v:0");
        startInfo.ArgumentList.Add("-skip_frame");
        startInfo.ArgumentList.Add("nokey");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("frame=best_effort_timestamp_time");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("csv=p=0");
        startInfo.ArgumentList.Add(sourcePath);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return (null, null);
        }

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });

        double? first = null;
        double? last = null;
        while (!process.StandardOutput.EndOfStream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? line = await process.StandardOutput.ReadLineAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string token = line.Split(',')[0].Trim();
            if (!double.TryParse(token, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double timestamp) ||
                timestamp <= startSeconds + 0.001 || timestamp > endSeconds + 0.001)
            {
                continue;
            }

            first ??= timestamp;
            last = timestamp;
        }

        _ = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (first, last);
    }

    private static string EscapeConcatPath(string path) => path.Replace("'", "'\\''");

    private static void VerifyOutput(string temporaryPath)
    {
        if (!File.Exists(temporaryPath) || new FileInfo(temporaryPath).Length == 0)
        {
            throw new InvalidOperationException("FFmpeg completed, but did not produce a usable trimmed file.");
        }
    }

    private static string CreateUniquePath(string folder, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        string candidate = Path.Combine(folder, fileName);
        int suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folder, $"{stem} ({suffix++}){extension}");
        }

        return candidate;
    }

    private static string FormatTime(TimeSpan value) =>
        value.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}

internal sealed class ReviewWorkQueue
{
    private readonly object _sync = new();
    private readonly Queue<QueuedTrimRequest> _pending = [];
    private readonly ReviewTrimService _trimService = new();
    private readonly Func<bool> _isCaptureActive;
    private CancellationTokenSource? _currentCancellation;
    private bool _processing;

    public ReviewWorkQueue(Func<bool> isCaptureActive)
    {
        _isCaptureActive = isCaptureActive;
    }

    public event EventHandler<QueuedTrimCompletedEventArgs>? Completed;

    public void Enqueue(QueuedTrimRequest request)
    {
        lock (_sync)
        {
            _pending.Enqueue(request);
        }

        if (!_isCaptureActive())
        {
            _ = ProcessAvailableAsync();
        }
    }

    public void CaptureStateChanged()
    {
        if (_isCaptureActive())
        {
            lock (_sync)
            {
                _currentCancellation?.Cancel();
            }
        }
        else
        {
            _ = ProcessAvailableAsync();
        }
    }

    private async Task ProcessAvailableAsync()
    {
        lock (_sync)
        {
            if (_processing || _pending.Count == 0)
            {
                return;
            }

            _processing = true;
        }

        try
        {
            while (true)
            {
                QueuedTrimRequest request;
                lock (_sync)
                {
                    if (_pending.Count == 0 || _isCaptureActive())
                    {
                        break;
                    }

                    request = _pending.Dequeue();
                    _currentCancellation = new CancellationTokenSource();
                }

                try
                {
                    if (_isCaptureActive())
                    {
                        lock (_sync)
                        {
                            _pending.Enqueue(request);
                        }
                        break;
                    }

                    TrimResult result = await _trimService.TrimAsync(
                        request.FfmpegPath,
                        request.TrimRequest,
                        _currentCancellation.Token);
                    Completed?.Invoke(this, new QueuedTrimCompletedEventArgs(request, result, null));
                }
                catch (OperationCanceledException) when (_isCaptureActive())
                {
                    lock (_sync)
                    {
                        _pending.Enqueue(request);
                    }
                    break;
                }
                catch (Exception ex)
                {
                    Completed?.Invoke(this, new QueuedTrimCompletedEventArgs(request, null, ex));
                }
                finally
                {
                    lock (_sync)
                    {
                        _currentCancellation?.Dispose();
                        _currentCancellation = null;
                    }
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                _processing = false;
            }
        }
    }
}

internal sealed record QueuedTrimRequest(string FfmpegPath, TrimRequest TrimRequest);

internal sealed class QueuedTrimCompletedEventArgs : EventArgs
{
    public QueuedTrimCompletedEventArgs(QueuedTrimRequest request, TrimResult? result, Exception? error)
    {
        Request = request;
        Result = result;
        Error = error;
    }

    public QueuedTrimRequest Request { get; }
    public TrimResult? Result { get; }
    public Exception? Error { get; }
}