using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Jellyfin.Plugin.DistributedTranscoding.Contracts;

namespace Jellyfin.Plugin.DistributedTranscoding.Transcoding;

/// <summary>
/// A single sidecar file or directory path reference located inside an ffmpeg argument string.
/// </summary>
public sealed record SidecarMatch(
    int StartIndex,
    int Length,
    string ServerPath,
    bool IsDirectory,
    AuxEscapeMode EscapeMode);

/// <summary>
/// Concrete file on the server filesystem that must be streamed to the worker under <c>aux/</c>.
/// </summary>
public sealed record StagedAuxFile(string SourcePath, string AuxRelPath);

/// <summary>
/// Output of <see cref="SidecarPathRewriter.Prepare"/>: rewritten ffmpeg arguments containing
/// worker-resolved placeholders, path mappings for <see cref="AssignJob.AuxPaths"/>, and the exact
/// list of files to stream over gRPC before ffmpeg starts.
/// </summary>
public sealed class SidecarStagingPlan
{
    public SidecarStagingPlan(
        string rewrittenArguments,
        IReadOnlyList<AuxPathMapping> mappings,
        IReadOnlyList<StagedAuxFile> files,
        IReadOnlyList<string> missingFiles)
    {
        RewrittenArguments = rewrittenArguments;
        Mappings = mappings;
        Files = files;
        MissingFiles = missingFiles;
    }

    public string RewrittenArguments { get; }

    public IReadOnlyList<AuxPathMapping> Mappings { get; }

    public IReadOnlyList<StagedAuxFile> Files { get; }

    public IReadOnlyList<string> MissingFiles { get; }

    public bool HasMappings => Mappings.Count > 0;

    public bool HasFilesToStream => Files.Count > 0;
}

/// <summary>
/// Scans ffmpeg command lines emitted by Jellyfin for server-local sidecar references (burned-in
/// subtitle files, extracted font attachment directories, fallback font files, DVD/BluRay concat
/// lists, and server-local external subtitle inputs), rewrites those references to per-job
/// placeholders, and streams the referenced files to the worker in gRPC-safe chunks.
/// </summary>
public static class SidecarPathRewriter
{
    /// <summary>
    /// 64 KiB payload chunks keep every gRPC frame far below the 4 MiB default message size limit,
    /// even when staging large font directories (5-50+ MB).
    /// </summary>
    public const int DefaultChunkSize = 64 * 1024;

