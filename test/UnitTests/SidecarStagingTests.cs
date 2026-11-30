using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.DistributedTranscoding.Configuration;
using Jellyfin.Plugin.DistributedTranscoding.Contracts;
using Jellyfin.Plugin.DistributedTranscoding.Transcoding;
using Jellyfin.Plugin.DistributedTranscoding.Worker;
using Xunit;

namespace Jellyfin.Plugin.DistributedTranscoding.UnitTests;

public class SidecarStagingTests : IDisposable
{
    private readonly string _tempRoot;

    public SidecarStagingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "jellycode-sidecar-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------------------
    // Sidecar extraction & FFmpeg filter parsing
    // ------------------------------------------------------------------

    [Fact]
    public void FindSidecarReferences_JellyfinSubtitlesAndFontsdir()
    {
        const string args =
            "-i file:\"/mnt/media/Anime/ep1.mkv\" "
            + "-filter_complex \"alphasrc=s=1920x1080:r=23.976025:start='0',format=bgra,"
            + "subtitles=f='/config/data/subtitles/75/7551269b-6d53-6889-c6e9-e46f4391f66f/16.ass':alpha=1:sub2video=1:"
            + "fontsdir='/config/data/attachments/75/7551269b-6d53-6889-c6e9-e46f4391f66f',"
            + "hwupload=derive_device=qsv:extra_hw_frames=64[sub];[0:0]format=nv12,hwupload[main];[main][sub]overlay_qsv[out]\" "
            + "-c:v h264_vaapi -f hls \"/config/transcodes/out.m3u8\"";

        var plan = SidecarPathRewriter.Prepare(
            args,
            new[] { "/config", "/cache" },
            new[] { "/config/transcodes" },
            checkFileSystem: false);

        Assert.Equal(2, plan.Mappings.Count);
        Assert.False(plan.Mappings[0].IsDirectory);
        Assert.Equal("0/16.ass", plan.Mappings[0].AuxRelPath);
        Assert.Equal(AuxEscapeMode.AuxEscapeFilterSingleQuoted, plan.Mappings[0].EscapeMode);

        Assert.True(plan.Mappings[1].IsDirectory);
        Assert.Equal("1", plan.Mappings[1].AuxRelPath);
        Assert.Equal(AuxEscapeMode.AuxEscapeFilterSingleQuoted, plan.Mappings[1].EscapeMode);

        // Media input and transcode output remain untouched by sidecar rewriter.
        Assert.Contains("-i file:\"/mnt/media/Anime/ep1.mkv\"", plan.RewrittenArguments);
        Assert.Contains("\"/config/transcodes/out.m3u8\"", plan.RewrittenArguments);

        // Worker-side rewrite resolves placeholders into <localDir>/aux/...
        var assign = new AssignJob
        {
            JobId = "job42",
            Arguments = plan.RewrittenArguments,
            OutputDir = "/config/transcodes",
        };
        assign.AuxPaths.AddRange(plan.Mappings);

        var workerArgs = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/worker/job42");
        Assert.Contains("subtitles=f='/tmp/worker/job42/aux/0/16.ass':alpha=1:sub2video=1:fontsdir='/tmp/worker/job42/aux/1'", workerArgs);
        Assert.Contains("\"/tmp/worker/job42/out.m3u8\"", workerArgs);
        Assert.Contains("-i file:\"/mnt/media/Anime/ep1.mkv\"", workerArgs);
        Assert.DoesNotContain("/config/data/subtitles", workerArgs);
        Assert.DoesNotContain("/config/data/attachments", workerArgs);
    }

