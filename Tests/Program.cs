using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Threading.Channels;
using TapeLadyCaptureSuite.Models;
using TapeLadyCaptureSuite.Services;

internal static class Program
{
    private static int _passed;
    private static int _failed;
    private static string _folder = "";
    private static string _ffmpeg = "";
    private static readonly Dictionary<string, string> Fixtures = [];

    private static async Task<int> Main()
    {
        _ffmpeg = Environment.GetEnvironmentVariable("TLCS_TEST_FFMPEG") ?? "";
        if (!File.Exists(_ffmpeg))
        {
            Console.Error.WriteLine("Set TLCS_TEST_FFMPEG to the absolute path of ffmpeg.exe.");
            return 2;
        }
        _folder = Path.Combine(Path.GetTempPath(), "tlcs-reliability-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        try
        {
            foreach ((string name, Color color) in new[] { ("grey", Color.Gray), ("blue", Color.Blue), ("black", Color.Black) })
            {
                await Test($"{name} calibrated standby", () =>
                {
                    using var frame = MakeFrame(color);
                    BlankFrameFeatures first = BlankScreenDetection.Analyze(frame, null);
                    BlankFrameFeatures second = BlankScreenDetection.Analyze(frame, first);
                    Equal(BlankClassification.BlankCandidate, BlankScreenDetection.Classify(second, Profile(first)));
                });
            }
            await Test("unprofiled lens-cap is unknown", () =>
            {
                using var frame = MakeFrame(Color.Black);
                var first = BlankScreenDetection.Analyze(frame, null);
                Equal(BlankClassification.Unknown, BlankScreenDetection.Classify(BlankScreenDetection.Analyze(frame, first), null));
            });
            await Test("dark moving footage is content", () =>
            {
                using var firstFrame = MakeFrame(Color.FromArgb(8, 8, 8));
                using var secondFrame = MakeFrame(Color.FromArgb(20, 20, 20));
                var first = BlankScreenDetection.Analyze(firstFrame, null);
                Equal(BlankClassification.Content, BlankScreenDetection.Classify(BlankScreenDetection.Analyze(secondFrame, first), Profile(first)));
            });
            await Test("stationary textured dark footage is content", () =>
            {
                using var standby = MakeFrame(Color.Black);
                using var footage = MakeFrame(Color.Black);
                using (Graphics graphics = Graphics.FromImage(footage))
                {
                    graphics.FillRectangle(Brushes.DimGray, 30, 30, 140, 90);
                }
                var profile = Profile(BlankScreenDetection.Analyze(standby, null));
                var frame = BlankScreenDetection.Analyze(footage, null);
                Equal(BlankClassification.Content, BlankScreenDetection.Classify(BlankScreenDetection.Analyze(footage, frame), profile));
            });
            await Test("identical stationary image is fundamentally ambiguous", () =>
            {
                using var frame = MakeFrame(Color.Black);
                var first = BlankScreenDetection.Analyze(frame, null);
                Equal(BlankClassification.BlankCandidate, BlankScreenDetection.Classify(BlankScreenDetection.Analyze(frame, first), Profile(first)));
            });
            await Test("blank timer carries across selected grey and black profiles", TestBlankProfileTransitions);
            await Test("unselected black and dark footage do not qualify", TestUnselectedBlankProfiles);
            await Test("audio and stale monitoring reset a profile transition", TestBlankTransitionSafety);
            await Test("blank profile transition requires stable confirmation", TestBlankTransitionConfidence);
            await Test("multiple existing blank profiles survive state reload", TestBlankProfilePersistence);
            await Test("legacy blank profile loads without selection migration", TestLegacyBlankProfile);
            await Test("legacy signatures migrate separately without data loss", TestEquipmentMigration);
            await Test("equipment move preserves signatures and rejects incompatible targets", TestEquipmentMoves);
            await Test("equipment selection persists per capture configuration", TestEquipmentSelection);
            await Test("learned signature takes precedence over matching legacy screen", TestEquipmentSignatureSelection);
            await Test("equipment signature transitions and automatic stop safeguards", TestEquipmentAutoStop);
            await Test("review list scope and non-destructive removal persist safely", TestReviewQueue);
            await Test("originals-first copy and review promotion survive restart", TestOriginalsFirstCopy);
            await Test("originals-first trim preserves source and refuses overwrite", TestOriginalsFirstTrim);
            await Test("queued trim recovery rejects changed files and destination collisions", TestQueuedTrimRecovery);
            await Test("delivery never includes Originals files", TestOriginalsDeliveryGate);
            string? appAssembly = Environment.GetEnvironmentVariable("TLCS_TEST_APP_ASSEMBLY");
            if (!string.IsNullOrWhiteSpace(appAssembly))
                await Test("equipment controls are present without legacy selection controls", () => TestEquipmentUi(appAssembly));
            await Test("calibrated stereo noise qualifies only for its source", TestCalibratedNoise);
            await Test("calibration rejects activity, invalid values and unstable noise", TestInvalidAudioCalibration);
            await Test("audio calibration persists with existing profiles", TestAudioCalibrationPersistence);
            await Test("calibrated blank evidence fails closed on stale and unavailable data", TestCalibratedEvidence);
            await Test("every audio window can reset a calibrated blank interval", TestCalibratedAudioEvents);
            await Test("profile transition uses target audio calibration", TestTransitionAudioCalibration);
            await Test("blank audio event queue is bounded and reports overflow", TestBlankAudioQueue);

            AudioMeasurement silence = Measurement(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
            long now = Stopwatch.GetTimestamp();
            TimeSpan age = TimeSpan.FromSeconds(3);
            await Test("fresh calibrated digital silence can qualify", () =>
                Check(BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now, silence, age)));
            await Test("disabled legacy blank stop cannot qualify", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(false, true, BlankClassification.BlankCandidate, now, silence, age)));
            await Test("missing profile cannot qualify", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, false, BlankClassification.BlankCandidate, now, silence, age)));
            await Test("unknown classification cannot qualify", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.Unknown, now, silence, age)));
            await Test("stale frame cannot qualify", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now - 10 * Stopwatch.Frequency, silence, age)));
            await Test("frame gaps invalidate temporal continuity", () =>
            {
                Check(!BlankScreenDetection.HasContinuousFrames(now - 10 * Stopwatch.Frequency, now, age));
                Check(!BlankScreenDetection.HasContinuousFrames(now, now, age));
                Check(BlankScreenDetection.HasContinuousFrames(now - Stopwatch.Frequency, now, age));
            });
            await Test("stale audio cannot qualify", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now,
                    silence with { Timestamp = now - 10 * Stopwatch.Frequency }, age)));
            await Test("unavailable audio cannot qualify", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now, null, age)));
            await Test("silent legitimate footage without explicit profile keeps recording", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, false, BlankClassification.Unknown, now, silence, age)));
            await Test("future monitoring timestamp is rejected", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate,
                    now + 10 * Stopwatch.Frequency, silence, age)));
            await Test("audio-only content prevents blank stop", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now,
                    Measurement(-90, -100, double.NegativeInfinity, double.NegativeInfinity), age)));
            await Test("right-channel activity prevents blank stop", () =>
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now,
                    Measurement(double.NegativeInfinity, double.NegativeInfinity, -30, -40), age)));
            await Test("brief audio resets an existing blank interval", () =>
            {
                Check(BlankScreenDetection.HadAudioActivity(now, now + 1));
                Check(!BlankScreenDetection.HadAudioActivity(now, now - 1));
                Check(!BlankScreenDetection.HadAudioActivity(0, now));
            });

            await Test("stereo statistics and negative infinity parse", TestParser);
            await Test("positive decoded peak is measured", () =>
            {
                var parser = new AudioStatisticsParser();
                Feed(parser, "[Parsed_ametadata_2 @ x] frame:0", "[Parsed_ametadata_2 @ x] lavfi.astats.1.Peak_level=1.5",
                    "[Parsed_ametadata_2 @ x] lavfi.astats.1.RMS_level=-10",
                    "[Parsed_ametadata_2 @ x] lavfi.astats.2.Peak_level=-10");
                Check(parser.Parse("[Parsed_ametadata_2 @ x] lavfi.astats.2.RMS_level=-20")?.LeftPeakDb == 1.5);
            });
            await Test("malformed statistics never produce measurement", () =>
            {
                var parser = new AudioStatisticsParser();
                Feed(parser, "[Parsed_ametadata_2 @ x] frame:0", "[Parsed_ametadata_2 @ x] lavfi.astats.1.Peak_level=bad");
                Check(parser.InvalidWindow);
                Feed(parser,
                    "[Parsed_ametadata_2 @ x] lavfi.astats.1.RMS_level=-30",
                    "[Parsed_ametadata_2 @ x] lavfi.astats.2.Peak_level=-30",
                    "[Parsed_ametadata_2 @ x] lavfi.astats.2.RMS_level=-30");
                Check(parser.Parse("[Parsed_ametadata_2 @ x] frame:1") is null);
                Check(!parser.InvalidWindow);
            });
            await Test("session frame resets incomplete statistics", () =>
            {
                var parser = new AudioStatisticsParser();
                Feed(parser, "[Parsed_ametadata_2 @ x] frame:0", "[Parsed_ametadata_2 @ x] lavfi.astats.1.Peak_level=-10",
                    "[Parsed_ametadata_2 @ x] frame:1", "[Parsed_ametadata_2 @ x] lavfi.astats.1.RMS_level=-20",
                    "[Parsed_ametadata_2 @ x] lavfi.astats.2.Peak_level=-10");
                Check(parser.Parse("[Parsed_ametadata_2 @ x] lavfi.astats.2.RMS_level=-20") is null);
            });
            await Test("old recording segment audio cannot be reused", TestSegmentIsolation);
            await Test("delayed statistics cannot appear fresh", () =>
            {
                var delayed = silence with { MediaStartSeconds = 1 };
                Check(AudioStatisticsParser.VerifyRecordingFreshness(
                    delayed, Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency, TimeSpan.FromSeconds(3)) is null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(
                    delayed, Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency, TimeSpan.FromSeconds(3)) is not null);
            });
            await Test("missing statistics timestamp cannot appear fresh", () =>
                Check(AudioStatisticsParser.VerifyRecordingFreshness(
                    silence, Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency, TimeSpan.FromSeconds(3)) is null));
            await Test("DirectShow origin accounts for slow device startup", () =>
            {
                long now = Stopwatch.GetTimestamp();
                long segment = now - 10 * Stopwatch.Frequency;
                long expectedOrigin = now - 6 * Stopwatch.Frequency;
                string header = $"  Duration: N/A, start: {((double)expectedOrigin / Stopwatch.Frequency).ToString("F6", CultureInfo.InvariantCulture)}, bitrate: 1536 kb/s";
                Check(DirectShowAudioClock.TryGetOrigin(header, segment, now, out long origin));
                Check(Math.Abs(origin - expectedOrigin) <= Stopwatch.Frequency / 1_000_000 + 1);
                var sample = silence with { Timestamp = now, MediaStartSeconds = 4.5 };
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample, segment, age) is null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample, origin, age) is not null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample with { MediaStartSeconds = 1 }, origin, age) is null);
            });
            await Test("DirectShow reference clock conversion validates graph and rejects delayed clocks", () =>
            {
                long now = Stopwatch.GetTimestamp();
                long segment = now - 10 * Stopwatch.Frequency;
                long reference = 12_345_000_000;
                string header = "2026-12-30 10:00:00.000   Duration: N/A, start: 1230.000000, bitrate: 1536 kb/s";
                Check(DirectShowAudioClock.TryGetReferenceOrigin(header, segment, now, now, reference, out long origin));
                Check(origin < now - 4 * Stopwatch.Frequency);
                var sample = silence with { Timestamp = now, MediaStartSeconds = 4 };
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample, origin, age) is not null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample with { MediaStartSeconds = 1 }, origin, age) is null);
                DateTime wall = DateTime.Now;
                string prefix = wall.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
                string packet = $"{prefix} passing through packet of type audio size 100 timestamp {reference - 10000} orig timestamp {reference - 10000} graph timestamp {reference - 10000}";
                Check(DirectShowAudioClock.TryValidatePacket(packet, reference, wall));
                Check(!DirectShowAudioClock.TryValidatePacket(packet, reference + 5_000_000, wall));
                Check(!DirectShowAudioClock.TryValidatePacket(packet, reference, wall.AddSeconds(1)));
                Check(!DirectShowAudioClock.TryValidatePacket(packet.Replace("graph timestamp", "bad"), reference, wall));
                Check(!DirectShowAudioClock.TryGetReferenceOrigin(header, now, now, now, reference, out _));
            });
            await Test("invalid or unrelated DirectShow timestamp origin fails closed", () =>
            {
                long now = Stopwatch.GetTimestamp();
                long segment = now - 10 * Stopwatch.Frequency;
                string future = ((double)(now + Stopwatch.Frequency) / Stopwatch.Frequency).ToString("F6", CultureInfo.InvariantCulture);
                string old = ((double)(segment - Stopwatch.Frequency) / Stopwatch.Frequency).ToString("F6", CultureInfo.InvariantCulture);
                foreach (string header in new[] { "Duration: N/A", "Duration: N/A, start: N/A", "Duration: N/A, start: 0",
                             $"Duration: N/A, start: {future}", $"Duration: N/A, start: {old}", "other: 5, start: 123" })
                    Check(!DirectShowAudioClock.TryGetOrigin(header, segment, now, out _));
                Check(AudioStatisticsParser.VerifyRecordingFreshness(silence with { MediaStartSeconds = 0 }, 0, age) is null);
            });
            await Test("statistics use window start and reject invalid clocks", () =>
            {
                long arrival = Stopwatch.GetTimestamp();
                long segment = arrival - 2 * Stopwatch.Frequency;
                var sample = silence with { Timestamp = arrival, MediaStartSeconds = 1.5 };
                AudioMeasurement? valid = AudioStatisticsParser.VerifyRecordingFreshness(sample, segment, age);
                Check(valid is not null && valid.Timestamp == segment + (long)(1.5 * Stopwatch.Frequency));
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample with { MediaStartSeconds = 2.1 }, segment, age) is null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample with { Timestamp = segment - 1 }, segment, age) is null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample with { Timestamp = arrival + Stopwatch.Frequency }, segment, age) is null);
                Check(AudioStatisticsParser.VerifyRecordingFreshness(sample with { MediaStartSeconds = double.NaN }, segment, age) is null);
            });
            await Test("stale and unavailable monitoring stays warned and blocks blank stop", () =>
            {
                AudioMeasurement stale = silence with { Timestamp = Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency };
                Equal(RecordingAudioAvailability.Waiting, RecordingAudioMonitoring.GetAvailability(null, age, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)));
                foreach (AudioMeasurement? audio in new AudioMeasurement?[] { null, stale })
                {
                    for (int i = 0; i < 3; i++)
                    {
                        Equal(RecordingAudioAvailability.Unavailable, RecordingAudioMonitoring.GetAvailability(audio, age, TimeSpan.FromSeconds(6 + i), TimeSpan.FromSeconds(5)));
                        Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, Stopwatch.GetTimestamp(), audio, age));
                    }
                }
            });
            await Test("state saves more than 500 history records", TestLargeHistory);
            await Test("pending QC jobs survive state reload", TestPendingPersistence);
            await Test("corrupt state is not silently replaced", TestCorruptState);
            await Test("persistence failure is surfaced", () =>
            {
                bool threw = false;
                try { AppStateService.Save(new AppState(), Path.Combine(_folder, "bad\0state.json")); }
                catch (ArgumentException) { threw = true; }
                Check(threw);
            });
            await Test("pending promotion recovery and ambiguity", TestRecovery);
            await Test("promotion journal survives move and replacement", TestPromotionRecovery);
            await Test("project completion policy fails closed", TestGate);
            await Test("delivery gate blocks pending quality", TestDeliveryGate);

            await Test("actual FFmpeg stereo statistics parser", TestActualFfmpegStatistics);
            await Test("repeated 1x FFmpeg audio and JPEG with jitter and delayed statistics", TestRealtimeStatistics);
            await Test("recording reader warns on stale audio while video continues", TestRecordingReaderStaleAudio);
            await Test("QC detects active stereo", async () =>
            {
                var result = await Analyze("active", "0.1*sin(2*PI*440*t)|0.1*sin(2*PI*660*t)");
                Equal(QualityState.Passed, result.State);
                Check(result.LeftRmsDb is > -40 && result.RightRmsDb is > -40);
            });
            await Test("QC detects digital silence in AAC", async () =>
            {
                var result = await Analyze("silence", "0|0");
                Check(result.SilenceWarning && result.State == QualityState.Warning);
            });
            await Test("QC detects extremely quiet audio", async () =>
            {
                var result = await Analyze("quiet", "0.00005*sin(2*PI*440*t)|0.00005*sin(2*PI*440*t)");
                Check(result.SilenceWarning);
            });
            await Test("QC detects one-channel audio", async () =>
            {
                var result = await Analyze("one-channel", "0.1*sin(2*PI*440*t)|0");
                Check(result.SilenceWarning && result.LeftRmsDb > result.RightRmsDb);
            });
            await Test("QC detects sustained silent sections", async () =>
            {
                var result = await Analyze("silent-section",
                    "if(lt(t\\,1)\\,0.1*sin(2*PI*440*t)\\,0)|if(lt(t\\,1)\\,0.1*sin(2*PI*660*t)\\,0)");
                Check(result.SilenceWarning && result.SilentSections.Count > 0);
            });
            await Test("QC detects a sustained one-channel dropout", async () =>
            {
                var result = await Analyze("channel-dropout",
                    "if(lt(t\\,1)\\,0.1*sin(2*PI*440*t)\\,0)|0.1*sin(2*PI*660*t)");
                Check(result.SilenceWarning && result.SilentSections.Any(section => section.StartsWith("Left:", StringComparison.Ordinal)));
            });
            await Test("QC correlates silence with calibrated blank video", async () =>
            {
                string path = await Fixture("silence", "0|0");
                using var image = MakeFrame(Color.Gray);
                var profile = Profile(BlankScreenDetection.Analyze(image, null));
                var result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None, [profile]);
                if (result.SilenceWarning || result.State != QualityState.Passed)
                    throw new InvalidOperationException($"QC {result.State}: {string.Join(", ", result.SilentSections)}");
            });
            await Test("blank video does not excuse a single silent audio channel", async () =>
            {
                string path = await Fixture("one-channel", "0.1*sin(2*PI*440*t)|0");
                using var image = MakeFrame(Color.Gray);
                var profile = Profile(BlankScreenDetection.Analyze(image, null));
                var result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None, [profile]);
                Check(result.SilenceWarning && result.SilentSections.Any(section => section.StartsWith("Right:", StringComparison.Ordinal)));
            });
            await Test("blank correlation retains silent content outside confirmed intervals", () =>
            {
                List<string> remaining = RecordingQualityService.ExcludeConfirmedBlank(
                    ["Both: 0s - 20s", "Left: 0s - 20s", "Right: 0s - 20s"], [(5, 15)]);
                Check(remaining.Contains("Both: 0s - 5s") && remaining.Contains("Both: 15s - 20s"));
                Check(remaining.Count == 6);
                Check(RecordingQualityService.ExcludeConfirmedBlank(["Left: 0s - 20s"], [(0, 20)])
                    .SequenceEqual(["Left: 0s - 20s"]));
            });
            await Test("QC flags audio shorter than video", async () =>
            {
                string path = await Fixture("short-audio", "0.1*sin(2*PI*440*t)|0.1*sin(2*PI*440*t)", 2);
                var result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None);
                Check(result.OtherWarning && result.VideoDurationSeconds - result.AudioDurationSeconds > 2);
            });
            await Test("QC flags missing expected audio", async () =>
            {
                string path = await Fixture("missing", null);
                RecordingQualityResult result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None);
                Check(result.OtherWarning && !result.HasAudio);
            });
            await Test("QC requires verification for intentionally silent source", async () =>
            {
                string path = await Fixture("missing", null);
                RecordingQualityResult result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, false, CancellationToken.None);
                Check(result.SilenceWarning && !result.OtherWarning && result.State == QualityState.Warning);
            });
            await Test("QC rejects audio-only files", async () =>
            {
                string path = Path.Combine(_folder, "audio-only.mp4");
                await RunFfmpeg("-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
                    "sine=frequency=440:duration=2", "-c:a", "aac", "-y", path);
                RecordingQualityResult result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None);
                Equal(QualityState.Failed, result.State);
                Check(!result.HasVideo);
            });
            await Test("QC fails corrupt file", async () =>
            {
                string path = Path.Combine(_folder, "corrupt.mp4");
                await File.WriteAllTextAsync(path, "not an mp4");
                bool threw = false;
                try { await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None); }
                catch (InvalidDataException) { threw = true; }
                Check(threw);
            });
            await Test("QC cancellation surfaces cancellation", async () =>
            {
                string path = await Fixture("active", "0.1*sin(2*PI*440*t)|0.1*sin(2*PI*660*t)");
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                bool cancelled = false;
                try { await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, cancellation.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                Check(cancelled);
            });
            await Test("active QC process stops before cancellation returns", TestActiveQcCancellation);
            await Test("quality job terminates its child on close", TestQualityJobClose);
            await Test("bounded parser throughput", TestParserPerformance);
            await Test("preview pipe drops frames without blocking", TestPreviewPipe);
            await Test("preview pipe recovers after oversized frame", TestOversizedPreview);
            await Test("FFmpeg statistics pipe stress", TestFfmpegPipeStress);
            await Test("FFmpeg simultaneous JPEG and statistics pipes", TestDualPipeStress);
            await Test("recording encoding and preview pipeline with synthetic media", TestRecordingPipeline);
            await Test("QC rejects truncated fast-start recording", TestTruncatedRecording);
            string? hardwareVideo = Environment.GetEnvironmentVariable("TLCS_TEST_DSHOW_VIDEO");
            string? hardwarePin = Environment.GetEnvironmentVariable("TLCS_TEST_DSHOW_AUDIO_PIN");
            if (!string.IsNullOrWhiteSpace(hardwareVideo) && !string.IsNullOrWhiteSpace(hardwarePin))
                await Test("DirectShow hardware recording audio freshness", () => TestDirectShowHardware(hardwareVideo, hardwarePin));
        }
        finally
        {
            Directory.Delete(_folder, recursive: true);
        }
        Console.WriteLine($"RESULT: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task Test(string name, Action action) => await Test(name, () => { action(); return Task.CompletedTask; });

    private static async Task Test(string name, Func<Task> action)
    {
        string? filter = Environment.GetEnvironmentVariable("TLCS_TEST_FILTER");
        if (!string.IsNullOrWhiteSpace(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
        try { await action(); _passed++; Console.WriteLine($"PASS {name}"); }
        catch (Exception ex) { _failed++; Console.WriteLine($"FAIL {name}: {ex}"); }
    }

    private static Bitmap MakeFrame(Color color)
    {
        var bitmap = new Bitmap(320, 240);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.Clear(color);
        return bitmap;
    }

    private static BlankScreenProfile Profile(BlankFrameFeatures frame) => new()
    {
        Red = frame.Red, Green = frame.Green, Blue = frame.Blue,
        ColorVariation = frame.ColorVariation, EdgeDetail = frame.EdgeDetail
    };

    private static void TestEquipmentMigration()
    {
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var audio = Measurement(-59, -77, -60, -78);
        var grey = new BlankScreenProfile { Name = "Grey", VideoDevice = "capture", Input = "S-Video", Red = 120 };
        grey.AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(audio, 5).ToArray(), source);
        var black = new BlankScreenProfile { Name = "Black", VideoDevice = "capture", Input = "S-Video" };
        var state = new AppState { BlankProfiles = [grey, black] };
        Check(BlankEquipmentService.MigrateLegacy(state));
        Check(state.LegacyBlankProfilesMigrated && state.BlankEquipmentProfiles.Count == 2 && state.BlankProfiles.Count == 2);
        Check(state.BlankEquipmentProfiles[0].Signatures.Single().Id == grey.Id);
        Check(state.BlankEquipmentProfiles[1].Signatures.Single().Id == black.Id);
        Check(!ReferenceEquals(grey, state.BlankEquipmentProfiles[0].Signatures[0]));
        Check(BlankScreenDetection.AudioMatches(state.BlankEquipmentProfiles[0].Signatures[0].AudioCalibration, source, audio));
        Check(!BlankEquipmentService.MigrateLegacy(state) && state.BlankEquipmentProfiles.Count == 2);
        string path = Path.Combine(_folder, "equipment-migration", "state.json");
        AppStateService.Save(state, path);
        AppState loaded = AppStateService.Load(path);
        Check(!BlankEquipmentService.MigrateLegacy(loaded) && loaded.BlankProfiles.Count == 2 &&
            loaded.BlankEquipmentProfiles.Count == 2);
        var duplicate = new AppState
        {
            BlankProfiles = [grey, grey],
        };
        bool rejected = false;
        try { BlankEquipmentService.MigrateLegacy(duplicate); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected && duplicate.BlankEquipmentProfiles.Count == 0 && !duplicate.LegacyBlankProfilesMigrated);
    }

    private static void TestReviewQueue()
    {
        Guid firstProject = Guid.NewGuid(), secondProject = Guid.NewGuid();
        string media = Path.Combine(_folder, "review-item.mp4");
        File.WriteAllText(media, "test");
        var first = new CaptureHistoryItem { ProjectId = firstProject, OutputPath = media };
        var second = new CaptureHistoryItem { ProjectId = secondProject, OutputPath = media };
        Check(ReviewQueuePolicy.Includes(first, firstProject, false, 0));
        Check(!ReviewQueuePolicy.Includes(second, firstProject, false, 0));
        Check(ReviewQueuePolicy.Includes(second, firstProject, true, 0));
        Check(!ReviewQueuePolicy.SetHidden([first, second], true, () => false));
        Check(!first.HiddenFromReview && !second.HiddenFromReview);
        string path = Path.Combine(_folder, "review-queue", "state.json");
        var state = new AppState { History = [first, second] };
        Check(ReviewQueuePolicy.SetHidden([first, second], true, () =>
        {
            AppStateService.Save(state, path);
            return true;
        }));
        var saved = AppStateService.Load(path).History;
        Check(saved.Count == 2 && saved.All(item => item.HiddenFromReview));
        Check(File.Exists(media) && !ReviewQueuePolicy.Includes(saved[0], firstProject, false, 0));
        Check(ReviewQueuePolicy.Includes(saved[0], firstProject, false, 2));
        Check(RecordingQualityPolicy.IsUnresolved(saved[0]));
        Check(ReviewQueuePolicy.SetHidden(saved, false, () => true));
        Check(saved.All(item => !item.HiddenFromReview));
    }

    private static async Task TestOriginalsFirstCopy()
    {
        string folder = Path.Combine(_folder, "originals-copy");
        string finished = Path.Combine(folder, "tape.mp4");
        string original = CaptureFileLayout.OriginalPath(finished);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        await File.WriteAllTextAsync(original, "original-data");
        var item = new CaptureHistoryItem { OutputPath = original, FinishedOutputPath = finished };
        string statePath = Path.Combine(folder, "state.json");
        var state = new AppState { History = [item] };
        bool Persist() { AppStateService.Save(state, statePath); return true; }
        ReviewPromotionService.QueueCopy(item, Persist);
        Check(item.PendingReviewPromotion is { AwaitingCopy: true } && !File.Exists(finished));
        state = AppStateService.Load(statePath);
        item = state.History.Single();
        int saveCount = 0;
        bool FailAfterMove()
        {
            saveCount++;
            if (saveCount == 2) return false;
            return Persist();
        }
        bool failed = false;
        try { await ReviewPromotionService.RecoverAsync(item, FailAfterMove, CancellationToken.None); }
        catch (IOException) { failed = true; }
        Check(failed && File.Exists(original) && File.Exists(finished) && item.PendingReviewPromotion is not null);
        state = AppStateService.Load(statePath);
        item = state.History.Single();
        await ReviewPromotionService.RecoverAsync(item, Persist, CancellationToken.None);
        Check(item.PendingReviewPromotion is null && item.ReviewStatus == CaptureReviewStatus.CompleteNoTrimNeeded);
        Check(item.OutputPath == finished && item.OriginalBackupPath == original && item.Quality?.State == QualityState.Pending);
        Check(await File.ReadAllTextAsync(original) == await File.ReadAllTextAsync(finished));
        Check(RecordingQualityPolicy.IsUnresolved(item));
    }

    private static async Task TestOriginalsFirstTrim()
    {
        string folder = Path.Combine(_folder, "originals-trim");
        string finished = Path.Combine(folder, "tape.mp4");
        string original = CaptureFileLayout.OriginalPath(finished);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.Copy(await Fixture("active", "0.1*sin(2*PI*440*t)|0.1*sin(2*PI*660*t)"), original);
        long length = new FileInfo(original).Length;
        var item = new CaptureHistoryItem { OutputPath = original, FinishedOutputPath = finished };
        var request = new TrimRequest(item, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TrimMethod.FastLossless, 7);
        var result = await new ReviewTrimService().TrimAsync(_ffmpeg, request, CancellationToken.None);
        Check(result.StagingPath is not null && File.Exists(result.StagingPath) && !File.Exists(finished));
        ReviewPromotionService.QueueTrim(item, result.StagingPath!,
            7, result.FinalDurationSeconds, 1, 5, TrimMethod.FastLossless, () => true);
        await ReviewPromotionService.RecoverAsync(item, () => true, CancellationToken.None);
        Check(File.Exists(original) && new FileInfo(original).Length == length && File.Exists(finished));
        Check(item.OutputPath == finished && item.OriginalBackupPath == original && item.Quality?.State == QualityState.Pending);
        item.OutputPath = original;
        bool failed = false;
        try { await new ReviewTrimService().TrimAsync(_ffmpeg, request, CancellationToken.None); }
        catch (IOException) { failed = true; }
        Check(failed && File.Exists(original) && File.Exists(finished));
    }

    private static void TestOriginalsDeliveryGate()
    {
        string folder = Path.Combine(_folder, "originals-delivery");
        string finished = Path.Combine(folder, "tape.mp4");
        string original = CaptureFileLayout.OriginalPath(finished);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.WriteAllText(original, "original");
        var project = new CustomerProject { IsCompleted = true };
        var item = new CaptureHistoryItem { ProjectId = project.Id, OutputPath = original,
            FinishedOutputPath = finished, ReviewStatus = CaptureReviewStatus.CompleteNoTrimNeeded };
        DeliveryPlan plan = ProjectDeliveryService.BuildPlan(project, [item]);
        Check(!plan.CanDeliver && plan.Candidates.Count == 0 &&
            plan.BlockingReasons.Any(reason => reason.Contains("delivery folder", StringComparison.Ordinal)));
        Check(CaptureFileLayout.IsInsideOriginals(original) && !CaptureFileLayout.IsInsideOriginals(finished));
        item.OutputPath = "invalid\0path";
        plan = ProjectDeliveryService.BuildPlan(project, [item]);
        Check(!plan.CanDeliver && plan.Candidates.Count == 0);
    }

    private static async Task TestQueuedTrimRecovery()
    {
        string folder = Path.Combine(_folder, "trim-recovery");
        string finished = Path.Combine(folder, "tape.mp4");
        string original = CaptureFileLayout.OriginalPath(finished);
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        await File.WriteAllTextAsync(original, "original");
        string staged = Path.Combine(folder, ".tlcs-review-test.mp4");
        await File.WriteAllTextAsync(staged, "prepared trim");
        var item = new CaptureHistoryItem { OutputPath = original, FinishedOutputPath = finished };
        string statePath = Path.Combine(folder, "state.json");
        var state = new AppState { History = [item] };
        bool Persist() { AppStateService.Save(state, statePath); return true; }
        bool rejected = false;
        try { ReviewPromotionService.QueueTrim(item, staged, 10, 5, 1, 6, TrimMethod.FastLossless, () => false); }
        catch (IOException) { rejected = true; }
        Check(rejected && item.PendingReviewPromotion is null && File.Exists(staged));
        ReviewPromotionService.QueueTrim(item, staged, 10, 5, 1, 6, TrimMethod.FastLossless, Persist);
        state = AppStateService.Load(statePath);
        item = state.History.Single();
        await File.AppendAllTextAsync(staged, "changed");
        rejected = false;
        try { await ReviewPromotionService.RecoverAsync(item, Persist, CancellationToken.None); }
        catch (IOException) { rejected = true; }
        Check(rejected && File.Exists(original) && !File.Exists(finished) && item.PendingReviewPromotion is not null);
        await File.WriteAllTextAsync(staged, "prepared trim");
        File.SetLastWriteTimeUtc(staged, item.PendingReviewPromotion!.ModifiedUtc);
        await File.WriteAllTextAsync(finished, "existing");
        rejected = false;
        try { await ReviewPromotionService.RecoverAsync(item, Persist, CancellationToken.None); }
        catch (IOException) { rejected = true; }
        Check(rejected && await File.ReadAllTextAsync(finished) == "existing" && File.Exists(staged));
    }

    private static void TestEquipmentMoves()
    {
        var grey = new BlankScreenProfile { Name = "Grey", VideoDevice = "capture", Input = "S-Video" };
        var black = new BlankScreenProfile { Name = "Black", VideoDevice = "capture", Input = "S-Video" };
        var deck = new BlankEquipmentProfile { Name = "Deck", VideoDevice = "capture", Input = "S-Video", Signatures = [grey] };
        var old = new BlankEquipmentProfile { Name = "End", VideoDevice = "capture", Input = "S-Video", Signatures = [black] };
        var incompatible = new BlankEquipmentProfile { VideoDevice = "other", Input = "S-Video" };
        bool rejected = false;
        try { BlankEquipmentService.MoveSignature(old, incompatible, black); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && old.Signatures.Single() == black && incompatible.Signatures.Count == 0);
        BlankEquipmentService.MoveSignature(old, deck, black);
        Check(old.Signatures.Count == 0 && deck.Signatures.Count == 2 && deck.Signatures[1].Id == black.Id);
        string path = Path.Combine(_folder, "equipment-move", "state.json");
        AppStateService.Save(new AppState { LegacyBlankProfilesMigrated = true, BlankEquipmentProfiles = [deck, old] }, path);
        AppState loaded = AppStateService.Load(path);
        Check(loaded.BlankEquipmentProfiles[0].Signatures.Select(item => item.Id).SequenceEqual([grey.Id, black.Id]));
    }

    private static void TestEquipmentSelection()
    {
        var first = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var other = first with { PinName = "Other" };
        var selections = new List<BlankEquipmentSelection>();
        Guid grey = Guid.NewGuid(), black = Guid.NewGuid(), replacement = Guid.NewGuid();
        BlankEquipmentService.RememberSelection(selections, "device", "S-Video", first, grey);
        BlankEquipmentService.RememberSelection(selections, "device", "S-Video", other, black);
        BlankEquipmentService.RememberSelection(selections, "device", "Composite", first, black);
        BlankEquipmentService.RememberSelection(selections, "DEVICE", "S-Video", first, replacement);
        string path = Path.Combine(_folder, "equipment-selection", "state.json");
        AppStateService.Save(new AppState { BlankEquipmentSelections = selections }, path);
        var saved = AppStateService.Load(path).BlankEquipmentSelections;
        Check(saved.Count == 3 && saved.Single(item => BlankEquipmentService.Matches(item, "device", "S-Video", first)).EquipmentId == replacement);
        Check(saved.Single(item => BlankEquipmentService.Matches(item, "device", "S-Video", other)).EquipmentId == black);
        Check(saved.Single(item => BlankEquipmentService.Matches(item, "device", "Composite", first)).EquipmentId == black);
        Check(!saved.Any(item => BlankEquipmentService.Matches(item, "different", "S-Video", first)));
    }

    private static void TestEquipmentSignatureSelection()
    {
        using var image = MakeFrame(Color.Gray);
        BlankFrameFeatures first = BlankScreenDetection.Analyze(image, null);
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var quiet = Measurement(-59, -77, -60, -78);
        BlankScreenProfile legacy = Profile(first);
        legacy.VideoDevice = "device"; legacy.Input = "S-Video";
        BlankScreenProfile learned = Profile(first);
        learned.VideoDevice = "device"; learned.Input = "S-Video";
        learned.AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet, 5).ToArray(), source);
        var equipment = new BlankEquipmentProfile
        {
            VideoDevice = "device", Input = "S-Video", Signatures = [legacy, learned]
        };
        var active = BlankEquipmentService.ActiveSignatures(equipment, "DEVICE", "S-Video", source, quiet);
        var assessment = BlankScreenDetection.Assess(BlankScreenDetection.Analyze(image, first), active, null);
        Check(assessment.ProfileId == learned.Id);
        Check(BlankScreenDetection.BlockReason(true, false, active[0], source, assessment.Classification,
            Stopwatch.GetTimestamp(), quiet, TimeSpan.FromSeconds(3), true) is null);
        Check(BlankEquipmentService.ActiveSignatures(equipment, "different", "S-Video", source, quiet).Count == 0);
    }

    private static void TestEquipmentAutoStop()
    {
        using var greyImage = MakeFrame(Color.Gray);
        using var blackImage = MakeFrame(Color.Black);
        var greyFrame = BlankScreenDetection.Analyze(greyImage, null);
        var blackFrame = BlankScreenDetection.Analyze(blackImage, null);
        var equipment = new BlankEquipmentProfile { Signatures = [Profile(greyFrame), Profile(blackFrame)] };
        var timer = new BlankScreenTimer();
        long start = Stopwatch.GetTimestamp(), f = Stopwatch.Frequency;
        var grey = BlankScreenDetection.Assess(BlankScreenDetection.Analyze(greyImage, greyFrame), equipment.Signatures, null);
        timer.Update(grey, true, true, 0, start);
        Check(!timer.ShouldStop(true, true, TimeSpan.FromSeconds(5), start + 4 * f));
        var blackTransition = BlankScreenDetection.Assess(BlankScreenDetection.Analyze(blackImage, greyFrame), equipment.Signatures, timer.LastProfileId);
        timer.Update(blackTransition, true, true, 0, start + 4 * f);
        Check(!timer.ShouldStop(true, true, TimeSpan.FromSeconds(5), start + 9 * f));
        var black = BlankScreenDetection.Assess(BlankScreenDetection.Analyze(blackImage, blackFrame), equipment.Signatures, timer.LastProfileId);
        timer.Update(black, true, true, 0, start + 9 * f);
        Check(!timer.ShouldStop(true, false, TimeSpan.FromSeconds(5), start + 10 * f));
        Check(!timer.ShouldStop(false, true, TimeSpan.FromSeconds(5), start + 10 * f));
        Check(timer.ShouldStop(true, true, TimeSpan.FromSeconds(5), start + 10 * f));
        timer.Update(black, true, false, 0, start + 11 * f);
        Check(!timer.ShouldStop(true, true, TimeSpan.FromSeconds(5), start + 20 * f));
    }

    private static void TestEquipmentUi(string assemblyPath)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assembly assembly = Assembly.LoadFrom(assemblyPath);
                Type type = assembly.GetType("TapeLadyCaptureSuite.MainForm", throwOnError: true)!;
                using var form = (System.Windows.Forms.Form)Activator.CreateInstance(type, nonPublic: true)!;
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var combo = (System.Windows.Forms.ComboBox)type.GetField("_equipmentProfileCombo", flags)!.GetValue(form)!;
                var learn = (System.Windows.Forms.Button)type.GetField("_learnBlankButton", flags)!.GetValue(form)!;
                var manage = (System.Windows.Forms.Button)type.GetField("_manageEquipmentButton", flags)!.GetValue(form)!;
                Check(combo.DropDownStyle == System.Windows.Forms.ComboBoxStyle.DropDownList && combo.Parent is not null);
                Check(learn.Text == "Learn Blank Screen" && learn.Parent == combo.Parent);
                Check(manage.Text == "Manage..." && manage.Parent == combo.Parent);
                Check(type.GetField("_blankProfilesButton", flags) is null && type.GetField("_learnBlankAudioButton", flags) is null);
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new InvalidOperationException("Equipment interface failed to initialize.", error);
    }

    private static void TestCalibratedNoise()
    {
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var background = Measurement(-59, -77, -60, -78);
        BlankAudioCalibration calibration = BlankScreenDetection.LearnAudio(
            Enumerable.Repeat(background, 5).ToArray(), source) ?? throw new InvalidOperationException("Calibration failed.");
        Check(BlankScreenDetection.AudioMatches(calibration, source, Measurement(-55, -75, -57, -76)));
        Check(!BlankScreenDetection.AudioMatches(calibration, source, Measurement(-59, -77, -53, -78)));
        Check(!BlankScreenDetection.AudioMatches(calibration, source, Measurement(-59, -73, -60, -78)));
        Check(!BlankScreenDetection.AudioMatches(calibration, source, Measurement(-59, -77, -60, -55)));
        Check(!BlankScreenDetection.AudioMatches(calibration, source with { PinName = "other" }, background));
        Check(!BlankScreenDetection.AudioMatches(calibration, source, null));
        Check(!BlankScreenDetection.AudioMatches(null, source, background));
        Check(!BlankScreenDetection.AudioMatches(calibration, source, background with { LeftRmsDb = double.NaN }));
    }

    private static void TestInvalidAudioCalibration()
    {
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var quiet = Measurement(-60, -77, -60, -77);
        Check(BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet, 4).ToArray(), source) is null);
        Check(BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet, 5).ToArray(), null) is null);
        Check(BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet with { RightPeakDb = -20 }, 5).ToArray(), source) is null);
        Check(BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet with { LeftRmsDb = double.NaN }, 5).ToArray(), source) is null);
        Check(BlankScreenDetection.LearnAudio([quiet, quiet, quiet, quiet, quiet with { LeftRmsDb = -68 }], source) is null);
        Check(BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet with { LeftPeakDb = -50 }, 5).ToArray(), source) is null);
    }

    private static void TestAudioCalibrationPersistence()
    {
        string path = Path.Combine(_folder, "audio-profile", "state.json");
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var background = Measurement(-59, -77, -60, -78);
        var profile = new BlankScreenProfile
        {
            AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(background, 5).ToArray(), source)
        };
        AppStateService.Save(new AppState { BlankProfiles = [profile] }, path);
        BlankScreenProfile saved = AppStateService.Load(path).BlankProfiles.Single();
        Equal(profile.Id, saved.Id);
        Check(BlankScreenDetection.AudioMatches(saved.AudioCalibration, source, background));
    }

    private static void TestCalibratedEvidence()
    {
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var quiet = Measurement(-59, -77, -60, -78);
        var profile = new BlankScreenProfile
        {
            AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet, 5).ToArray(), source)
        };
        long now = Stopwatch.GetTimestamp();
        TimeSpan age = TimeSpan.FromSeconds(3);
        string? Gate(BlankScreenProfile? selected, AudioSourceInfo? audioSource, BlankClassification classification,
            long frame, AudioMeasurement? audio) =>
            BlankScreenDetection.BlockReason(true, false, selected, audioSource, classification, frame, audio, age, true);
        Check(Gate(profile, source, BlankClassification.BlankCandidate, now, quiet) is null);
        Check(Gate(profile, source, BlankClassification.Unknown, now, quiet) is not null);
        Check(Gate(null, source, BlankClassification.BlankCandidate, now, quiet) is not null);
        Check(Gate(profile, source, BlankClassification.BlankCandidate, now - 10 * Stopwatch.Frequency, quiet) is not null);
        Check(Gate(profile, source, BlankClassification.BlankCandidate, now, null) is not null);
        Check(Gate(profile, source, BlankClassification.BlankCandidate, now, quiet with { Timestamp = now - 10 * Stopwatch.Frequency }) is not null);
        Check(Gate(profile, source with { PinName = "other" }, BlankClassification.BlankCandidate, now, quiet) is not null);
        Check(Gate(profile, source, BlankClassification.BlankCandidate, now, quiet with { RightPeakDb = -20 }) is not null);
        profile.AudioCalibration = null;
        Check(Gate(profile, source, BlankClassification.BlankCandidate, now, quiet) is not null);
    }

    private static void TestCalibratedAudioEvents()
    {
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var quiet = Measurement(-59, -77, -60, -78) with { SegmentGeneration = 42 };
        var profile = new BlankScreenProfile
        {
            AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(quiet, 5).ToArray(), source)
        };
        var assessment = new BlankFrameAssessment(BlankClassification.BlankCandidate, profile.Id);
        TimeSpan age = TimeSpan.FromSeconds(3);
        foreach (AudioMeasurement? violation in new AudioMeasurement?[]
        {
            null, quiet with { RightPeakDb = -20 }, quiet with { SegmentGeneration = 41 },
            quiet with { Timestamp = Stopwatch.GetTimestamp() - 10 * Stopwatch.Frequency },
            quiet with { LeftRmsDb = double.NaN }
        })
        {
            var timer = new BlankScreenTimer();
            timer.Update(assessment, true, true, 0, Stopwatch.GetTimestamp());
            Check(timer.ObserveAudio(quiet, profile, source, 42, age) is null && timer.IsActive);
            Check(timer.ObserveAudio(violation, profile, source, 42, age) is not null && !timer.IsActive);
            timer.ObserveAudio(quiet, profile, source, 42, age);
            Check(!timer.IsActive);
        }
    }

    private static void TestTransitionAudioCalibration()
    {
        var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, "EZCAP", "capture", "Output3");
        var greyAudio = Measurement(-70, -85, -70, -85) with { SegmentGeneration = 1 };
        var blackAudio = Measurement(-59, -77, -60, -78) with { SegmentGeneration = 1 };
        var grey = new BlankScreenProfile
        {
            AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(greyAudio, 5).ToArray(), source)
        };
        var black = new BlankScreenProfile
        {
            AudioCalibration = BlankScreenDetection.LearnAudio(Enumerable.Repeat(blackAudio, 5).ToArray(), source)
        };
        var timer = new BlankScreenTimer();
        long start = Stopwatch.GetTimestamp();
        timer.Update(new BlankFrameAssessment(BlankClassification.BlankCandidate, grey.Id), true, true, 0, start);
        timer.Update(new BlankFrameAssessment(BlankClassification.ProfileTransition, black.Id), true, true, 0,
            start + Stopwatch.Frequency);
        Check(timer.AudioProfileId == black.Id);
        Check(timer.ObserveAudio(blackAudio, black, source, 1, TimeSpan.FromSeconds(3)) is null);
        timer.Update(new BlankFrameAssessment(BlankClassification.BlankCandidate, black.Id), true, true, 0,
            start + 2 * Stopwatch.Frequency);
        Check(timer.IsActive && timer.GetElapsed(start + 3 * Stopwatch.Frequency) == TimeSpan.FromSeconds(2));
    }

    private static void TestBlankAudioQueue()
    {
        using var recording = new RecordingService();
        MethodInfo publish = typeof(RecordingService).GetMethod("PublishBlankAudio", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Blank audio publisher missing.");
        var sample = Measurement(-59, -77, -60, -78);
        for (int i = 0; i < 40; i++) publish.Invoke(recording, [sample]);
        Check(recording.TakeBlankAudioOverflow());
        Check(!recording.TakeBlankAudioOverflow());
        int count = 0;
        while (recording.TryReadBlankAudio(out _)) count++;
        Equal(32, count);
    }

    private static void TestBlankProfileTransitions()
    {
        using var grey = MakeFrame(Color.Gray);
        using var black = MakeFrame(Color.Black);
        BlankFrameFeatures greyFirst = BlankScreenDetection.Analyze(grey, null);
        BlankFrameFeatures blackFirst = BlankScreenDetection.Analyze(black, null);
        BlankScreenProfile[] profiles = [Profile(greyFirst), Profile(blackFirst)];
        BlankFrameFeatures greyStable = BlankScreenDetection.Analyze(grey, greyFirst);
        var timer = new BlankScreenTimer();
        long start = Stopwatch.GetTimestamp();
        long frequency = Stopwatch.Frequency;
        BlankFrameAssessment initial = BlankScreenDetection.Assess(greyStable, profiles, null);
        Equal(BlankClassification.BlankCandidate, initial.Classification);
        timer.Update(initial, true, true, 0, start);
        BlankFrameFeatures blackChange = BlankScreenDetection.Analyze(black, greyStable);
        BlankFrameAssessment toBlack = BlankScreenDetection.Assess(blackChange, profiles, timer.LastProfileId);
        Equal(BlankClassification.ProfileTransition, toBlack.Classification);
        timer.Update(toBlack, true, true, 0, start + 5 * frequency);
        Check(timer.IsActive && timer.IsTransitioning && timer.GetElapsed(start + 8 * frequency) == TimeSpan.FromSeconds(5));
        BlankFrameFeatures blackStable = BlankScreenDetection.Analyze(black, blackChange);
        BlankFrameAssessment confirmed = BlankScreenDetection.Assess(blackStable, profiles, timer.LastProfileId);
        Equal(BlankClassification.BlankCandidate, confirmed.Classification);
        timer.Update(confirmed, true, true, 0, start + 8 * frequency);
        Check(timer.IsActive && !timer.IsTransitioning && timer.GetElapsed(start + 10 * frequency) == TimeSpan.FromSeconds(7));
        BlankFrameFeatures greyChange = BlankScreenDetection.Analyze(grey, blackStable);
        timer.Update(BlankScreenDetection.Assess(greyChange, profiles, timer.LastProfileId), true, true, 0, start + 10 * frequency);
        Check(timer.IsTransitioning);
        BlankFrameFeatures greyAgain = BlankScreenDetection.Analyze(grey, greyChange);
        timer.Update(BlankScreenDetection.Assess(greyAgain, profiles, timer.LastProfileId), true, true, 0, start + 11 * frequency);
        Check(timer.IsActive && !timer.IsTransitioning && timer.GetElapsed(start + 12 * frequency) == TimeSpan.FromSeconds(8));
    }

    private static void TestUnselectedBlankProfiles()
    {
        using var grey = MakeFrame(Color.Gray);
        using var black = MakeFrame(Color.Black);
        using var dark = MakeFrame(Color.FromArgb(18, 12, 8));
        BlankFrameFeatures greyFirst = BlankScreenDetection.Analyze(grey, null);
        BlankScreenProfile profile = Profile(greyFirst);
        BlankFrameFeatures blackFirst = BlankScreenDetection.Analyze(black, null);
        Equal(BlankClassification.Content, BlankScreenDetection.Assess(
            BlankScreenDetection.Analyze(black, blackFirst), [profile], null).Classification);
        BlankFrameFeatures darkFirst = BlankScreenDetection.Analyze(dark, null);
        Equal(BlankClassification.Content, BlankScreenDetection.Assess(
            BlankScreenDetection.Analyze(dark, darkFirst), [profile], null).Classification);
        using var textured = MakeFrame(Color.Black);
        using (Graphics graphics = Graphics.FromImage(textured))
            graphics.FillRectangle(Brushes.DimGray, 30, 30, 140, 90);
        BlankFrameFeatures texturedFirst = BlankScreenDetection.Analyze(textured, null);
        Equal(BlankClassification.Content, BlankScreenDetection.Assess(
            BlankScreenDetection.Analyze(textured, texturedFirst), [profile, Profile(blackFirst)], null).Classification);
        Equal(BlankClassification.Unknown, BlankScreenDetection.Assess(
            BlankScreenDetection.Analyze(black, blackFirst), [], null).Classification);
    }

    private static void TestBlankTransitionSafety()
    {
        long start = Stopwatch.GetTimestamp();
        long frequency = Stopwatch.Frequency;
        Guid grey = Guid.NewGuid(), black = Guid.NewGuid();
        var candidate = new BlankFrameAssessment(BlankClassification.BlankCandidate, grey);
        var transition = new BlankFrameAssessment(BlankClassification.ProfileTransition, black);
        var timer = new BlankScreenTimer();
        timer.Update(candidate, true, true, 0, start);
        timer.Update(transition, true, true, 0, start + frequency);
        timer.ValidateEvidence(true, start + 2 * frequency);
        Check(!timer.IsActive);
        timer.Update(candidate, true, true, 0, start + 3 * frequency);
        timer.Update(transition, true, true, 0, start + 4 * frequency);
        timer.ValidateEvidence(false, 0);
        Check(!timer.IsActive);

        TimeSpan maximumAge = TimeSpan.FromSeconds(3);
        long now = Stopwatch.GetTimestamp();
        AudioMeasurement silence = Measurement(double.NegativeInfinity, double.NegativeInfinity,
            double.NegativeInfinity, double.NegativeInfinity);
        AudioMeasurement active = Measurement(-20, -30, -20, -30);
        foreach (bool fresh in new[]
        {
            BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now, active, maximumAge),
            BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now, null, maximumAge),
            BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now - 10 * frequency, silence, maximumAge),
            BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, now,
                silence with { Timestamp = now - 10 * frequency }, maximumAge)
        })
        {
            timer.Update(candidate, true, true, 0, start);
            timer.Update(transition, true, true, 0, start + frequency);
            timer.ValidateEvidence(fresh, 0);
            Check(!timer.IsActive);
        }
    }

    private static void TestBlankTransitionConfidence()
    {
        long start = Stopwatch.GetTimestamp();
        Guid grey = Guid.NewGuid(), black = Guid.NewGuid();
        var candidate = new BlankFrameAssessment(BlankClassification.BlankCandidate, grey);
        var transition = new BlankFrameAssessment(BlankClassification.ProfileTransition, black);
        var timer = new BlankScreenTimer();
        timer.Update(transition, true, true, 0, start);
        Check(!timer.IsActive);
        timer.Update(candidate, true, true, 0, start);
        timer.Update(transition, true, true, 0, start + Stopwatch.Frequency);
        timer.Update(transition, true, true, 0, start + 2 * Stopwatch.Frequency);
        Check(!timer.IsActive);
        timer.Update(candidate, true, true, 0, start);
        timer.Update(new BlankFrameAssessment(BlankClassification.ProfileTransition, grey), true, true, 0, start + Stopwatch.Frequency);
        Check(!timer.IsActive);
        timer.Update(candidate, true, true, 0, start);
        timer.Update(transition, true, true, 0, start + Stopwatch.Frequency);
        timer.Update(new BlankFrameAssessment(BlankClassification.Unknown, null), true, true, 0, start + 2 * Stopwatch.Frequency);
        Check(!timer.IsActive);
        timer.Update(candidate, true, true, 0, start);
        timer.Update(transition, true, true, 0, start + Stopwatch.Frequency);
        timer.Update(candidate, true, true, 0, start + 2 * Stopwatch.Frequency);
        Check(timer.IsActive && timer.LastProfileId == grey && timer.GetElapsed(start + 2 * Stopwatch.Frequency) == TimeSpan.Zero);
    }

    private static void TestBlankProfilePersistence()
    {
        string path = Path.Combine(_folder, "profiles", "state.json");
        var grey = new BlankScreenProfile { Name = "DVCPro Grey", VideoDevice = "capture", Input = "S-Video", Red = 120, Green = 120, Blue = 120 };
        var black = new BlankScreenProfile { Name = "DVCPro Black", VideoDevice = "capture", Input = "S-Video" };
        AppStateService.Save(new AppState { BlankProfiles = [grey, black] }, path);
        AppState state = AppStateService.Load(path);
        Check(state.BlankProfiles.Count == 2 && state.BlankProfiles[0].Id == grey.Id &&
            state.BlankProfiles[1].Id == black.Id && state.BlankProfiles[0].Red == 120);
    }

    private static void TestLegacyBlankProfile()
    {
        string path = Path.Combine(_folder, "legacy-profile.json");
        File.WriteAllText(path, """
            {"BlankProfiles":[{"Version":1,"Name":"Legacy Grey","VideoDevice":"capture","Input":"S-Video",
            "Red":128,"Green":128,"Blue":128,"ColorVariation":0,"EdgeDetail":0}]}
            """);
        AppState state = AppStateService.Load(path);
        Check(state.BlankProfiles.Count == 1 && state.BlankProfiles[0].Id != Guid.Empty);
        using var frame = MakeFrame(Color.Gray);
        BlankFrameFeatures first = BlankScreenDetection.Analyze(frame, null);
        Equal(BlankClassification.BlankCandidate, BlankScreenDetection.Assess(
            BlankScreenDetection.Analyze(frame, first), state.BlankProfiles, null).Classification);
    }

    private static AudioMeasurement Measurement(double lp, double lr, double rp, double rr) =>
        new(lp, lr, rp, rr, Stopwatch.GetTimestamp());

    private static void Feed(AudioStatisticsParser parser, params string[] lines)
    {
        foreach (string line in lines) parser.Parse(line);
    }

    private static void TestParser()
    {
        var parser = new AudioStatisticsParser();
        Feed(parser, "[Parsed_ametadata_2 @ x] frame:0", "[Parsed_ametadata_2 @ x] lavfi.astats.1.Peak_level=-20",
            "[Parsed_ametadata_2 @ x] lavfi.astats.1.RMS_level=-23",
            "[Parsed_ametadata_2 @ x] lavfi.astats.2.Peak_level=-inf");
        AudioMeasurement? result = parser.Parse("[Parsed_ametadata_2 @ x] lavfi.astats.2.RMS_level=-inf");
        Check(result is not null && result.LeftPeakDb == -20 && double.IsNegativeInfinity(result.RightRmsDb));
    }

    private static void TestSegmentIsolation()
    {
        using var recording = new RecordingService();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldInfo generation = typeof(RecordingService).GetField("_segmentGeneration", flags)!;
        FieldInfo measurement = typeof(RecordingService).GetField("_audioMeasurement", flags)!;
        generation.SetValue(recording, 2L);
        measurement.SetValue(recording, Measurement(-10, -20, -10, -20) with { SegmentGeneration = 1 });
        Check(recording.LatestAudioMeasurement is null);
        measurement.SetValue(recording, Measurement(-10, -20, -10, -20) with { SegmentGeneration = 2 });
        Check(recording.LatestAudioMeasurement is not null);
    }

    private static void TestLargeHistory()
    {
        string path = Path.Combine(_folder, "state", "state.json");
        var state = new AppState();
        for (int i = 0; i < 625; i++) state.History.Add(new CaptureHistoryItem { TapeLabel = i.ToString() });
        AppStateService.Save(state, path);
        Equal(625, AppStateService.Load(path).History.Count);
    }

    private static void TestCorruptState()
    {
        string path = Path.Combine(_folder, "invalid-state.json");
        File.WriteAllText(path, "{invalid");
        bool threw = false;
        try { AppStateService.Load(path); }
        catch (JsonException) { threw = true; }
        Check(threw && File.ReadAllText(path) == "{invalid");
    }

    private static void TestPendingPersistence()
    {
        string path = Path.Combine(_folder, "pending-state", "state.json");
        var state = new AppState();
        state.History.Add(new CaptureHistoryItem
        {
            OutputPath = "example.mp4",
            Quality = new RecordingQualityResult
            {
                State = QualityState.Pending,
                AudioExpected = false,
                AwaitingFinalization = true,
                PromotionStagingPath = "staging.mp4"
            }
        });
        AppStateService.Save(state, path);
        RecordingQualityResult? loaded = AppStateService.Load(path).History[0].Quality;
        Check(loaded is { State: QualityState.Pending, AudioExpected: false, AwaitingFinalization: true } &&
              loaded.PromotionStagingPath == "staging.mp4");
    }

    private static void TestRecovery()
    {
        string path = Path.Combine(_folder, "promoted.mp4");
        File.WriteAllText(path, "saved");
        var info = new FileInfo(path);
        var item = new CaptureHistoryItem { OutputPath = path, Quality = new RecordingQualityResult
        {
            AwaitingFinalization = true, PromotionStagingPath = Path.Combine(_folder, "missing-staging.mp4"),
            PromotionSizeBytes = info.Length, PromotionModifiedUtc = info.LastWriteTimeUtc
        } };
        Check(RecordingQualityPolicy.CanRecoverPromotedRecording(item));
        item.Quality.PreviousSizeBytes = info.Length;
        item.Quality.PreviousModifiedUtc = info.LastWriteTimeUtc;
        Check(!RecordingQualityPolicy.CanRecoverPromotedRecording(item));
    }

    private static void TestPromotionRecovery()
    {
        foreach (bool replace in new[] { false, true })
        {
            string staging = Path.Combine(_folder, $"staging-{replace}.mp4");
            string target = Path.Combine(_folder, $"target-{replace}.mp4");
            File.WriteAllText(staging, "new recording");
            if (replace) File.WriteAllText(target, "previous");
            var old = new FileInfo(target);
            var staged = new FileInfo(staging);
            var item = new CaptureHistoryItem { OutputPath = target, Quality = new RecordingQualityResult
            {
                AwaitingFinalization = true, PromotionStagingPath = staging,
                PromotionSizeBytes = staged.Length, PromotionModifiedUtc = staged.LastWriteTimeUtc,
                PreviousSizeBytes = old.Exists ? old.Length : null,
                PreviousModifiedUtc = old.Exists ? old.LastWriteTimeUtc : null
            } };
            Check(!RecordingQualityPolicy.CanRecoverPromotedRecording(item));
            if (replace) File.Replace(staging, target, null);
            else File.Move(staging, target);
            Check(RecordingQualityPolicy.CanRecoverPromotedRecording(item));
        }
    }

    private static void TestGate()
    {
        string path = Path.Combine(_folder, "gate.mp4");
        File.WriteAllText(path, "fixture");
        var info = new FileInfo(path);
        var project = new CustomerProject();
        var item = new CaptureHistoryItem { ProjectId = project.Id, OutputPath = path,
            Quality = new RecordingQualityResult { State = QualityState.Warning, SilenceWarning = true,
                FileSizeBytes = info.Length, FileModifiedUtc = info.LastWriteTimeUtc,
                AnalyzedAt = DateTime.UtcNow, HasVideo = true, HasAudio = true } };
        Check(RecordingQualityPolicy.IsUnresolved(item));
        item.Quality.SilentSourceVerified = true;
        Check(!RecordingQualityPolicy.IsUnresolved(item));
        item.Quality.OtherWarning = true;
        Check(RecordingQualityPolicy.IsUnresolved(item));
        item.Quality.OtherWarning = false;
        item.Quality.State = QualityState.Pending;
        Check(RecordingQualityPolicy.UnresolvedForProject(project, [item]).Count == 1);
        item.Quality.State = QualityState.Passed;
        File.AppendAllText(path, "changed");
        Check(RecordingQualityPolicy.IsUnresolved(item));
    }

    private static void TestDeliveryGate()
    {
        var project = new CustomerProject { IsCompleted = true };
        var item = new CaptureHistoryItem { ProjectId = project.Id, Quality = new RecordingQualityResult() };
        DeliveryPlan plan = ProjectDeliveryService.BuildPlan(project, [item]);
        Check(plan.BlockingReasons.Any(reason => reason.Contains("quality", StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task TestActualFfmpegStatistics()
    {
        string stderr = await RunFfmpeg("-hide_banner", "-nostats", "-v", "info", "-f", "lavfi",
            "-i", "aevalsrc=0.1*sin(2*PI*440*t)|0:s=48000:d=2",
            "-af", "asetnsamples=n=48000:p=0,astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print",
            "-f", "null", "-");
        var parser = new AudioStatisticsParser();
        AudioMeasurement? result = null;
        foreach (string line in stderr.Split('\n')) result = parser.Parse(line) ?? result;
        Check(result is not null && result.LeftPeakDb > -25 &&
            double.IsNegativeInfinity(result.RightRmsDb) && result.MediaStartSeconds.HasValue);
    }

    private static async Task TestRealtimeStatistics()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await TestRealtimeStatisticsRun(attempt);
        }
    }

    private static async Task TestRealtimeStatisticsRun(int attempt)
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[]
        {
            "-hide_banner", "-nostats", "-v", "info", "-filter_threads", "1",
            "-re", "-f", "lavfi", "-i", "testsrc2=s=160x120:r=10:d=7",
            "-re", "-f", "lavfi", "-i", "aevalsrc=0|0:s=48000:d=7",
            "-map", "0:v:0", "-map", "1:a:0", "-c:v", "libx264", "-preset", "ultrafast", "-threads:v", "1",
            "-c:a", "aac", "-b:a", "128k",
            "-af", "aresample=48000,aformat=channel_layouts=stereo,asetnsamples=n=48000:p=0,astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print",
            "-f", "null", "-",
            "-map", "0:v:0", "-an", "-vf", "fps=2,scale=160:120,format=yuvj420p",
            "-c:v", "mjpeg", "-threads:v", "1", "-f", "image2pipe", "pipe:1"
        }) info.ArgumentList.Add(arg);
        long start = Stopwatch.GetTimestamp();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var frames = Channel.CreateBounded<EncodedPreviewFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        Task preview = Task.Run(async () =>
        {
            try { await JpegPreviewPipe.ReadAsync(process.StandardOutput.BaseStream, frames.Writer,
                () => throw new InvalidOperationException("Invalid JPEG."), timeout.Token); }
            finally { frames.Writer.TryComplete(); }
        });
        int frameCount = 0;
        Task consume = Task.Run(async () =>
        {
            await foreach (EncodedPreviewFrame frame in frames.Reader.ReadAllAsync(timeout.Token))
            {
                Check(frame.Bytes.Length > 4);
                frameCount++;
                await Task.Delay(35, timeout.Token);
            }
        });
        var parser = new AudioStatisticsParser();
        int fresh = 0, measured = 0;
        var timings = new List<string>();
        var firstBlock = new List<string>();
        bool capturingFirst = false, replayChecked = false;
        try
        {
            while (await process.StandardError.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.Contains("Parsed_ametadata_", StringComparison.Ordinal))
                {
                    if (line.Contains("] frame:", StringComparison.Ordinal))
                    {
                        if (firstBlock.Count == 0) capturingFirst = true;
                        else capturingFirst = false;
                        await Task.Delay(new[] { 15, 80, 175 }[(measured + attempt) % 3], timeout.Token);
                    }
                    if (capturingFirst) firstBlock.Add(line);
                }

                AudioMeasurement? measurement = parser.Parse(line);
                if (measurement is not null)
                {
                    measured++;
                    AudioMeasurement? valid = AudioStatisticsParser.VerifyRecordingFreshness(measurement, start, TimeSpan.FromSeconds(3));
                    timings.Add($"pts={measurement.MediaStartSeconds:0.000}, elapsed={Stopwatch.GetElapsedTime(start).TotalSeconds:0.000}, fresh={valid is not null}");
                    if (valid is not null) fresh++;
                }

                if (!replayChecked && firstBlock.Count >= 5 && Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(4.2))
                {
                    var delayedParser = new AudioStatisticsParser();
                    AudioMeasurement? delayed = null;
                    foreach (string saved in firstBlock) delayed = delayedParser.Parse(saved) ?? delayed;
                    Check(delayed is not null);
                    AudioMeasurement? stale = AudioStatisticsParser.VerifyRecordingFreshness(delayed!, start, TimeSpan.FromSeconds(3));
                    Check(stale is null && !process.HasExited);
                    Equal(RecordingAudioAvailability.Unavailable, RecordingAudioMonitoring.GetAvailability(stale, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(5)));
                    Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate, Stopwatch.GetTimestamp(), stale, TimeSpan.FromSeconds(3)));
                    replayChecked = true;
                }
            }
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(preview, consume);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
            if (process.ExitCode != 0 || measured < 6 || fresh != measured || frameCount < 10 || !replayChecked ||
                elapsed < TimeSpan.FromSeconds(6))
                throw new InvalidOperationException($"run {attempt + 1}, exit {process.ExitCode}, fresh {fresh}/{measured}, JPEGs {frameCount}, replay {replayChecked}: {string.Join("; ", timings)}");
            Console.WriteLine($"REALTIME run {attempt + 1}: {fresh}/{measured} fresh windows, {frameCount} JPEGs, {elapsed.TotalSeconds:0.00}s, stale replay rejected");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task TestRecordingReaderStaleAudio()
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[]
        {
            "-hide_banner", "-nostats", "-v", "info", "-filter_threads", "1",
            "-re", "-f", "lavfi", "-i", "testsrc2=s=160x120:r=10:d=10",
            "-re", "-f", "lavfi", "-i", "aevalsrc=0|0:s=48000:d=2",
            "-map", "0:v:0", "-map", "1:a:0", "-c:v", "libx264", "-preset", "ultrafast", "-threads:v", "1",
            "-c:a", "aac", "-b:a", "128k",
            "-af", "aresample=48000,aformat=channel_layouts=stereo,asetnsamples=n=48000:p=0,astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print",
            "-f", "null", "-",
            "-map", "0:v:0", "-an", "-vf", "fps=2,scale=160:120,format=yuvj420p",
            "-c:v", "mjpeg", "-threads:v", "1", "-f", "image2pipe", "pipe:1"
        }) info.ArgumentList.Add(arg);
        long start = Stopwatch.GetTimestamp();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var recording = new RecordingService();
        string? readerError = null;
        recording.RecordingError += (_, error) => readerError = error;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(RecordingService).GetField("_segmentGeneration", flags)!.SetValue(recording, 1L);
        typeof(RecordingService).GetField("_segmentStartedTicks", flags)!.SetValue(recording, start);
        typeof(RecordingService).GetField("_audioMediaOriginTicks", flags)!.SetValue(recording, start);
        Task errors = (Task)typeof(RecordingService).GetMethod("ReadErrorOutputAsync", flags)!
            .Invoke(recording, [process, 1L, timeout.Token])!;
        var frames = Channel.CreateBounded<EncodedPreviewFrame>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        int frameCount = 0;
        Task preview = Task.Run(async () =>
        {
            try { await JpegPreviewPipe.ReadAsync(process.StandardOutput.BaseStream, frames.Writer,
                () => throw new InvalidOperationException("Invalid JPEG."), timeout.Token); }
            finally { frames.Writer.TryComplete(); }
        });
        Task consume = Task.Run(async () =>
        {
            await foreach (EncodedPreviewFrame frame in frames.Reader.ReadAllAsync(timeout.Token))
            {
                if (frame.Bytes.Length > 4) Interlocked.Increment(ref frameCount);
            }
        });
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.7), timeout.Token);
            Check(recording.LatestAudioMeasurement is { } initial && initial.IsFresh(TimeSpan.FromSeconds(3)));
            await Task.Delay(TimeSpan.FromSeconds(4.5), timeout.Token);
            AudioMeasurement? stale = recording.LatestAudioMeasurement;
            Check(stale is not null && !stale.IsFresh(TimeSpan.FromSeconds(3)) && !process.HasExited);
            for (int i = 0; i < 2; i++)
            {
                Equal(RecordingAudioAvailability.Unavailable, RecordingAudioMonitoring.GetAvailability(
                    stale, TimeSpan.FromSeconds(3), Stopwatch.GetElapsedTime(start), TimeSpan.FromSeconds(5)));
                Check(!BlankScreenDetection.HasFreshEvidence(true, true, BlankClassification.BlankCandidate,
                    Stopwatch.GetTimestamp(), stale, TimeSpan.FromSeconds(3)));
                int before = Volatile.Read(ref frameCount);
                await Task.Delay(TimeSpan.FromSeconds(0.6), timeout.Token);
                Check(!process.HasExited && Volatile.Read(ref frameCount) > before);
            }
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(errors, preview, consume);
            Check(process.ExitCode == 0 && readerError is null);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task TestDirectShowHardware(string videoDevice, string audioPin)
    {
        string output = Path.Combine(_folder, "directshow-hardware.mp4");
        using var recording = new RecordingService();
        int previewFrames = 0;
        string? error = null;
        string? profileState = Environment.GetEnvironmentVariable("TLCS_TEST_BLANK_PROFILES_STATE");
        var hardwareEquipment = new BlankEquipmentProfile();
        if (!string.IsNullOrEmpty(profileState))
        {
            AppState state = AppStateService.Load(profileState);
            BlankEquipmentService.MigrateLegacy(state);
            hardwareEquipment.Signatures.AddRange(state.BlankEquipmentProfiles
                .Where(item => item.Input == "S-Video").SelectMany(item => item.Signatures));
        }
        List<BlankScreenProfile> hardwareProfiles = hardwareEquipment.Signatures;
        var matches = new Dictionary<Guid, int>();
        BlankFrameFeatures? previousFrame = null;
        long lastFrameTicks = 0;
        var sync = new object();
        recording.PreviewFrameReady += (_, preview) =>
        {
            try
            {
                if (hardwareProfiles.Count > 0)
                {
                    BlankFrameFeatures current = BlankScreenDetection.Analyze(preview.Image, previousFrame);
                    lock (sync)
                    {
                        previousFrame = current;
                        lastFrameTicks = preview.Timestamp;
                        foreach (BlankScreenProfile profile in hardwareProfiles)
                            if (BlankScreenDetection.Classify(current, profile) == BlankClassification.BlankCandidate)
                                matches[profile.Id] = matches.GetValueOrDefault(profile.Id) + 1;
                    }
                }
                Interlocked.Increment(ref previewFrames);
            }
            finally { preview.Image.Dispose(); }
        };
        recording.RecordingError += (_, message) => error = message;
        try
        {
            await recording.StartSessionAsync(_ffmpeg, videoDevice,
                new AudioSourceInfo(AudioSourceKind.VideoDevicePin, audioPin, videoDevice, audioPin), output);
            int freshChecks = 0, unavailableChecks = 0;
            double? lastPts = null;
            int distinctWindows = 0;
            var actualAudio = new List<AudioMeasurement>();
            for (int second = 1; second <= 28; second++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                AudioMeasurement? measurement = recording.LatestAudioMeasurement;
                if (measurement is not null && measurement.MediaStartSeconds != lastPts)
                {
                    lastPts = measurement.MediaStartSeconds;
                    distinctWindows++;
                    actualAudio.Add(measurement);
                }
                if (second >= 8)
                {
                    if (measurement is not null && measurement.IsFresh(TimeSpan.FromSeconds(3))) freshChecks++;
                    else unavailableChecks++;
                }
            }
            int frames = Volatile.Read(ref previewFrames);
            long dropped = recording.DroppedFrames;
            Check(recording.IsRecording);
            Console.WriteLine($"DSHOW {freshChecks} fresh checks, {unavailableChecks} unavailable checks, {distinctWindows} audio windows, {frames} preview frames, {dropped} dropped frames");
            Console.WriteLine($"DSHOW clock: {recording.AudioClockDiagnostics}");
            Console.WriteLine($"DSHOW clock failures: {recording.AudioClockFailures}");
            Console.WriteLine($"DSHOW last rejection: {recording.AudioClockLastRejection}");
            if (unavailableChecks != 0 || freshChecks != 21 || distinctWindows < 20 || frames < 40 || error is not null)
                throw new InvalidOperationException($"DirectShow monitoring failed: fresh={freshChecks}, unavailable={unavailableChecks}, windows={distinctWindows}, preview={frames}, error={error}");
            if (hardwareProfiles.Count > 0)
            {
                var source = new AudioSourceInfo(AudioSourceKind.VideoDevicePin, videoDevice, videoDevice, audioPin);
                BlankAudioCalibration calibration = BlankScreenDetection.LearnAudio(actualAudio.TakeLast(5).ToArray(), source)
                    ?? throw new InvalidOperationException("Hardware background could not be calibrated.");
                BlankScreenProfile[] matched;
                BlankFrameFeatures? liveFrame;
                long liveFrameTicks;
                lock (sync)
                {
                    matched = hardwareProfiles.Where(p => matches.GetValueOrDefault(p.Id) >= 5).ToArray();
                    liveFrame = previousFrame;
                    liveFrameTicks = lastFrameTicks;
                }
                AudioMeasurement? liveAudio = recording.LatestAudioMeasurement;
                Console.WriteLine($"DSHOW saved profiles: {hardwareProfiles.Count}, profiles matching current live screen: {matched.Length}");
                Check(matched.Length > 0);
                foreach (BlankScreenProfile profile in matched)
                {
                    profile.AudioCalibration = calibration;
                    Check(BlankScreenDetection.AudioMatches(profile.AudioCalibration, source, liveAudio));
                    Equal(BlankClassification.BlankCandidate, BlankScreenDetection.Assess(liveFrame!, [profile], null).Classification);
                    Check(BlankScreenDetection.BlockReason(true, false, profile, source, BlankClassification.BlankCandidate,
                        liveFrameTicks, liveAudio, TimeSpan.FromSeconds(3), true) is null);
                }
                BlankFrameAssessment combined = BlankScreenDetection.Assess(liveFrame!, hardwareProfiles, null);
                Equal(BlankClassification.BlankCandidate, combined.Classification);
                BlankScreenProfile combinedProfile = hardwareProfiles.Single(p => p.Id == combined.ProfileId);
                Check(BlankScreenDetection.BlockReason(true, false, combinedProfile, source, combined.Classification,
                    liveFrameTicks, liveAudio, TimeSpan.FromSeconds(3), true) is null);
                var timer = new BlankScreenTimer();
                long timestamp = Stopwatch.GetTimestamp();
                timer.Update(combined, true, true, 0, timestamp);
                timer.Update(combined, true, true, 0, timestamp + Stopwatch.Frequency);
                Check(timer.GetElapsed(timestamp + Stopwatch.Frequency) >= TimeSpan.FromSeconds(1));
                Console.WriteLine($"DSHOW live profile RGB: {string.Join("; ", matched.Select(p => $"{p.Red:0}/{p.Green:0}/{p.Blue:0}"))}");
            }
            await recording.StopSessionAsync();
            RecordingQualityResult quality = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, output, true, CancellationToken.None);
            Check(quality.HasVideo && quality.HasAudio);
        }
        finally
        {
            if (recording.IsRecording || recording.IsPaused)
                await recording.CancelSessionAsync();
        }
    }

    private static async Task<RecordingQualityResult> Analyze(string name, string audio)
    {
        string path = await Fixture(name, audio);
        return await new RecordingQualityService().AnalyzeAsync(_ffmpeg, path, true, CancellationToken.None);
    }

    private static async Task<string> Fixture(string name, string? audio, int audioDuration = 7)
    {
        if (Fixtures.TryGetValue(name, out string? path)) return path;
        path = Path.Combine(_folder, name + ".mp4");
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=gray:s=160x120:r=10:d=7" };
        if (audio is not null)
        {
            args.AddRange(["-f", "lavfi", "-i", $"aevalsrc={audio}:s=48000:d={audioDuration}", "-c:a", "aac", "-b:a", "128k", "-ac", "2"]);
        }
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-threads", "1", "-t", "7", "-y", path]);
        await RunFfmpeg(args.ToArray());
        Fixtures[name] = path;
        return path;
    }

    private static async Task<string> RunFfmpeg(params string[] args)
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stdout;
        string error = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException(error);
        return error;
    }

    private static void TestParserPerformance()
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 100_000; i++) TestParser();
        watch.Stop();
        Console.WriteLine($"PERF 100000 four-channel statistic blocks: {watch.Elapsed.TotalMilliseconds:0} ms");
    }

    private static async Task TestPreviewPipe()
    {
        using var stream = new MemoryStream();
        byte[] frame = new byte[1024];
        frame[0] = 0xff; frame[1] = 0xd8;
        frame[^2] = 0xff; frame[^1] = 0xd9;
        for (int i = 0; i < 5000; i++)
        {
            frame[2] = (byte)(i % 200);
            stream.Write(frame);
        }
        stream.Position = 0;
        var channel = Channel.CreateBounded<EncodedPreviewFrame>(new BoundedChannelOptions(1)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        var watch = Stopwatch.StartNew();
        await JpegPreviewPipe.ReadAsync(stream, channel.Writer, () => throw new InvalidOperationException("Unexpected invalid frame."), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        watch.Stop();
        Check(channel.Reader.TryRead(out EncodedPreviewFrame? last) && last.Bytes[2] == 199);
        Check(!channel.Reader.TryRead(out _));
        Console.WriteLine($"PERF bounded preview pipe: 5000 frames, {stream.Length} bytes, {watch.Elapsed.TotalMilliseconds:0}ms");
    }

    private static async Task TestOversizedPreview()
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0xff); stream.WriteByte(0xd8);
        stream.Write(new byte[4 * 1024 * 1024]);
        stream.Write([0xff, 0xd8, 1, 0xff, 0xd9]);
        stream.Position = 0;
        int invalid = 0;
        var channel = Channel.CreateBounded<EncodedPreviewFrame>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        await JpegPreviewPipe.ReadAsync(stream, channel.Writer, () => invalid++, CancellationToken.None);
        Check(invalid == 1 && channel.Reader.TryRead(out EncodedPreviewFrame? valid) && valid.Bytes.Length == 5);
    }

    private static async Task TestFfmpegPipeStress()
    {
        var watch = Stopwatch.StartNew();
        string stderr = await RunFfmpeg("-hide_banner", "-nostats", "-v", "info", "-f", "lavfi",
            "-i", "aevalsrc=0.1|0.1:s=48000:d=600",
            "-af", "asetnsamples=n=48000:p=0,astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print",
            "-f", "null", "-");
        var parser = new AudioStatisticsParser();
        int count = 0;
        foreach (string line in stderr.Split('\n'))
        {
            if (parser.Parse(line) is not null) count++;
        }
        watch.Stop();
        Console.WriteLine($"PERF FFmpeg statistics: {count} windows, {stderr.Length} characters, {watch.Elapsed.TotalSeconds:0.00}s");
        Equal(600, count);
    }

    private static async Task TestQualityJobClose()
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-v", "error", "-re", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-t", "60", "-f", "null", "-" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
        using (var job = new QualityProcessJob())
        {
            job.Attach(process);
        }
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(process.HasExited);
    }

    private static async Task TestActiveQcCancellation()
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-v", "error", "-re", "-f", "lavfi", "-i", "testsrc2=s=160x120:r=10",
                     "-t", "60", "-progress", "pipe:1", "-f", "null", "-" })
            info.ArgumentList.Add(argument);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();
        bool cancelled = false;
        try { await RecordingQualityService.RunDecodeAsync(info, _ => { }, cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        watch.Stop();
        Check(cancelled && watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    private static async Task TestDualPipeStress()
    {
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        string[] args =
        [
            "-hide_banner", "-nostats", "-v", "info", "-filter_threads", "1",
            "-f", "lavfi", "-i", "testsrc2=s=160x120:r=10:d=20",
            "-f", "lavfi", "-i", "aevalsrc=0.1|0.1:s=48000:d=20",
            "-map", "0:v:0", "-map", "1:a:0", "-c:v", "libx264", "-preset", "ultrafast", "-threads:v", "1",
            "-c:a", "aac", "-af",
            "asetnsamples=n=48000:p=0,astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print",
            "-f", "null", "-",
            "-map", "0:v:0", "-an", "-vf", "fps=2,scale=160:120,format=yuvj420p",
            "-c:v", "mjpeg", "-threads:v", "1", "-f", "image2pipe", "pipe:1"
        ];
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
        var watch = Stopwatch.StartNew();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        byte[] buffer = new byte[8192];
        long bytes = 0;
        int frames = 0, previous = -1;
        int count;
        while ((count = await process.StandardOutput.BaseStream.ReadAsync(buffer)) > 0)
        {
            bytes += count;
            for (int i = 0; i < count; i++)
            {
                if (previous == 0xff && buffer[i] == 0xd8) frames++;
                previous = buffer[i];
            }
        }
        await process.WaitForExitAsync();
        string stderr = await errors;
        if (process.ExitCode != 0) throw new InvalidOperationException(stderr);
        var parser = new AudioStatisticsParser();
        int samples = 0;
        foreach (string line in stderr.Split('\n')) if (parser.Parse(line) is not null) samples++;
        watch.Stop();
        Console.WriteLine($"PERF dual pipes: {frames} JPEGs, {bytes} bytes, {samples} audio windows, {watch.Elapsed.TotalSeconds:0.00}s");
        Equal(40, frames);
        Equal(20, samples);
    }

    private static async Task TestRecordingPipeline()
    {
        string output = Path.Combine(_folder, "recording-pipeline.mp4");
        var info = new ProcessStartInfo(_ffmpeg) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        string[] args =
        [
            "-hide_banner", "-nostats", "-v", "info", "-filter_threads", "1",
            "-f", "lavfi", "-i", "testsrc2=s=720x480:r=30000/1001:d=3",
            "-f", "lavfi", "-i", "aevalsrc=0.1*sin(2*PI*440*t)|0.1*sin(2*PI*660*t):s=48000:d=3",
            "-map", "0:v:0", "-map", "1:a:0", "-vf", "yadif=0:-1:0,scale=640:480:flags=lanczos,setsar=1",
            "-c:v", "libx264", "-preset", "ultrafast", "-b:v", "1100k", "-maxrate", "1250k",
            "-bufsize", "2500k", "-pix_fmt", "yuv420p", "-threads:v", "1",
            "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
            "-af", "aresample=48000,aformat=channel_layouts=stereo,asetnsamples=n=48000:p=0,astats=metadata=1:reset=1:measure_perchannel=Peak_level+RMS_level:measure_overall=none,ametadata=mode=print",
            "-movflags", "+faststart", "-y", output,
            "-map", "0:v:0", "-an", "-vf", "fps=2,scale=320:240:flags=fast_bilinear,format=yuvj420p",
            "-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-q:v", "10", "-threads:v", "1", "-f", "image2pipe", "pipe:1"
        ];
        foreach (string arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("FFmpeg did not start.");
        Task drain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        Task<string> errors = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(process.WaitForExitAsync(), drain);
        string stderr = await errors;
        if (process.ExitCode != 0) throw new InvalidOperationException(stderr);
        RecordingQualityResult quality = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, output, true, CancellationToken.None);
        Equal(QualityState.Passed, quality.State);
        string ffprobe = Path.Combine(Path.GetDirectoryName(_ffmpeg)!, "ffprobe.exe");
        var probeInfo = new ProcessStartInfo(ffprobe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height", "-of", "json", output })
            probeInfo.ArgumentList.Add(arg);
        using var probe = Process.Start(probeInfo) ?? throw new InvalidOperationException("ffprobe did not start.");
        Task<string> outputTask = probe.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = probe.StandardError.ReadToEndAsync();
        await probe.WaitForExitAsync();
        string json = await outputTask;
        string error = await errorTask;
        if (probe.ExitCode != 0) throw new InvalidOperationException(error);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement video = document.RootElement.GetProperty("streams")[0];
        Equal("h264", video.GetProperty("codec_name").GetString()!);
        Equal(640, video.GetProperty("width").GetInt32());
        Equal(480, video.GetProperty("height").GetInt32());
    }

    private static async Task TestTruncatedRecording()
    {
        string original = Path.Combine(_folder, "recording-pipeline.mp4");
        string damaged = Path.Combine(_folder, "truncated.mp4");
        byte[] bytes = await File.ReadAllBytesAsync(original);
        await File.WriteAllBytesAsync(damaged, bytes[..(bytes.Length / 2)]);
        bool rejected = false;
        try
        {
            RecordingQualityResult result = await new RecordingQualityService().AnalyzeAsync(_ffmpeg, damaged, true, CancellationToken.None);
            rejected = result.State is QualityState.Failed or QualityState.Unavailable;
        }
        catch (InvalidDataException)
        {
            rejected = true;
        }
        Check(rejected);
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed.");
    }

    private static void Equal<T>(T expected, T actual) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