    /// <summary>
    /// Builds a complete staging plan for <paramref name="arguments"/>: identifies referenced paths
    /// under <paramref name="serverLocalRoots"/> (excluding <paramref name="excludedPaths"/>),
    /// enumerates files on disk, replaces matched spans with placeholders, and returns the mappings
    /// and files to transfer.
    /// </summary>
    public static SidecarStagingPlan Prepare(
        string arguments,
        IReadOnlyList<string> serverLocalRoots,
        IReadOnlyList<string>? excludedPaths = null,
        bool checkFileSystem = true)
    {
        if (string.IsNullOrEmpty(arguments) || serverLocalRoots is null || serverLocalRoots.Count == 0)
        {
            return new SidecarStagingPlan(arguments ?? string.Empty, Array.Empty<AuxPathMapping>(), Array.Empty<StagedAuxFile>(), Array.Empty<string>());
        }

        var normalizedRoots = NormalizeRoots(serverLocalRoots);
        if (normalizedRoots.Count == 0)
        {
            return new SidecarStagingPlan(arguments, Array.Empty<AuxPathMapping>(), Array.Empty<StagedAuxFile>(), Array.Empty<string>());
        }

        var normalizedExclusions = excludedPaths is not null
            ? NormalizeRoots(excludedPaths)
            : (IReadOnlyList<string>)Array.Empty<string>();

        var rawMatches = FindSidecarReferences(arguments);
        if (rawMatches.Count == 0)
        {
            return new SidecarStagingPlan(arguments, Array.Empty<AuxPathMapping>(), Array.Empty<StagedAuxFile>(), Array.Empty<string>());
        }

        // Deduplicate by (normalizedPath, isDirectory) so shared references only transfer once.
        var slotByKey = new Dictionary<(string Path, bool IsDir), (int Slot, string AuxRelPath)>();
        var tokenBySlotAndMode = new Dictionary<(int Slot, AuxEscapeMode Mode), string>();
        var mappings = new List<AuxPathMapping>();
        var files = new List<StagedAuxFile>();
        var missingFiles = new List<string>();
        var missingSet = new HashSet<string>(StringComparer.Ordinal);
        var replacements = new List<(int StartIndex, int Length, string Token)>();
        int nextSlot = 0;

        foreach (var match in rawMatches)
        {
            if (string.IsNullOrWhiteSpace(match.ServerPath) || !Path.IsPathRooted(match.ServerPath))
            {
                continue;
            }

            var normalized = NormalizePath(match.ServerPath);
            if (!IsUnderAnyRoot(normalized, normalizedRoots) || IsUnderAnyRoot(normalized, normalizedExclusions))
            {
                continue;
            }

            var key = (normalized, match.IsDirectory);
            if (!slotByKey.TryGetValue(key, out var slotInfo))
            {
                if (checkFileSystem && !match.IsDirectory && !File.Exists(normalized))
                {
                    if (missingSet.Add(normalized))
                    {
                        missingFiles.Add(normalized);
                    }

                    continue;
                }

                var slot = nextSlot++;
                string auxRelPath;
                if (match.IsDirectory)
                {
                    auxRelPath = slot.ToString(CultureInfo.InvariantCulture);
                    if (checkFileSystem && Directory.Exists(normalized))
                    {
                        CollectDirectoryFiles(normalized, auxRelPath, files);
                    }
                }
                else
                {
                    var leaf = SanitizeFileName(Path.GetFileName(normalized));
                    auxRelPath = $"{slot.ToString(CultureInfo.InvariantCulture)}/{leaf}";
                    if (checkFileSystem)
                    {
                        files.Add(new StagedAuxFile(normalized, auxRelPath));

                        // VobSub subtitles use paired .idx + .sub files; ffmpeg opens the .sub
                        // alongside the .idx input automatically, so stage both together.
                        if (Path.GetExtension(normalized).Equals(".idx", StringComparison.OrdinalIgnoreCase))
                        {
                            var siblingSub = Path.ChangeExtension(normalized, ".sub");
                            if (File.Exists(siblingSub))
                            {
                                var siblingRel = Path.ChangeExtension(auxRelPath, ".sub");
                                files.Add(new StagedAuxFile(siblingSub, siblingRel));
                            }
                        }
                    }
                }

                slotInfo = (slot, auxRelPath);
                slotByKey[key] = slotInfo;
            }

            var tokenKey = (slotInfo.Slot, match.EscapeMode);
            if (!tokenBySlotAndMode.TryGetValue(tokenKey, out var token))
            {
                token = $"__DT_AUX_{slotInfo.Slot.ToString(CultureInfo.InvariantCulture)}_{(int)match.EscapeMode}__";
                tokenBySlotAndMode[tokenKey] = token;
                mappings.Add(new AuxPathMapping
                {
                    Token = token,
                    AuxRelPath = slotInfo.AuxRelPath,
                    IsDirectory = match.IsDirectory,
                    EscapeMode = match.EscapeMode,
                });
            }

            replacements.Add((match.StartIndex, match.Length, token));
        }

        if (replacements.Count == 0)
        {
            return new SidecarStagingPlan(arguments, mappings, files, missingFiles);
        }

        // Apply span replacements from right to left so earlier character offsets remain valid.
        var sb = new StringBuilder(arguments);
        foreach (var (start, length, token) in replacements.OrderByDescending(r => r.StartIndex))
        {
            sb.Remove(start, length);
            sb.Insert(start, token);
        }

        return new SidecarStagingPlan(sb.ToString(), mappings, files, missingFiles);
    }