    [Theory]
    [InlineData("-vf \"subtitles='/config/data/subtitles/16.ass'\"", "subtitles='/tmp/w/aux/0/16.ass'")]
    [InlineData("-vf \"subtitles=filename='/config/data/subtitles/16.ass':alpha=1\"", "subtitles=filename='/tmp/w/aux/0/16.ass':alpha=1")]
    [InlineData("-vf \"subtitles=alpha=1:f='/config/data/subtitles/16.ass'\"", "subtitles=alpha=1:f='/tmp/w/aux/0/16.ass'")]
    [InlineData("-vf \"ass='/config/data/subtitles/16.ass'\"", "ass='/tmp/w/aux/0/16.ass'")]
    [InlineData("-vf \"ass=f='/config/data/subtitles/16.ass':fontsdir='/config/data/attachments/abc'\"", "ass=f='/tmp/w/aux/0/16.ass':fontsdir='/tmp/w/aux/1'")]
    [InlineData("-filter:v \"[0:v]subtitles@s1=f='/config/data/subtitles/16.ass'[vout]\"", "[0:v]subtitles@s1=f='/tmp/w/aux/0/16.ass'[vout]")]
    [InlineData("-lavfi \"drawtext=fontfile='/config/fonts/NotoSans.ttf':text='hi'\"", "drawtext=fontfile='/tmp/w/aux/0/NotoSans.ttf':text='hi'")]
    [InlineData("-vf \"subtitles=f='/config/sub.ass':force_style='FontName=Arial:FontSize=24':fontsdir='/config/fonts'\"", "subtitles=f='/tmp/w/aux/0/sub.ass':force_style='FontName=Arial:FontSize=24':fontsdir='/tmp/w/aux/1'")]
    public void FilterVariants_RewrittenCorrectly(string inputArgs, string expectedFragment)
    {
        var plan = SidecarPathRewriter.Prepare(inputArgs, new[] { "/config" }, checkFileSystem: false);
        var assign = new AssignJob { Arguments = plan.RewrittenArguments };
        assign.AuxPaths.AddRange(plan.Mappings);

        var rewritten = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/w");
        Assert.Contains(expectedFragment, rewritten);
    }

    [Fact]
    public void UnquotedFilterPaths_WithEscapedColonAndSpace_ParsedAndRewritten()
    {
        const string args =
            "-filter_complex \"subtitles=f=/config/sub\\:dir/my\\ file.ass:alpha=1:fontsdir=/config/fonts\\:1,format=nv12\"";

        var matches = SidecarPathRewriter.FindSidecarReferences(args);
        Assert.Equal(2, matches.Count);
        Assert.Equal("/config/sub:dir/my file.ass", matches[0].ServerPath);
        Assert.Equal(AuxEscapeMode.AuxEscapeFilterUnquoted, matches[0].EscapeMode);
        Assert.Equal("/config/fonts:1", matches[1].ServerPath);
        Assert.True(matches[1].IsDirectory);

        var plan = SidecarPathRewriter.Prepare(args, new[] { "/config" }, checkFileSystem: false);
        var assign = new AssignJob { Arguments = plan.RewrittenArguments };
        assign.AuxPaths.AddRange(plan.Mappings);

        var rewritten = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/w:1");
        Assert.Contains("subtitles=f=/tmp/w\\:1/aux/0/my\\ file.ass:alpha=1:fontsdir=/tmp/w\\:1/aux/1,format=nv12", rewritten);
    }

    [Fact]
    public void FilterEscaping_DoubleEscapedQuotesColonsDoubleQuotes_RoundTrip()
    {
        // Mirrors Jellyfin's MediaEncoder.EscapeSubtitleFilterPath output for:
        //   /config/data/subtitles/O'Reilly: "Vol 1" [HD]/16.ass
        const string rawPath = "/config/data/subtitles/O'Reilly: \"Vol 1\" [HD]/16.ass";
        var escaped = PathMapper.EscapeFilterSingleQuoted(rawPath);
        var args = $"-filter_complex \"subtitles=f='{escaped}':alpha=1:fontsdir='/config/data/attachments/O'\\\\\\''Reilly\\: fonts'\"";

        var matches = SidecarPathRewriter.FindSidecarReferences(args);
        Assert.Equal(2, matches.Count);
        Assert.Equal(rawPath, matches[0].ServerPath);
        Assert.Equal("/config/data/attachments/O'Reilly: fonts", matches[1].ServerPath);

        var plan = SidecarPathRewriter.Prepare(args, new[] { "/config" }, checkFileSystem: false);
        var assign = new AssignJob { Arguments = plan.RewrittenArguments };
        assign.AuxPaths.AddRange(plan.Mappings);

        // Even if the worker scratch path itself contains a colon and apostrophe, escaping is preserved.
        var workerArgs = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/worker:1/bob's");
        Assert.Contains("subtitles=f='/tmp/worker\\:1/bob'\\\\\\''s/aux/0/16.ass':alpha=1:fontsdir='/tmp/worker\\:1/bob'\\\\\\''s/aux/1'", workerArgs);
    }

