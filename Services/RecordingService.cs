using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using TapeLadyCaptureSuite.Models;

namespace TapeLadyCaptureSuite.Services;

internal sealed record RecordingPreviewFrame(Bitmap Image, long SegmentGeneration, long Timestamp);
internal sealed record BlankAudioEvent(AudioMeasurement? Measurement);

internal sealed class RecordingService : IDisposable
{
    private readonly object _sync = new();
    private readonly List<string> _segments = [];
    private readonly Queue<string> _recentErrors = new();
    private const int GracefulStopTimeoutMilliseconds = 60_000;
    private Process? _process;
    private Task? _previewTask;
    private Task? _previewDecodeTask;
    private Task? _errorTask;
    private Task? _stallMonitorTask;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _stallMonitorCancellation;
    private string? _ffmpegPath;
    private string? _videoDevice;
    private AudioSourceInfo? _audioSource;
    private string? _sessionFolder;
    private string? _finalOutputPath;
    private bool _stopping;
    private int _segmentNumber;
    private string? _activeSegmentPath;
    private int? _lastFfmpegExitCode;
    private bool _preserveSessionFolder;
    private long _decodedPreviewFrameCount;
    private long _invalidPreviewFrameCount;
    private long _lastPreviewFrameUtcTicks;
    private AudioMeasurement? _audioMeasurement;
    private readonly Channel<BlankAudioEvent> _blankAudioEvents = Channel.CreateBounded<BlankAudioEvent>(
        new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = true });
    private int _blankAudioOverflow;
    private long _segmentGeneration;
    private long _segmentStartedTicks;
    private long _audioMediaOriginTicks;
    private long _audioClockValidPackets;
    private long _audioClockInvalidPackets;
    private long _audioClockOriginRejected;
    private long _audioClockMalformed;
    private long _audioClockDelayed;
    private long _audioClockMismatch;
    private long _audioClockAhead;
    private long _audioClockUnavailable;
    private string? _lastClockRejection;
    private long _lastRecordingAudioActivityTicks;
    private bool _disposed;

    public bool IsRecording { get; private set; }
    public bool IsPaused { get; private set; }
    public string? FinalOutputPath => _finalOutputPath;
    public long FramesCaptured { get; private set; }
    public long DroppedFrames { get; private set; }
    public long DecodedPreviewFrameCount => Interlocked.Read(ref _decodedPreviewFrameCount);
    public long InvalidPreviewFrameCount => Interlocked.Read(ref _invalidPreviewFrameCount);
    public AudioMeasurement? LatestAudioMeasurement
    {
        get
        {
            AudioMeasurement? measurement = Volatile.Read(ref _audioMeasurement);
            return measurement?.SegmentGeneration == SegmentGeneration ? measurement : null;
        }
    }
    public long SegmentGeneration => Interlocked.Read(ref _segmentGeneration);
    internal (long Valid, long Invalid, long OriginRejected, long Origin) AudioClockDiagnostics =>
        (Interlocked.Read(ref _audioClockValidPackets), Interlocked.Read(ref _audioClockInvalidPackets),
            Interlocked.Read(ref _audioClockOriginRejected), Interlocked.Read(ref _audioMediaOriginTicks));
    internal (long Malformed, long Delayed, long Mismatch, long Ahead, long Unavailable) AudioClockFailures =>
        (Interlocked.Read(ref _audioClockMalformed), Interlocked.Read(ref _audioClockDelayed),
            Interlocked.Read(ref _audioClockMismatch), Interlocked.Read(ref _audioClockAhead),
            Interlocked.Read(ref _audioClockUnavailable));
    internal string? AudioClockLastRejection => Volatile.Read(ref _lastClockRejection);
    public long LastRecordingAudioActivityTicks => Interlocked.Read(ref _lastRecordingAudioActivityTicks);
    public bool TryReadBlankAudio(out BlankAudioEvent? item) => _blankAudioEvents.Reader.TryRead(out item);
    public bool TakeBlankAudioOverflow() => Interlocked.Exchange(ref _blankAudioOverflow, 0) != 0;

    private void PublishBlankAudio(AudioMeasurement? measurement)
    {
        if (!_blankAudioEvents.Writer.TryWrite(new BlankAudioEvent(measurement)))
            Interlocked.Exchange(ref _blankAudioOverflow, 1);
    }
    public DateTime? LastPreviewFrameUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastPreviewFrameUtcTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }

    }

    public event EventHandler<RecordingPreviewFrame>? PreviewFrameReady;
    public event EventHandler? StatisticsChanged;
    public event EventHandler<string>? RecordingError;

    public async Task StartSessionAsync(
        string ffmpegPath,
        string videoDevice,
        AudioSourceInfo? audioSource,
        string finalOutputPath)
    {
        ThrowIfDisposed();

        if (IsRecording || IsPaused)
        {
            throw new InvalidOperationException("A recording session is already active.");
        }

        _ffmpegPath = ffmpegPath;
        _videoDevice = videoDevice;
        _audioSource = audioSource is null || audioSource.Kind == AudioSourceKind.None
            ? null
            : audioSource;
        _finalOutputPath = finalOutputPath;

        var parent = Path.GetDirectoryName(finalOutputPath)
            ?? throw new InvalidOperationException("The save folder is invalid.");

        Directory.CreateDirectory(parent);

        _sessionFolder = Path.Combine(
            parent,
            $".tlcapture_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");

        Directory.CreateDirectory(_sessionFolder);

        _segments.Clear();
        _recentErrors.Clear();
        _segmentNumber = 0;
        _lastFfmpegExitCode = null;
        _preserveSessionFolder = false;
        Interlocked.Exchange(ref _decodedPreviewFrameCount, 0);
        Interlocked.Exchange(ref _invalidPreviewFrameCount, 0);
        Interlocked.Exchange(ref _lastPreviewFrameUtcTicks, 0);
        Volatile.Write(ref _audioMeasurement, null);
        while (_blankAudioEvents.Reader.TryRead(out _)) { }
        Interlocked.Exchange(ref _blankAudioOverflow, 0);
        FramesCaptured = 0;
        DroppedFrames = 0;
        IsPaused = false;

        await StartSegmentAsync();
        IsRecording = true;
        StartSegmentStallMonitor();
    }

    public async Task PauseAsync()
    {
        if (!IsRecording)
        {
            return;
        }

        var stopResult = await StopCurrentProcessAsync();
        IsRecording = false;
        IsPaused = true;
        _lastFfmpegExitCode = stopResult.ExitCode;
        EnsureGracefulStopSucceeded(stopResult);
    }

    public async Task ResumeAsync()
    {
        if (!IsPaused)
        {
            return;
        }

        await StartSegmentAsync();

        IsPaused = false;
        IsRecording = true;
        StartSegmentStallMonitor();
    }

    public async Task<string> StopSessionAsync(Action<string>? beforePromote = null)
    {
        try
        {
            if (!IsRecording && !IsPaused)
            {
                throw new InvalidOperationException("There is no active recording session.");
            }

            FfmpegStopResult? stopResult = null;
            if (IsRecording)
            {
                stopResult = await StopCurrentProcessAsync();
            }
            else
            {
                await StopSegmentStallMonitorAsync();
            }

            IsRecording = false;
            IsPaused = false;

            if (stopResult is not null)
            {
                _lastFfmpegExitCode = stopResult.ExitCode;
                EnsureGracefulStopSucceeded(stopResult);
            }

            if (string.IsNullOrWhiteSpace(_finalOutputPath))
            {
                throw new InvalidOperationException("The output filename is missing.");
            }

            if (_segments.Count == 0)
            {
                throw new InvalidOperationException(
                    "No video segments were created. " + GetRecentErrorSummary());
            }

            foreach (var segment in _segments)
            {
                await ValidateMediaFileAsync(segment, "recorded segment");
            }

            var parent = Path.GetDirectoryName(_finalOutputPath)
                ?? throw new InvalidOperationException("The final output folder is invalid.");
            var stagingPath = Path.Combine(
                parent,
                $".tlcapture_promote_{Guid.NewGuid():N}.mp4");

            if (_segments.Count == 1)
            {
                File.Copy(_segments[0], stagingPath, overwrite: false);
            }
            else
            {
                await ConcatenateSegmentsAsync(_segments, stagingPath);
            }

            await ValidateMediaFileAsync(stagingPath, "staged final recording");
            beforePromote?.Invoke(stagingPath);
            PromoteStagedOutput(stagingPath, _finalOutputPath);

            CleanupSessionFolder();
            return _finalOutputPath;
        }
        catch (RecordingFinalizationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw CreateRecoverableFailure("recording finalization", ex.Message, ex);
        }
    }

    public async Task CancelSessionAsync()
    {
        if (IsRecording)
        {
            await StopCurrentProcessAsync();
        }
        else
        {
            await StopSegmentStallMonitorAsync();
        }

        IsRecording = false;
        IsPaused = false;
        if (!_preserveSessionFolder)
        {
            CleanupSessionFolder();
        }
    }

    private async Task StartSegmentAsync()
    {
        Volatile.Write(ref _audioMeasurement, null);
        Interlocked.Increment(ref _segmentGeneration);
        Interlocked.Exchange(ref _audioMediaOriginTicks, 0);
        Interlocked.Exchange(ref _audioClockValidPackets, 0);
        Interlocked.Exchange(ref _audioClockInvalidPackets, 0);
        Interlocked.Exchange(ref _audioClockOriginRejected, 0);
        Interlocked.Exchange(ref _audioClockMalformed, 0);
        Interlocked.Exchange(ref _audioClockDelayed, 0);
        Interlocked.Exchange(ref _audioClockMismatch, 0);
        Interlocked.Exchange(ref _audioClockAhead, 0);
        Interlocked.Exchange(ref _audioClockUnavailable, 0);
        Volatile.Write(ref _lastClockRejection, null);
        Interlocked.Exchange(ref _lastRecordingAudioActivityTicks, 0);
        if (string.IsNullOrWhiteSpace(_ffmpegPath) ||
            string.IsNullOrWhiteSpace(_videoDevice) ||
            string.IsNullOrWhiteSpace(_sessionFolder))
        {
            throw new InvalidOperationException("The recording session was not initialized.");
        }

        _segmentNumber++;
        var segmentPath = Path.Combine(
            _sessionFolder,
            $"segment_{_segmentNumber:000}.mp4");

        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        AddCommonInputArguments(startInfo.ArgumentList);

        // Use the EZCAP's confirmed NTSC dshow mode. Leaving format negotiation
        // to the driver caused the lower portion of some frames to be decoded
        // as a green/corrupted strip.
        startInfo.ArgumentList.Add("-video_size");
        startInfo.ArgumentList.Add("720x480");
        startInfo.ArgumentList.Add("-framerate");
        startInfo.ArgumentList.Add("29.97");
        startInfo.ArgumentList.Add("-pixel_format");
        startInfo.ArgumentList.Add("uyvy422");

        var input = $"video={_videoDevice}";
        if (_audioSource is not null)
        {
            if (_audioSource.Kind == AudioSourceKind.VideoDevicePin &&
                !string.IsNullOrWhiteSpace(_audioSource.PinName))
            {
                startInfo.ArgumentList.Add("-audio_pin_name");
                startInfo.ArgumentList.Add(_audioSource.PinName);
            }

            input += $":audio={_audioSource.DeviceName}";
        }

        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(input);

        // Main MP4 output: square-pixel 4:3 SD, deinterlaced for modern playback.
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:v:0");

        if (_audioSource is not null)
        {
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0:a:0");
        }

        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add(
            "yadif=0:-1:0,scale=640:480:flags=lanczos,setsar=1");

        startInfo.ArgumentList.Add("-c:v");
        startInfo.ArgumentList.Add("libx264");
        startInfo.ArgumentList.Add("-preset");
        startInfo.ArgumentList.Add("ultrafast");
        startInfo.ArgumentList.Add("-b:v");
        startInfo.ArgumentList.Add("1100k");
        startInfo.ArgumentList.Add("-maxrate");
        startInfo.ArgumentList.Add("1250k");
        startInfo.ArgumentList.Add("-bufsize");
        startInfo.ArgumentList.Add("2500k");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("yuv420p");

        if (_audioSource is not null)
        {
            startInfo.ArgumentList.Add("-c:a");
            startInfo.ArgumentList.Add("aac");
            startInfo.ArgumentList.Add("-b:a");
            startInfo.ArgumentList.Add("128k");
            startInfo.ArgumentList.Add("-ar");
            startInfo.ArgumentList.Add("48000");
            startInfo.ArgumentList.Add("-ac");
            startInfo.ArgumentList.Add("2");
            startInfo.ArgumentList.Add("-af");
            startInfo.ArgumentList.Add(
                "aresample=48000,aformat=channel_layouts=stereo,asetnsamples=n=48000:p=0," +
                "astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none," +
                "ametadata=mode=print");
        }

        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(segmentPath);

        // A lightweight JPEG stream on stdout keeps the live preview active
        // without trying to open the capture device a second time.
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("0:v:0");
        startInfo.ArgumentList.Add("-an");
        startInfo.ArgumentList.Add("-vf");
        startInfo.ArgumentList.Add(
            "fps=2,scale=320:240:flags=fast_bilinear,format=yuvj420p");
        startInfo.ArgumentList.Add("-c:v");
        startInfo.ArgumentList.Add("mjpeg");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("yuvj420p");
        startInfo.ArgumentList.Add("-q:v");
        startInfo.ArgumentList.Add("10");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("image2pipe");
        startInfo.ArgumentList.Add("pipe:1");

        Interlocked.Exchange(ref _segmentStartedTicks, Stopwatch.GetTimestamp());
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("FFmpeg could not be started.");

        var cancellation = new CancellationTokenSource();

        lock (_sync)
        {
            _process = process;
            _cancellation = cancellation;
            _activeSegmentPath = segmentPath;
            _stopping = false;
        }

        _segments.Add(segmentPath);
        long generation = SegmentGeneration;
        var frames = Channel.CreateBounded<EncodedPreviewFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _previewTask = Task.Run(
            () => ReadJpegPreviewAsync(process.StandardOutput.BaseStream, frames.Writer, cancellation.Token));
        _previewDecodeTask = Task.Run(() => DecodePreviewAsync(frames.Reader, generation, cancellation.Token));

        _errorTask = Task.Run(
            () => ReadErrorOutputAsync(process, generation, cancellation.Token));

        await Task.Delay(900);

        if (process.HasExited)
        {
            await AwaitReaderTasksAsync();

            throw new InvalidOperationException(
                "FFmpeg could not open the selected capture devices. " +
                "Close ArcSoft, Camera, OBS, or other capture programs and try again. " +
                GetRecentErrorSummary());
        }
    }

    private static void AddCommonInputArguments(
        System.Collections.ObjectModel.Collection<string> arguments)
    {
        arguments.Add("-hide_banner");
        arguments.Add("-nostats");
        arguments.Add("-loglevel");
        arguments.Add("datetime+verbose");
        arguments.Add("-y");
        arguments.Add("-thread_queue_size");
        arguments.Add("1024");
        arguments.Add("-f");
        arguments.Add("dshow");
        arguments.Add("-rtbufsize");
        arguments.Add("512M");
    }

    private async Task<FfmpegStopResult> StopCurrentProcessAsync()
    {
        Process? process;
        CancellationTokenSource? cancellation;
        string? activeSegmentPath;

        lock (_sync)
        {
            process = _process;
            cancellation = _cancellation;
            activeSegmentPath = _activeSegmentPath;
            _stopping = true;
        }

        await StopSegmentStallMonitorAsync();

        if (process is null)
        {
            return new FfmpegStopResult(
                DateTime.UtcNow,
                true,
                false,
                null,
                activeSegmentPath,
                null);
        }

        var stopRequestedUtc = DateTime.UtcNow;
        Exception? stopRequestException = null;
        var naturalExit = process.HasExited;
        var emergencyKillRequired = false;
        int? exitCode = null;

        try
        {
            if (!naturalExit)
            {
                try
                {
                    await process.StandardInput.WriteLineAsync("q");
                    await process.StandardInput.FlushAsync();
                }
                catch (Exception ex)
                {
                    stopRequestException = ex;
                }

                var exited = await WaitForExitWithTimeoutAsync(
                    process,
                    GracefulStopTimeoutMilliseconds);
                if (!exited && !process.HasExited)
                {
                    emergencyKillRequired = true;
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }

                naturalExit = !emergencyKillRequired;
            }

            if (process.HasExited)
            {
                exitCode = process.ExitCode;
            }

            return new FfmpegStopResult(
                stopRequestedUtc,
                naturalExit,
                emergencyKillRequired,
                exitCode,
                activeSegmentPath,
                stopRequestException);
        }
        finally
        {
            cancellation?.Cancel();
            await AwaitReaderTasksAsync();

            process.Dispose();
            cancellation?.Dispose();

            lock (_sync)
            {
                _process = null;
                _cancellation = null;
                _activeSegmentPath = null;
                _stopping = false;
            }
        }
    }

    private void EnsureGracefulStopSucceeded(FfmpegStopResult stopResult)
        {
            var diagnostics = new StringBuilder()
                .AppendLine($"Graceful stop requested (UTC): {stopResult.StopRequestedUtc:O}")
                .AppendLine($"Natural FFmpeg exit: {stopResult.NaturalExit}")
                .AppendLine($"Emergency Kill required: {stopResult.EmergencyKillRequired}")
                .AppendLine($"FFmpeg exit code: {stopResult.ExitCode?.ToString() ?? "unavailable"}")
                .AppendLine($"Temporary segment: {stopResult.SegmentPath ?? "unavailable"}")
                .AppendLine($"Temporary segment size: {GetSegmentLength(stopResult.SegmentPath ?? string.Empty)} bytes")
                .AppendLine($"Session folder: {_sessionFolder ?? "unavailable"}");

            if (stopResult.StopRequestException is not null)
            {
                diagnostics.AppendLine($"Graceful stop request error: {stopResult.StopRequestException}");
            }

            var stderrTail = GetRecentErrorSummary();
            if (!string.IsNullOrWhiteSpace(stderrTail))
            {
                diagnostics.AppendLine($"FFmpeg stderr tail: {stderrTail}");
            }

            if (stopResult.EmergencyKillRequired)
            {
                throw CreateRecoverableFailure(
                    "graceful FFmpeg stop",
                    "FFmpeg did not exit within 60 seconds and was terminated as an emergency fallback." +
                    Environment.NewLine + diagnostics);
            }

            if (stopResult.StopRequestException is not null)
            {
                throw CreateRecoverableFailure(
                    "graceful FFmpeg stop",
                    "The FFmpeg stop command could not be sent, although process termination was confirmed." +
                    Environment.NewLine + diagnostics,
                    stopResult.StopRequestException);
            }

            if (stopResult.ExitCode != 0)
            {
                throw CreateRecoverableFailure(
                    "FFmpeg exit",
                    "FFmpeg exited with a nonzero exit code." +
                    Environment.NewLine + diagnostics);
            }
        }

    private async Task ValidateMediaFileAsync(string mediaPath, string stage)
        {
            if (!File.Exists(mediaPath))
            {
                throw CreateRecoverableFailure(
                    stage,
                    $"The expected media file was not found: {mediaPath}");
            }

            var mediaSize = new FileInfo(mediaPath).Length;
            if (mediaSize <= 0)
            {
                throw CreateRecoverableFailure(
                    stage,
                    $"The media file is empty: {mediaPath}");
            }

            if (string.IsNullOrWhiteSpace(_ffmpegPath))
            {
                throw CreateRecoverableFailure(stage, "FFmpeg is not available for ffprobe validation.");
            }

            var ffprobePath = Path.Combine(
                Path.GetDirectoryName(_ffmpegPath) ?? string.Empty,
                "ffprobe.exe");
            if (!File.Exists(ffprobePath))
            {
                throw CreateRecoverableFailure(
                    stage,
                    $"ffprobe.exe was not found next to FFmpeg: {ffprobePath}");
            }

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
            startInfo.ArgumentList.Add("-show_entries");
            startInfo.ArgumentList.Add("format=duration:stream=codec_type");
            startInfo.ArgumentList.Add("-of");
            startInfo.ArgumentList.Add("default=noprint_wrappers=1");
            startInfo.ArgumentList.Add(mediaPath);

            using var probe = Process.Start(startInfo)
                ?? throw CreateRecoverableFailure(stage, "ffprobe could not be started.");
            var outputTask = probe.StandardOutput.ReadToEndAsync();
            var errorTask = probe.StandardError.ReadToEndAsync();
            await Task.WhenAll(probe.WaitForExitAsync(), outputTask, errorTask);

            var output = await outputTask;
            var error = await errorTask;
            var hasVideo = output
                .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Any(line => string.Equals(line.Trim(), "codec_type=video", StringComparison.Ordinal));
            var hasAudio = output
                .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Any(line => string.Equals(line.Trim(), "codec_type=audio", StringComparison.Ordinal));
            var duration = output
                .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('=', 2))
                .Where(parts => parts.Length == 2 &&
                    string.Equals(parts[0], "duration", StringComparison.Ordinal))
                .Select(parts => double.TryParse(
                    parts[1],
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var value)
                    ? value
                    : 0)
                .FirstOrDefault();

            var diagnostics = new StringBuilder()
                .AppendLine($"Stage: {stage}")
                .AppendLine($"Segment path: {mediaPath}")
                .AppendLine($"Segment size: {mediaSize} bytes")
                .AppendLine($"ffprobe exit code: {probe.ExitCode}")
                .AppendLine($"Video stream found: {hasVideo}")
                .AppendLine($"Audio stream found: {hasAudio}")
                .AppendLine($"Duration: {duration.ToString(CultureInfo.InvariantCulture)}")
                .AppendLine($"ffprobe output: {output.Trim()}")
                .AppendLine($"ffprobe error: {error.Trim()}");

            if (probe.ExitCode != 0 || !hasVideo || duration <= 0 ||
                (_audioSource is not null && !hasAudio))
            {
                throw CreateRecoverableFailure(stage, diagnostics.ToString());
            }
        }

    private void PromoteStagedOutput(string stagingPath, string outputPath)
        {
            try
            {
                File.Move(stagingPath, outputPath, overwrite: false);
            }
            catch (Exception ex)
            {
                throw CreateRecoverableFailure(
                    "final-file promotion",
                    $"Staged recording: {stagingPath}{Environment.NewLine}Final output path: {outputPath}",
                    ex);
            }
        }

    private RecordingFinalizationException CreateRecoverableFailure(
            string stage,
            string details,
            Exception? innerException = null)
        {
            _preserveSessionFolder = true;
            var message =
                $"Recording finalization failed during {stage}.{Environment.NewLine}" +
                $"The recoverable recording session was retained at:{Environment.NewLine}" +
                $"{_sessionFolder ?? "unavailable"}{Environment.NewLine}{Environment.NewLine}" +
                $"Final output path: {_finalOutputPath ?? "unavailable"}{Environment.NewLine}" +
                $"FFmpeg exit code: {_lastFfmpegExitCode?.ToString() ?? "unavailable"}{Environment.NewLine}" +
                $"FFmpeg stderr tail: {GetRecentErrorSummary()}{Environment.NewLine}" +
                $"{details}";
            if (innerException is not null)
            {
                message += $"{Environment.NewLine}Exception details: {innerException}";
            }
            return new RecordingFinalizationException(message, innerException);
        }

    private void StartSegmentStallMonitor()
    {
        CancellationTokenSource? previousCancellation;
        Task? previousTask;
        CancellationTokenSource? cancellation = null;
        Process? process = null;
        string? segmentPath = null;

        lock (_sync)
        {
            previousCancellation = _stallMonitorCancellation;
            previousTask = _stallMonitorTask;
            _stallMonitorCancellation = null;
            _stallMonitorTask = null;

            process = _process;
            segmentPath = _activeSegmentPath;
            if (process is not null && !string.IsNullOrWhiteSpace(segmentPath))
            {
                cancellation = new CancellationTokenSource();
                _stallMonitorCancellation = cancellation;
                _stallMonitorTask = Task.Run(() => MonitorSegmentGrowthAsync(
                    process,
                    segmentPath,
                    cancellation.Token));
            }
        }

        previousCancellation?.Cancel();
        previousCancellation?.Dispose();
        _ = previousTask;
    }

    private async Task StopSegmentStallMonitorAsync()
    {
        CancellationTokenSource? cancellation;
        Task? task;

        lock (_sync)
        {
            cancellation = _stallMonitorCancellation;
            task = _stallMonitorTask;
            _stallMonitorCancellation = null;
            _stallMonitorTask = null;
        }

        cancellation?.Cancel();
        if (task is not null)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
                // Expected while the segment is stopping.
            }
        }
        cancellation?.Dispose();
    }

    private async Task MonitorSegmentGrowthAsync(
        Process process,
        string segmentPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);

            long lastSize = GetSegmentLength(segmentPath);
            var stagnantFor = TimeSpan.Zero;
            var pollInterval = TimeSpan.FromSeconds(2);

            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(pollInterval, cancellationToken);
                if (!IsCurrentRecordingSegment(process, segmentPath) || process.HasExited)
                {
                    return;
                }

                long currentSize = GetSegmentLength(segmentPath);
                if (currentSize > lastSize)
                {
                    lastSize = currentSize;
                    stagnantFor = TimeSpan.Zero;
                    continue;
                }

                stagnantFor += pollInterval;
                if (stagnantFor < TimeSpan.FromSeconds(20))
                {
                    continue;
                }

                RecordingError?.Invoke(
                    this,
                    "Recording appears to have stalled. The video preview may still be moving, but the recording file has stopped growing. Stop and restart this recording.");
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected while the segment is stopping.
        }
        catch
        {
            // Watchdog failures must not interrupt a recording session.
        }
    }

    private bool IsCurrentRecordingSegment(Process process, string segmentPath)
    {
        lock (_sync)
        {
            return IsRecording && !_stopping && ReferenceEquals(_process, process) &&
                string.Equals(_activeSegmentPath, segmentPath, StringComparison.Ordinal);
        }
    }

    private static long GetSegmentLength(string segmentPath)
    {
        try
        {
            return File.Exists(segmentPath) ? new FileInfo(segmentPath).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private async Task ReadErrorOutputAsync(
        Process process,
        long generation,
        CancellationToken cancellationToken)
    {
        var audioParser = new AudioStatisticsParser();
        bool expectingInputTiming = false;
        bool audioWindowStarted = false;
        bool audioWindowComplete = false;
        string? inputTiming = null;
        int validClockSamples = 0;
        DirectShowSystemClock? systemClock = null;
        try
        {
            systemClock = new DirectShowSystemClock();
        }
        catch (Exception ex)
        {
            RememberErrorLine($"DirectShow audio clock unavailable: {ex.Message}");
        }
        using (systemClock)
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    break;
                }

                if (line.Contains("passing through packet of type ", StringComparison.Ordinal))
                {
                    DirectShowClockFailure failure = DirectShowClockFailure.ClockUnavailable;
                    long sampleTicks = 0, referenceTime = 0;
                    try
                    {
                        if (systemClock is not null && systemClock.TrySample(out sampleTicks, out referenceTime))
                            failure = DirectShowAudioClock.ValidatePacket(line, referenceTime, DateTime.Now);
                    }
                    catch (System.Runtime.InteropServices.COMException ex)
                    {
                        RememberErrorLine($"DirectShow audio clock sample failed: {ex.Message}");
                    }
                    if (failure == DirectShowClockFailure.None)
                    {
                        Interlocked.Increment(ref _audioClockValidPackets);
                        validClockSamples = Math.Min(10, validClockSamples + 1);
                        if (validClockSamples >= 10 && inputTiming is not null &&
                            Interlocked.Read(ref _audioMediaOriginTicks) == 0 && generation == SegmentGeneration)
                        {
                            if (DirectShowAudioClock.TryGetReferenceOrigin(inputTiming,
                                Interlocked.Read(ref _segmentStartedTicks), Stopwatch.GetTimestamp(),
                                sampleTicks, referenceTime, out long origin))
                                Interlocked.Exchange(ref _audioMediaOriginTicks, origin);
                            else
                                Interlocked.Increment(ref _audioClockOriginRejected);
                        }
                    }
                    else
                    {
                        if (failure == DirectShowClockFailure.GraphMismatch)
                            Volatile.Write(ref _lastClockRejection, $"reference={referenceTime} {line}");
                        switch (failure)
                        {
                            case DirectShowClockFailure.Malformed: Interlocked.Increment(ref _audioClockMalformed); break;
                            case DirectShowClockFailure.DelayedLog: Interlocked.Increment(ref _audioClockDelayed); break;
                            case DirectShowClockFailure.GraphMismatch: Interlocked.Increment(ref _audioClockMismatch); break;
                            case DirectShowClockFailure.DeviceTimestampAhead: Interlocked.Increment(ref _audioClockAhead); break;
                            default: Interlocked.Increment(ref _audioClockUnavailable); break;
                        }
                        Interlocked.Increment(ref _audioClockInvalidPackets);
                        validClockSamples = 0;
                        if (generation == SegmentGeneration &&
                            Interlocked.Exchange(ref _audioMediaOriginTicks, 0) != 0)
                        {
                            Volatile.Write(ref _audioMeasurement, null);
                            PublishBlankAudio(null);
                        }
                    }
                }
                else if (line.Contains("Input #0, dshow,", StringComparison.Ordinal))
                {
                    expectingInputTiming = true;
                    RememberErrorLine(line);
                }
                else if (expectingInputTiming && line.Contains("Duration:", StringComparison.Ordinal))
                {
                    expectingInputTiming = false;
                    inputTiming = line;
                    RememberErrorLine(line);
                }
                else if (line.Contains("Parsed_ametadata_", StringComparison.Ordinal))
                {
                    if (line.Contains("] frame:", StringComparison.Ordinal))
                    {
                        if (audioWindowStarted && !audioWindowComplete && generation == SegmentGeneration)
                        {
                            Volatile.Write(ref _audioMeasurement, null);
                            PublishBlankAudio(null);
                        }
                        audioWindowStarted = true;
                        audioWindowComplete = false;
                    }
                    AudioMeasurement? measurement = audioParser.Parse(line);
                    if (audioParser.InvalidWindow && !audioWindowComplete && generation == SegmentGeneration)
                    {
                        Volatile.Write(ref _audioMeasurement, null);
                        PublishBlankAudio(null);
                        audioWindowComplete = true;
                    }
                    if (measurement is not null && !measurement.IsDigitalSilence && generation == SegmentGeneration)
                    {
                        RememberRecordingAudioActivity(measurement.Timestamp);
                    }
                    if (measurement is not null)
                    {
                        measurement = AudioStatisticsParser.VerifyRecordingFreshness(
                            measurement, Interlocked.Read(ref _audioMediaOriginTicks), TimeSpan.FromSeconds(3));
                    }
                    if (measurement is not null && generation == SegmentGeneration)
                    {
                        measurement = measurement with { SegmentGeneration = generation };
                        Volatile.Write(ref _audioMeasurement, measurement);
                        PublishBlankAudio(measurement);
                        audioWindowComplete = true;
                    }
                    else if (audioWindowStarted && !audioWindowComplete &&
                        line.Contains("lavfi.astats.2.RMS_level=", StringComparison.Ordinal) && generation == SegmentGeneration)
                    {
                        Volatile.Write(ref _audioMeasurement, null);
                        PublishBlankAudio(null);
                        audioWindowComplete = true;
                    }
                }
                else
                {
                    RememberErrorLine(line);
                    ParseStatistics(line);
                }
            }

            if (!_stopping && process.HasExited && process.ExitCode != 0)
            {
                RecordingError?.Invoke(
                    this,
                    "The recording engine stopped unexpectedly. " +
                    GetRecentErrorSummary());
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during stop.
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                RecordingError?.Invoke(this, ex.Message);
            }
        }
    }

    private void ParseStatistics(string line)
    {
        var frameMatch = Regex.Match(line, @"frame=\s*(\d+)");
        if (frameMatch.Success &&
            long.TryParse(frameMatch.Groups[1].Value, out var frames))
        {
            FramesCaptured = Math.Max(FramesCaptured, frames);
        }

        var dropMatch = Regex.Match(line, @"drop=\s*(\d+)");
        if (dropMatch.Success &&
            long.TryParse(dropMatch.Groups[1].Value, out var dropped))
        {
            DroppedFrames = Math.Max(DroppedFrames, dropped);
        }

        if (frameMatch.Success || dropMatch.Success)
        {
            StatisticsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RememberRecordingAudioActivity(long timestamp)
    {
        long previous;
        do
        {
            previous = Interlocked.Read(ref _lastRecordingAudioActivityTicks);
            if (timestamp <= previous) return;
        }
        while (Interlocked.CompareExchange(ref _lastRecordingAudioActivityTicks, timestamp, previous) != previous);
    }

    private void RememberErrorLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (_recentErrors)
        {
            _recentErrors.Enqueue(line.Trim());
            while (_recentErrors.Count > 18)
            {
                _recentErrors.Dequeue();
            }
        }
    }

    private string GetRecentErrorSummary()
    {
        lock (_recentErrors)
        {
            var useful = _recentErrors
                .Where(line =>
                    line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("could not", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("busy", StringComparison.OrdinalIgnoreCase))
                .TakeLast(4)
                .ToList();

            if (useful.Count == 0)
            {
                useful = _recentErrors.TakeLast(3).ToList();
            }

            return useful.Count == 0
                ? string.Empty
                : string.Join(" ", useful);
        }
    }

    private async Task ReadJpegPreviewAsync(
        Stream stream,
        ChannelWriter<EncodedPreviewFrame> frames,
        CancellationToken cancellationToken)
    {
        try
        {
            await JpegPreviewPipe.ReadAsync(stream, frames,
                () => Interlocked.Increment(ref _invalidPreviewFrameCount), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Expected during stop.
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                RecordingError?.Invoke(
                    this,
                    $"Recording continued, but the live preview stopped: {ex.Message}");
            }
        }
        finally
        {
            frames.TryComplete();
        }
    }

    private async Task DecodePreviewAsync(ChannelReader<EncodedPreviewFrame> frames, long generation, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (EncodedPreviewFrame frame in frames.ReadAllAsync(cancellationToken))
            {
                if (generation == SegmentGeneration)
                {
                    EmitJpeg(frame, generation);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void EmitJpeg(EncodedPreviewFrame encoded, long generation)
    {
        try
        {
            using var jpeg = new MemoryStream(encoded.Bytes, writable: false);
            using var image = Image.FromStream(jpeg, useEmbeddedColorManagement: false);
            var frame = new Bitmap(image);
            Interlocked.Increment(ref _decodedPreviewFrameCount);
            Interlocked.Exchange(ref _lastPreviewFrameUtcTicks, DateTime.UtcNow.Ticks);
            PreviewFrameReady?.Invoke(this, new RecordingPreviewFrame(frame, generation, encoded.Timestamp));
        }
        catch
        {
            Interlocked.Increment(ref _invalidPreviewFrameCount);
            // Ignore a single incomplete preview frame.
        }
    }

    private async Task ConcatenateSegmentsAsync(
        IReadOnlyList<string> segments,
        string outputPath)
    {
        if (string.IsNullOrWhiteSpace(_ffmpegPath) ||
            string.IsNullOrWhiteSpace(_sessionFolder))
        {
            throw new InvalidOperationException("FFmpeg is not available for finalizing.");
        }

        var listPath = Path.Combine(_sessionFolder, "segments.txt");

        var lines = segments.Select(path =>
            $"file '{path.Replace("'", "'\\''")}'");

        await File.WriteAllLinesAsync(listPath, lines, new UTF8Encoding(false));

        var startInfo = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };

        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("concat");
        startInfo.ArgumentList.Add("-safe");
        startInfo.ArgumentList.Add("0");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(listPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("copy");
        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(outputPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("FFmpeg could not finalize the recording.");

        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        if (process.ExitCode != 0 || !File.Exists(outputPath))
        {
            throw new InvalidOperationException(
                "The recording segments were captured, but could not be joined. " +
                error);
        }
    }

    private static async Task<bool> WaitForExitWithTimeoutAsync(
        Process process,
        int milliseconds)
    {
        using var timeout = new CancellationTokenSource(milliseconds);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task AwaitReaderTasksAsync()
    {
        var tasks = new[] { _previewTask, _previewDecodeTask, _errorTask }
            .Where(task => task is not null)
            .Cast<Task>()
            .ToArray();

        if (tasks.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(1800));
        }
        catch
        {
            // Reader tasks are best effort during shutdown.
        }

        _previewTask = null;
        _previewDecodeTask = null;
        _errorTask = null;
    }

    private void CleanupSessionFolder()
    {
        if (string.IsNullOrWhiteSpace(_sessionFolder))
        {
            return;
        }

        try
        {
            if (Directory.Exists(_sessionFolder))
            {
                Directory.Delete(_sessionFolder, recursive: true);
            }
        }
        catch
        {
            // A leftover hidden temp folder is safer than deleting user media.
        }

        _sessionFolder = null;
        _segments.Clear();
    }

    private sealed record FfmpegStopResult(
        DateTime StopRequestedUtc,
        bool NaturalExit,
        bool EmergencyKillRequired,
        int? ExitCode,
        string? SegmentPath,
        Exception? StopRequestException);

    private sealed class RecordingFinalizationException : InvalidOperationException
    {
        public RecordingFinalizationException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(RecordingService));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            CancelSessionAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Do not block application shutdown.
        }
    }
}