    /// <summary>
    /// Streams all staged files in <paramref name="files"/> as chunked <see cref="AuxFileData"/>
    /// frames using <paramref name="sendFrame"/>. Returns total bytes sent.
    /// </summary>
    public static async Task<long> StreamFilesAsync(
        string jobId,
        IReadOnlyList<StagedAuxFile> files,
        Func<ServerFrame, bool> sendFrame,
        CancellationToken cancellationToken,
        int chunkSize = DefaultChunkSize)
    {
        if (files is null || files.Count == 0)
        {
            return 0;
        }

        var effectiveChunkSize = Math.Max(1, chunkSize);
        var currentBuf = new byte[effectiveChunkSize];
        var nextBuf = new byte[effectiveChunkSize];
        long totalBytes = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using var fs = new FileStream(
                file.SourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: effectiveChunkSize,
                useAsync: true);

            int currentLen = await fs.ReadAsync(currentBuf.AsMemory(0, effectiveChunkSize), cancellationToken).ConfigureAwait(false);
            if (currentLen == 0)
            {
                SendOrThrow(sendFrame, new ServerFrame
                {
                    AuxFile = new AuxFileData
                    {
                        JobId = jobId,
                        RelPath = file.AuxRelPath,
                        Chunk = ByteString.Empty,
                        Eof = true,
                    }
                });
                continue;
            }

            while (currentLen > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int nextLen = await fs.ReadAsync(nextBuf.AsMemory(0, effectiveChunkSize), cancellationToken).ConfigureAwait(false);
                bool isEof = nextLen == 0;
                totalBytes += currentLen;

                SendOrThrow(sendFrame, new ServerFrame
                {
                    AuxFile = new AuxFileData
                    {
                        JobId = jobId,
                        RelPath = file.AuxRelPath,
                        Chunk = ByteString.CopyFrom(currentBuf, 0, currentLen),
                        Eof = isEof,
                    }
                });

                (currentBuf, nextBuf) = (nextBuf, currentBuf);
                currentLen = nextLen;
            }
        }