    [Fact]
    public void FilterEscaping_SingleLevelEscapedQuote_ParsedCorrectly()
    {
        const string args = "-vf \"subtitles=f='/config/sub/O'\\''Brien/16.ass':alpha=1\"";

        var matches = SidecarPathRewriter.FindSidecarReferences(args);
        Assert.Single(matches);
        Assert.Equal("/config/sub/O'Brien/16.ass", matches[0].ServerPath);
    }

    [Fact]
    public void RootFiltering_RespectsBoundaryAndExclusions()
    {
        const string args =
            "-i file:\"/config/media/movie.mkv\" "
            + "-i \"/config2/not-config.srt\" "
            + "-filter_complex \"subtitles=f='/mnt/media/Show/ep1.ass':fontsdir='/config/data/attachments/abc'\" "
            + "-f hls \"/config/transcodes/out.m3u8\"";

        var plan = SidecarPathRewriter.Prepare(
            args,
            new[] { "/config" },
            new[] { "/config/transcodes", "/config/media/movie.mkv" },
            checkFileSystem: false);

        // Only fontsdir under /config is staged:
        // - /config/media/movie.mkv is excluded (main media file)
        // - /config2/not-config.srt is NOT under /config (boundary check)
        // - /mnt/media/Show/ep1.ass is on shared media, not under /config
        Assert.Single(plan.Mappings);
        Assert.True(plan.Mappings[0].IsDirectory);
        Assert.Contains("-i file:\"/config/media/movie.mkv\"", plan.RewrittenArguments);
        Assert.Contains("-i \"/config2/not-config.srt\"", plan.RewrittenArguments);
        Assert.Contains("subtitles=f='/mnt/media/Show/ep1.ass'", plan.RewrittenArguments);
    }

    [Fact]
    public void DuplicateReferences_DeduplicatedToSingleSlotAndStreamedOnce()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        var fontsDir = Path.Combine(configDir, "attachments");
        Directory.CreateDirectory(fontsDir);
        File.WriteAllText(Path.Combine(fontsDir, "A.ttf"), "font-a");

        var subPath = Path.Combine(configDir, "sub.ass");
        File.WriteAllText(subPath, "[Script Info]");

        var args = $"-filter_complex \"subtitles=f='{subPath}':fontsdir='{fontsDir}',subtitles=f='{subPath}':fontsdir='{fontsDir}'\"";
        var plan = SidecarPathRewriter.Prepare(args, new[] { configDir });

        Assert.Equal(2, plan.Mappings.Count);
        Assert.Equal(2, plan.Files.Count); // sub.ass + A.ttf, NOT duplicated

        var assign = new AssignJob { Arguments = plan.RewrittenArguments };
        assign.AuxPaths.AddRange(plan.Mappings);

        var rewritten = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/w");
        Assert.Equal(
            "-filter_complex \"subtitles=f='/tmp/w/aux/0/sub.ass':fontsdir='/tmp/w/aux/1',subtitles=f='/tmp/w/aux/0/sub.ass':fontsdir='/tmp/w/aux/1'\"",
            rewritten);
    }

    [Fact]
    public void CliInput_ConcatAndVobSubPair_StagedTogether()
    {
        var cacheDir = Path.Combine(_tempRoot, "cache");
        var concatDir = Path.Combine(cacheDir, "concat");
        var subDir = Path.Combine(cacheDir, "subs");
        Directory.CreateDirectory(concatDir);
        Directory.CreateDirectory(subDir);

        var concatFile = Path.Combine(concatDir, "disc1.concat");
        File.WriteAllText(concatFile, "file '/mnt/media/BDMV/00001.m2ts'\n");

        var idxFile = Path.Combine(subDir, "track.idx");
        var subFile = Path.Combine(subDir, "track.sub");
        File.WriteAllText(idxFile, "VobSub index");
        File.WriteAllBytes(subFile, new byte[] { 1, 2, 3, 4 });

        var args = $"-f concat -safe 0 -i \"{concatFile}\" -i file:\"{idxFile}\" -f hls \"/tmp/out/index.m3u8\"";
        var plan = SidecarPathRewriter.Prepare(args, new[] { cacheDir });

        Assert.Equal(2, plan.Mappings.Count);
        Assert.Equal(3, plan.Files.Count); // disc1.concat + track.idx + sibling track.sub
        Assert.Contains(plan.Files, f => f.AuxRelPath == "0/disc1.concat");
        Assert.Contains(plan.Files, f => f.AuxRelPath == "1/track.idx");
        Assert.Contains(plan.Files, f => f.AuxRelPath == "1/track.sub");

        var assign = new AssignJob { Arguments = plan.RewrittenArguments, OutputDir = "/tmp/out" };
        assign.AuxPaths.AddRange(plan.Mappings);

        var workerArgs = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/worker/job1");
        Assert.Equal(
            "-f concat -safe 0 -i \"/tmp/worker/job1/aux/0/disc1.concat\" -i file:\"/tmp/worker/job1/aux/1/track.idx\" -f hls \"/tmp/worker/job1/index.m3u8\"",
            workerArgs);
    }

    [Fact]
    public void EmptyOrMissingFontsDir_CreatesDirectoryOnWorkerWithoutStreamingFiles()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        var subFile = Path.Combine(configDir, "16.ass");
        File.WriteAllText(subFile, "ass");
        var nonexistentFontsDir = Path.Combine(configDir, "attachments", "empty-id");

        var args = $"-filter_complex \"subtitles=f='{subFile}':fontsdir='{nonexistentFontsDir}'\"";
        var plan = SidecarPathRewriter.Prepare(args, new[] { configDir });

        Assert.Equal(2, plan.Mappings.Count);
        Assert.Single(plan.Files); // only 16.ass
        Assert.Empty(plan.MissingFiles);

        var workerAux = Path.Combine(_tempRoot, "worker-job", "aux");
        using var staging = new AuxFileStaging(workerAux);
        staging.PrepareDirectories(plan.Mappings);

        Assert.True(Directory.Exists(Path.Combine(workerAux, "1")));
    }

    [Fact]
    public void MissingServerFile_ReportedAndLeftUnrewritten()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        var missingSub = Path.Combine(configDir, "missing.ass");

        var args = $"-vf \"subtitles=f='{missingSub}'\"";
        var plan = SidecarPathRewriter.Prepare(args, new[] { configDir });

        Assert.Empty(plan.Mappings);
        Assert.Empty(plan.Files);
        Assert.Single(plan.MissingFiles);
        Assert.Equal(args, plan.RewrittenArguments);
    }

    // ------------------------------------------------------------------
    // Chunked gRPC streaming & worker reassembly (> 4 MiB total)
    // ------------------------------------------------------------------

    [Fact]
    public async Task ChunkedStreaming_LargeFontDirectoryOver4MiB_StaysUnderFrameLimitAndReassemblesExactBytes()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        var subDir = Path.Combine(configDir, "data", "subtitles", "75");
        var fontDir = Path.Combine(configDir, "data", "attachments", "75");
        var nestedFontDir = Path.Combine(fontDir, "nested");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(nestedFontDir);

        // Create subtitle + 5.5 MiB of font payloads (exceeding gRPC's 4 MiB single-frame limit) + an empty file.
        var subBytes = RandomNumberGenerator.GetBytes(12_345);
        var bigFontBytes = RandomNumberGenerator.GetBytes(4_500_000); // > 4 MiB single file
        var secondFontBytes = RandomNumberGenerator.GetBytes(1_050_000);
        var emptyFontBytes = Array.Empty<byte>();

        var subPath = Path.Combine(subDir, "16.ass");
        var bigFontPath = Path.Combine(fontDir, "NotoSansCJK.otf");
        var secondFontPath = Path.Combine(nestedFontDir, "Fancy.ttf");
        var emptyPath = Path.Combine(fontDir, "empty.bin");

        await File.WriteAllBytesAsync(subPath, subBytes);
        await File.WriteAllBytesAsync(bigFontPath, bigFontBytes);
        await File.WriteAllBytesAsync(secondFontPath, secondFontBytes);
        await File.WriteAllBytesAsync(emptyPath, emptyFontBytes);

        var args = $"-filter_complex \"subtitles=f='{subPath}':fontsdir='{fontDir}'\"";
        var plan = SidecarPathRewriter.Prepare(args, new[] { configDir });

        Assert.Equal(4, plan.Files.Count);

        var frames = new List<ServerFrame>();
        var totalSent = await SidecarPathRewriter.StreamFilesAsync(
            "job-big",
            plan.Files,
            f =>
            {
                frames.Add(f);
                return true;
            },
            CancellationToken.None,
            chunkSize: SidecarPathRewriter.DefaultChunkSize);

        Assert.Equal(subBytes.Length + bigFontBytes.Length + secondFontBytes.Length, totalSent);
        Assert.True(frames.Count > 80); // 5.5 MiB / 64 KiB > 80 frames

        // Every frame must be strictly <= DefaultChunkSize (64 KiB << 4 MiB gRPC limit).
        Assert.All(frames, frame =>
        {
            Assert.Equal(ServerFrame.MsgOneofCase.AuxFile, frame.MsgCase);
            Assert.Equal("job-big", frame.AuxFile.JobId);
            Assert.True(frame.AuxFile.Chunk.Length <= SidecarPathRewriter.DefaultChunkSize);
        });

        // Exactly one Eof frame per file.
        Assert.Equal(4, frames.Count(f => f.AuxFile.Eof));

        // Reassemble on the worker side and verify bit-for-bit equality.
        var workerJobDir = Path.Combine(_tempRoot, "worker", "job-big");
        var workerAuxDir = Path.Combine(workerJobDir, AuxFileStaging.AuxSubdirName);
        using (var staging = new AuxFileStaging(workerAuxDir))
        {
            staging.PrepareDirectories(plan.Mappings);
            foreach (var frame in frames)
            {
                staging.WriteChunk(frame.AuxFile.RelPath, frame.AuxFile.Chunk.Memory, frame.AuxFile.Eof);
            }
        }

        Assert.Equal(subBytes, await File.ReadAllBytesAsync(Path.Combine(workerAuxDir, "0", "16.ass")));
        Assert.Equal(bigFontBytes, await File.ReadAllBytesAsync(Path.Combine(workerAuxDir, "1", "NotoSansCJK.otf")));
        Assert.Equal(secondFontBytes, await File.ReadAllBytesAsync(Path.Combine(workerAuxDir, "1", "nested", "Fancy.ttf")));
        Assert.Equal(emptyFontBytes, await File.ReadAllBytesAsync(Path.Combine(workerAuxDir, "1", "empty.bin")));
    }

    [Fact]
    public async Task StreamFilesAsync_ClosedChannel_ThrowsIOException()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        var subPath = Path.Combine(configDir, "16.ass");
        await File.WriteAllBytesAsync(subPath, new byte[128]);

        var files = new[] { new StagedAuxFile(subPath, "0/16.ass") };

        await Assert.ThrowsAsync<IOException>(() =>
            SidecarPathRewriter.StreamFilesAsync("job1", files, _ => false, CancellationToken.None));
    }

    [Fact]
    public async Task StreamFilesAsync_Cancelled_ThrowsOperationCanceledException()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        var subPath = Path.Combine(configDir, "16.ass");
        await File.WriteAllBytesAsync(subPath, new byte[128]);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var files = new[] { new StagedAuxFile(subPath, "0/16.ass") };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SidecarPathRewriter.StreamFilesAsync("job1", files, _ => true, cts.Token));
    }

    // ------------------------------------------------------------------
    // Path traversal protection & PathMap / WorkerTypeArgs interactions
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("../escape.ass")]
    [InlineData("0/../../escape.ass")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    [InlineData("   ")]
    public void AuxFileStaging_RejectsUnsafeRelPaths(string unsafePath)
    {
        var auxRoot = Path.Combine(_tempRoot, "safe-aux");
        using var staging = new AuxFileStaging(auxRoot);

        Assert.Throws<InvalidOperationException>(() =>
            staging.WriteChunk(unsafePath, new byte[] { 1 }, eof: true));
    }

    [Fact]
    public void PathMapAndWorkerTypeArgs_AllWorkerTypes_RewriteCleanlyWithoutConflict()
    {
        var configDir = Path.Combine(_tempRoot, "config");
        var subPath = Path.Combine(configDir, "data", "subtitles", "16.ass");
        var fontDir = Path.Combine(configDir, "data", "attachments", "abc");
        Directory.CreateDirectory(Path.GetDirectoryName(subPath)!);
        Directory.CreateDirectory(fontDir);
        File.WriteAllText(subPath, "ass");

        var cases = new[]
        {
            ("intel", "h264_vaapi", new WorkerTypeOptions { Type = "intel", QualityMode = "global_quality", QualityValue = 22 }),
            ("nvidia", "h264_nvenc", new WorkerTypeOptions { Type = "nvidia", QualityMode = "cq", QualityValue = 24 }),
            ("cpu", "libx264", new WorkerTypeOptions { Type = "cpu", MaxBitrateKbps = 8000 }),
        };

        foreach (var (_, encoder, typeOpts) in cases)
        {
            var baseArgs =
                $"-i file:\"/mnt/media/Movie.mkv\" -c:v {encoder} "
                + $"-filter_complex \"subtitles=f='{subPath}':alpha=1:fontsdir='{fontDir}'\" "
                + $"-f hls \"{configDir}/transcodes/out.m3u8\"";

            var withTypeArgs = WorkerTypeArgs.Apply(baseArgs, typeOpts);
            var plan = SidecarPathRewriter.Prepare(withTypeArgs, new[] { configDir }, new[] { $"{configDir}/transcodes" });

            var assign = new AssignJob
            {
                JobId = "j1",
                Arguments = plan.RewrittenArguments,
                OutputDir = $"{configDir}/transcodes",
                PathMap = new PathMap { InputFrom = "/mnt/media", InputTo = "/worker-media" },
            };
            assign.AuxPaths.AddRange(plan.Mappings);

            var finalArgs = PathMapper.RewriteArguments(assign.Arguments, assign, "/tmp/worker/j1");

            Assert.Contains("-i file:\"/worker-media/Movie.mkv\"", finalArgs);
            Assert.Contains("-f hls \"/tmp/worker/j1/out.m3u8\"", finalArgs);
            Assert.Contains("subtitles=f='/tmp/worker/j1/aux/0/16.ass':alpha=1:fontsdir='/tmp/worker/j1/aux/1'", finalArgs);
            Assert.DoesNotContain(configDir, finalArgs);
        }
    }

    // ------------------------------------------------------------------
    // FfmpegJob staging lifecycle, execution, cancellation & cleanup
    // ------------------------------------------------------------------

    [Fact]
    public async Task FfmpegJob_StagesAuxFiles_RunsWithRewrittenPaths_AndCleansUp()
    {
        var configDir = Path.Combine(_tempRoot, "server-config");
        var subDir = Path.Combine(configDir, "data", "subtitles", "75");
        var fontDir = Path.Combine(configDir, "data", "attachments", "75");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(fontDir);

        var subPath = Path.Combine(subDir, "16.ass");
        var fontPath = Path.Combine(fontDir, "TestFont.ttf");
        await File.WriteAllTextAsync(subPath, "[Script Info]\nTitle: Test\n");
        await File.WriteAllTextAsync(fontPath, "TTF-PAYLOAD");

        var args = $"-filter_complex \"subtitles=f='{subPath}':alpha=1:fontsdir='{fontDir}'\" -f hls \"{configDir}/transcodes/out.m3u8\"";
        var plan = SidecarPathRewriter.Prepare(args, new[] { configDir }, new[] { $"{configDir}/transcodes" });

        // Fake ffmpeg script parses the rewritten paths from -filter_complex and verifies the staged
        // files exist with expected contents before exiting 0.
        var fakeFfmpeg = Path.Combine(_tempRoot, "check-aux-ffmpeg.sh");
        await File.WriteAllTextAsync(
            fakeFfmpeg,
            "#!/usr/bin/env bash\n"
            + "set -euo pipefail\n"
            + "filter=\"\"\n"
            + "while [ $# -gt 0 ]; do\n"
            + "  if [ \"$1\" = \"-filter_complex\" ]; then filter=\"$2\"; shift 2; continue; fi\n"
            + "  shift\n"
            + "done\n"
            + "sub=$(printf '%s' \"$filter\" | sed -n \"s/.*subtitles=f='\\([^']*\\)'.*/\\1/p\")\n"
            + "fonts=$(printf '%s' \"$filter\" | sed -n \"s/.*fontsdir='\\([^']*\\)'.*/\\1/p\")\n"
            + "[ -f \"$sub\" ] || { echo \"missing sub: $sub\" >&2; exit 254; }\n"
            + "[ -f \"$fonts/TestFont.ttf\" ] || { echo \"missing font in: $fonts\" >&2; exit 253; }\n"
            + "grep -q 'Title: Test' \"$sub\"\n"
            + "grep -q 'TTF-PAYLOAD' \"$fonts/TestFont.ttf\"\n"
            + "printf '#EXTM3U\\n' > out.m3u8\n");
        File.SetUnixFileMode(fakeFfmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var scratchRoot = Path.Combine(_tempRoot, "worker-scratch");
        var assign = new AssignJob
        {
            JobId = "staged-ok",
            Arguments = plan.RewrittenArguments,
            OutputDir = $"{configDir}/transcodes",
            Type = JobType.Hls,
            WaitForAuxFiles = true,
        };
        assign.AuxPaths.AddRange(plan.Mappings);
        assign.OutputGlobs.Add("*.m3u8");

        var outbound = Channel.CreateUnbounded<WorkerFrame>();
        var finishedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new WorkerMetrics();

        var job = new FfmpegJob(assign, fakeFfmpeg, scratchRoot, outbound.Writer, (_, code) => finishedTcs.TrySetResult(code), metrics);
        job.BeginStaging();

        // Stream chunks in tiny 8-byte pieces to exercise multi-chunk reassembly through FfmpegJob.
        await SidecarPathRewriter.StreamFilesAsync(
            assign.JobId,
            plan.Files,
            frame =>
            {
                job.WriteAuxFile(frame.AuxFile.RelPath, frame.AuxFile.Chunk.Memory, frame.AuxFile.Eof);
                return true;
            },
            CancellationToken.None,
            chunkSize: 8);

        job.CompleteAuxStaging(success: true, error: null);

        var exitCode = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exitCode);

        // Per-job scratch directory (including aux/) must be cleaned up once ffmpeg finishes.
        Assert.False(Directory.Exists(Path.Combine(scratchRoot, assign.JobId)));
    }

    [Fact]
    public async Task FfmpegJob_StopDuringStaging_CleansUpAndReportsExitMinusOne()
    {
        var scratchRoot = Path.Combine(_tempRoot, "worker-scratch-stop");
        var assign = new AssignJob { JobId = "staged-stop", WaitForAuxFiles = true };
        assign.AuxPaths.Add(new AuxPathMapping { Token = "__T__", AuxRelPath = "0/16.ass", IsDirectory = false });

        var outbound = Channel.CreateUnbounded<WorkerFrame>();
        var finishedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new WorkerMetrics();

        var job = new FfmpegJob(assign, "/bin/true", scratchRoot, outbound.Writer, (_, code) => finishedTcs.TrySetResult(code), metrics);
        job.BeginStaging();
        job.WriteAuxFile("0/16.ass", new byte[] { 1, 2, 3 }, eof: false);

        job.Stop();

        var exitCode = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-1, exitCode);
        Assert.False(Directory.Exists(Path.Combine(scratchRoot, assign.JobId)));

        var exitedFrame = await outbound.Reader.ReadAsync();
        Assert.Equal(WorkerFrame.MsgOneofCase.Exited, exitedFrame.MsgCase);
        Assert.Equal(-1, exitedFrame.Exited.ExitCode);
    }

    [Fact]
    public async Task FfmpegJob_CompleteAuxStagingAborted_CleansUpWithoutLaunching()
    {
        var scratchRoot = Path.Combine(_tempRoot, "worker-scratch-abort");
        var assign = new AssignJob { JobId = "staged-abort", WaitForAuxFiles = true };
        assign.AuxPaths.Add(new AuxPathMapping { Token = "__T__", AuxRelPath = "1", IsDirectory = true });

        var outbound = Channel.CreateUnbounded<WorkerFrame>();
        var finishedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new WorkerMetrics();

        var job = new FfmpegJob(assign, "/nonexistent/ffmpeg", scratchRoot, outbound.Writer, (_, code) => finishedTcs.TrySetResult(code), metrics);
        job.BeginStaging();
        job.CompleteAuxStaging(success: false, error: "server cancelled");

        var exitCode = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-1, exitCode);
        Assert.False(Directory.Exists(Path.Combine(scratchRoot, assign.JobId)));
    }

    [Fact]
    public async Task FfmpegJob_AbortStagingOnDisconnect_CleansUpAndFreesSlot()
    {
        var scratchRoot = Path.Combine(_tempRoot, "worker-scratch-disconnect");
        var assign = new AssignJob { JobId = "staged-disconnect", WaitForAuxFiles = true };

        var outbound = Channel.CreateUnbounded<WorkerFrame>();
        var finishedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new WorkerMetrics();

        var job = new FfmpegJob(assign, "/bin/true", scratchRoot, outbound.Writer, (_, code) => finishedTcs.TrySetResult(code), metrics);
        job.BeginStaging();
        job.WriteAuxFile("0/16.ass", new byte[] { 42 }, eof: false);

        job.AbortStaging("connection lost");

        var exitCode = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-1, exitCode);
        Assert.False(Directory.Exists(Path.Combine(scratchRoot, assign.JobId)));
    }

    [Fact]
    public async Task FfmpegJob_UnsafeAuxPath_FailsCleanlyOnComplete()
    {
        var scratchRoot = Path.Combine(_tempRoot, "worker-scratch-unsafe");
        var assign = new AssignJob { JobId = "staged-unsafe", WaitForAuxFiles = true };

        var outbound = Channel.CreateUnbounded<WorkerFrame>();
        var finishedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new WorkerMetrics();

        var job = new FfmpegJob(assign, "/bin/true", scratchRoot, outbound.Writer, (_, code) => finishedTcs.TrySetResult(code), metrics);
        job.BeginStaging();
        job.WriteAuxFile("../escape.ass", new byte[] { 1, 2 }, eof: true);
        job.CompleteAuxStaging(success: true, error: null);

        var exitCode = await finishedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(-1, exitCode);
        Assert.False(Directory.Exists(Path.Combine(scratchRoot, assign.JobId)));
    }
}