        return totalBytes;
    }

    private static void SendOrThrow(Func<ServerFrame, bool> sendFrame, ServerFrame frame)
    {
        if (!sendFrame(frame))
        {
            throw new IOException("Worker outbound stream closed while staging auxiliary files.");
        }
    }

    /// <summary>
    /// Scans an ffmpeg command-line argument string for sidecar path references in filtergraphs
    /// (<c>subtitles</c>, <c>ass</c>, <c>fontsdir</c>, <c>fontfile</c>) and <c>-i</c> input flags.
    /// Does not filter by root directory or inspect the filesystem.
    /// </summary>
    public static IReadOnlyList<SidecarMatch> FindSidecarReferences(string arguments)
    {
        var matches = new List<SidecarMatch>();
        if (string.IsNullOrEmpty(arguments))
        {
            return matches;
        }

        var tokens = TokenizeCli(arguments);
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (IsFilterOption(tok.Unescaped) && i + 1 < tokens.Count)
            {
                var next = tokens[++i];
                if (next.IsSimpleDoubleQuoted)
                {
                    ScanFiltergraph(arguments, next.InnerStart, next.InnerEnd, inOuterDoubleQuotes: true, matches);
                }
                else
                {
                    ScanFiltergraph(arguments, next.Start, next.End, inOuterDoubleQuotes: false, matches);
                }
            }
            else if (string.Equals(tok.Unescaped, "-i", StringComparison.Ordinal) && i + 1 < tokens.Count)
            {
                var next = tokens[++i];
                TryExtractInputMatch(arguments, next, matches);
            }
        }

        return matches;
    }

    private static bool IsFilterOption(string flag) =>
        string.Equals(flag, "-filter_complex", StringComparison.Ordinal)
        || string.Equals(flag, "-lavfi", StringComparison.Ordinal)
        || string.Equals(flag, "-vf", StringComparison.Ordinal)
        || string.Equals(flag, "-filter:v", StringComparison.Ordinal)
        || flag.StartsWith("-filter:v:", StringComparison.Ordinal)
        || string.Equals(flag, "-filter", StringComparison.Ordinal);

    private static void TryExtractInputMatch(string arguments, CliToken token, List<SidecarMatch> matches)
    {
        // Forms emitted by Jellyfin:
        //   -i file:"/path/to/sub.idx"
        //   -i "/cache/concat/id.concat"
        //   -i file:/path/to/sub.idx
        //   -i /path/to/sub.idx
        int rawStart = token.Start;
        int rawEnd = token.End;
        int spanStart = rawStart;

        if (rawEnd - rawStart >= 5
            && string.Compare(arguments, rawStart, "file:", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
        {
            spanStart = rawStart + 5;
        }

        if (spanStart >= rawEnd)
        {
            return;
        }

        if (arguments[spanStart] == '"' && rawEnd - spanStart >= 2 && arguments[rawEnd - 1] == '"')
        {
            int contentStart = spanStart + 1;
            int contentLen = (rawEnd - 1) - contentStart;
            var unescaped = UnescapeCliDoubleQuoted(arguments, contentStart, contentStart + contentLen);
            if (unescaped.StartsWith('/'))
            {
                matches.Add(new SidecarMatch(contentStart, contentLen, unescaped, IsDirectory: false, AuxEscapeMode.AuxEscapeCliDoubleQuoted));
            }
        }
        else
        {
            int contentLen = rawEnd - spanStart;
            var raw = arguments.Substring(spanStart, contentLen);
            if (raw.StartsWith('/'))
            {
                matches.Add(new SidecarMatch(spanStart, contentLen, raw, IsDirectory: false, AuxEscapeMode.AuxEscapeCliUnquoted));
            }
        }
    }

    private static void ScanFiltergraph(string args, int start, int end, bool inOuterDoubleQuotes, List<SidecarMatch> matches)
    {
        int pos = start;
        while (pos < end)
        {
            // Skip delimiters and whitespace between filters/chains.
            while (pos < end && (char.IsWhiteSpace(args[pos]) || args[pos] == ',' || args[pos] == ';'))
            {
                pos++;
            }

            if (pos >= end)
            {
                break;
            }

            // Skip any leading [link_label] pads.
            while (pos < end && args[pos] == '[')
            {
                int close = args.IndexOf(']', pos + 1);
                if (close < 0 || close >= end)
                {
                    return;
                }

                pos = close + 1;
                while (pos < end && char.IsWhiteSpace(args[pos]))
                {
                    pos++;
                }
            }

            if (pos >= end)
            {
                break;
            }

            // Read filter name (e.g. subtitles, ass, drawtext, hwupload).
            int nameStart = pos;
            while (pos < end && (char.IsLetterOrDigit(args[pos]) || args[pos] == '_'))
            {
                pos++;
            }

            if (pos == nameStart)
            {
                // Unexpected character — skip forward to avoid infinite loop.
                pos++;
                continue;
            }

            var filterName = args.Substring(nameStart, pos - nameStart);

            // Optional filter instance name: filter@id
            if (pos < end && args[pos] == '@')
            {
                pos++;
                while (pos < end && args[pos] != '=' && args[pos] != ',' && args[pos] != ';' && args[pos] != '[' && !char.IsWhiteSpace(args[pos]))
                {
                    pos++;
                }
            }

            while (pos < end && char.IsWhiteSpace(args[pos]))
            {
                pos++;
            }

            if (pos >= end || args[pos] != '=')
            {
                // Filter without options (e.g. hwupload); skip trailing output labels if any.
                SkipTrailingPads(args, ref pos, end);
                continue;
            }

            // Advance past '=' and parse ':'-separated filter options.
            pos++;
            bool isSubtitleFilter =
                string.Equals(filterName, "subtitles", StringComparison.OrdinalIgnoreCase)
                || string.Equals(filterName, "ass", StringComparison.OrdinalIgnoreCase);
            bool isDrawtextFilter =
                string.Equals(filterName, "drawtext", StringComparison.OrdinalIgnoreCase);

            int optionIndex = 0;
            while (pos < end && args[pos] != ',' && args[pos] != ';' && args[pos] != '[')
            {
                string? key = null;
                int keyScan = pos;
                if (char.IsLetter(args[keyScan]) || args[keyScan] == '_')
                {
                    while (keyScan < end && (char.IsLetterOrDigit(args[keyScan]) || args[keyScan] == '_'))
                    {
                        keyScan++;
                    }

                    if (keyScan < end && args[keyScan] == '=')
                    {
                        key = args.Substring(pos, keyScan - pos);
                        pos = keyScan + 1;
                    }
                }

                int contentStart;
                int contentLen;
                string unescaped;
                AuxEscapeMode escapeMode;

                if (pos < end && args[pos] == '\'')
                {
                    (contentStart, contentLen, unescaped, pos) = ReadFilterSingleQuoted(args, pos, end, inOuterDoubleQuotes);
                    escapeMode = AuxEscapeMode.AuxEscapeFilterSingleQuoted;
                }
                else
                {
                    (contentStart, contentLen, unescaped, pos) = ReadFilterUnquoted(args, pos, end, inOuterDoubleQuotes);
                    escapeMode = AuxEscapeMode.AuxEscapeFilterUnquoted;
                }

                if (contentLen > 0)
                {
                    if (isSubtitleFilter)
                    {
                        if ((key is null && optionIndex == 0)
                            || string.Equals(key, "f", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(key, "filename", StringComparison.OrdinalIgnoreCase))
                        {
                            matches.Add(new SidecarMatch(contentStart, contentLen, unescaped, IsDirectory: false, escapeMode));
                        }
                        else if (string.Equals(key, "fontsdir", StringComparison.OrdinalIgnoreCase))
                        {
                            matches.Add(new SidecarMatch(contentStart, contentLen, unescaped, IsDirectory: true, escapeMode));
                        }
                    }
                    else if (isDrawtextFilter && string.Equals(key, "fontfile", StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(new SidecarMatch(contentStart, contentLen, unescaped, IsDirectory: false, escapeMode));
                    }
                    else if (string.Equals(key, "fontsdir", StringComparison.OrdinalIgnoreCase))
                    {
                        matches.Add(new SidecarMatch(contentStart, contentLen, unescaped, IsDirectory: true, escapeMode));
                    }
                }

                optionIndex++;

                if (pos < end && args[pos] == ':')
                {
                    pos++;
                }
                else
                {
                    break;
                }
            }

            SkipTrailingPads(args, ref pos, end);
        }
    }

    private static void SkipTrailingPads(string args, ref int pos, int end)
    {
        while (pos < end && args[pos] == '[')
        {
            int close = args.IndexOf(']', pos + 1);
            if (close < 0 || close >= end)
            {
                pos = end;
                return;
            }

            pos = close + 1;
        }
    }

    /// <summary>
    /// Reads an FFmpeg single-quoted option value starting at the opening quote.
    /// Handles Jellyfin's double-escaped single quote (<c>'\\\''</c>), single-level (<c>'\''</c>),
    /// escaped colons (<c>\:</c>), and CLI-escaped double quotes (<c>\"</c>).
    /// </summary>
    private static (int ContentStart, int ContentLength, string Unescaped, int NextPos) ReadFilterSingleQuoted(
        string args,
        int quoteStart,
        int end,
        bool inOuterDoubleQuotes)
    {
        int contentStart = quoteStart + 1;
        int p = contentStart;
        var sb = new StringBuilder();

        while (p < end)
        {
            char c = args[p];
            if (c == '\'')
            {
                // Jellyfin's EscapeSubtitleFilterPath emits '\\\'' for a literal single quote.
                if (p + 5 < end
                    && args[p + 1] == '\\'
                    && args[p + 2] == '\\'
                    && args[p + 3] == '\\'
                    && args[p + 4] == '\''
                    && args[p + 5] == '\'')
                {
                    sb.Append('\'');
                    p += 6;
                    continue;
                }

                // Single-level FFmpeg/shell quote splice: '\''.
                if (p + 3 < end
                    && args[p + 1] == '\\'
                    && args[p + 2] == '\''
                    && args[p + 3] == '\'')
                {
                    sb.Append('\'');
                    p += 4;
                    continue;
                }

                // Closing single quote.
                return (contentStart, p - contentStart, sb.ToString(), p + 1);
            }

            if (c == '\\' && p + 1 < end)
            {
                char next = args[p + 1];
                if (inOuterDoubleQuotes && next == '"')
                {
                    sb.Append('"');
                    p += 2;
                    continue;
                }

                if (next is ':' or '\\' or '\'' or ',' or ';' or '[' or ']')
                {
                    sb.Append(next);
                    p += 2;
                    continue;
                }
            }

            sb.Append(c);
            p++;
        }

        // Unterminated quote — return up to end defensively.
        return (contentStart, p - contentStart, sb.ToString(), p);
    }

    private static (int ContentStart, int ContentLength, string Unescaped, int NextPos) ReadFilterUnquoted(
        string args,
        int valStart,
        int end,
        bool inOuterDoubleQuotes)
    {
        int p = valStart;
        var sb = new StringBuilder();

        while (p < end)
        {
            char c = args[p];
            if (c == '\\' && p + 1 < end)
            {
                char next = args[p + 1];
                if (inOuterDoubleQuotes && next == '"')
                {
                    sb.Append('"');
                }
                else
                {
                    sb.Append(next);
                }

                p += 2;
                continue;
            }

            if (c is ':' or ',' or ';' or '[' or ']')
            {
                break;
            }

            sb.Append(c);
            p++;
        }

        return (valStart, p - valStart, sb.ToString(), p);
    }

    private sealed record CliToken(
        int Start,
        int End,
        int InnerStart,
        int InnerEnd,
        bool IsSimpleDoubleQuoted,
        string Unescaped);

    /// <summary>
    /// Tokenizes a ProcessStartInfo.Arguments string using .NET's double-quote / backslash rules
    /// while preserving exact character offsets into <paramref name="arguments"/>.
    /// </summary>
    private static List<CliToken> TokenizeCli(string arguments)
    {
        var tokens = new List<CliToken>();
        int len = arguments.Length;
        int i = 0;

        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(arguments[i]))
            {
                i++;
            }

            if (i >= len)
            {
                break;
            }

            int start = i;
            bool inQuotes = false;
            bool startedWithQuote = arguments[i] == '"';
            int quoteTransitions = 0;
            var sb = new StringBuilder();

            while (i < len)
            {
                char c = arguments[i];
                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    break;
                }

                if (c == '\\')
                {
                    int bsStart = i;
                    while (i < len && arguments[i] == '\\')
                    {
                        i++;
                    }

                    int bsCount = i - bsStart;
                    if (i < len && arguments[i] == '"')
                    {
                        sb.Append('\\', bsCount / 2);
                        if ((bsCount & 1) == 1)
                        {
                            sb.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = !inQuotes;
                            quoteTransitions++;
                            i++;
                        }
                    }
                    else
                    {
                        sb.Append('\\', bsCount);
                    }

                    continue;
                }

                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    quoteTransitions++;
                    i++;
                    continue;
                }

                sb.Append(c);
                i++;
            }

            int end = i;
            bool simpleDoubleQuoted = startedWithQuote && quoteTransitions == 2 && end - start >= 2 && arguments[end - 1] == '"';
            tokens.Add(new CliToken(
                start,
                end,
                simpleDoubleQuoted ? start + 1 : start,
                simpleDoubleQuoted ? end - 1 : end,
                simpleDoubleQuoted,
                sb.ToString()));
        }

        return tokens;
    }

    private static string UnescapeCliDoubleQuoted(string s, int start, int end)
    {
        var sb = new StringBuilder(end - start);
        int i = start;
        while (i < end)
        {
            if (s[i] == '\\')
            {
                int bsStart = i;
                while (i < end && s[i] == '\\')
                {
                    i++;
                }

                int bsCount = i - bsStart;
                if (i < end && s[i] == '"')
                {
                    sb.Append('\\', bsCount / 2);
                    if ((bsCount & 1) == 1)
                    {
                        sb.Append('"');
                        i++;
                    }
                }
                else
                {
                    sb.Append('\\', bsCount);
                }

                continue;
            }

            sb.Append(s[i]);
            i++;
        }

        return sb.ToString();
    }

    private static void CollectDirectoryFiles(string rootDir, string auxDirRelPath, List<StagedAuxFile> files)
    {
        var allFiles = Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal);

        foreach (var filePath in allFiles)
        {
            var rel = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
            if (string.IsNullOrEmpty(rel)
                || Path.IsPathRooted(rel)
                || rel == ".."
                || rel.StartsWith("../", StringComparison.Ordinal)
                || rel.Contains("/../", StringComparison.Ordinal))
            {
                continue;
            }

            files.Add(new StagedAuxFile(filePath, $"{auxDirRelPath}/{rel}"));
        }
    }

    private static string SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "file";
        }

        var sb = new StringBuilder(fileName.Length);
        foreach (char c in fileName)
        {
            if (c is '/' or '\\' or '\0')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        var sanitized = sb.ToString().Trim();
        return string.IsNullOrEmpty(sanitized) || sanitized is "." or ".." ? "file" : sanitized;
    }

    private static List<string> NormalizeRoots(IReadOnlyList<string> roots)
    {
        var result = new List<string>(roots.Count);
        foreach (var r in roots)
        {
            if (string.IsNullOrWhiteSpace(r))
            {
                continue;
            }

            var norm = NormalizePath(r);
            if (!result.Contains(norm, StringComparer.Ordinal))
            {
                result.Add(norm);
            }
        }

        return result;
    }

    private static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/');
        if (full.Length > 1 && full.EndsWith('/'))
        {
            full = full.TrimEnd('/');
        }

        return full;
    }

    private static bool IsUnderAnyRoot(string normalizedPath, IReadOnlyList<string> normalizedRoots)
    {
        foreach (var root in normalizedRoots)
        {
            if (root == "/")
            {
                return normalizedPath.StartsWith('/');
            }

            if (string.Equals(normalizedPath, root, StringComparison.Ordinal)
                || (normalizedPath.Length > root.Length
                    && normalizedPath.StartsWith(root, StringComparison.Ordinal)
                    && normalizedPath[root.Length] == '/'))
            {
                return true;
            }
        }

        return false;
    }
}
