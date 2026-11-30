using System;
using System.IO;
using System.Text;
using Jellyfin.Plugin.DistributedTranscoding.Contracts;

namespace Jellyfin.Plugin.DistributedTranscoding.Worker;

/// <summary>
/// Translates the server's canonical paths to pod-local paths inside the ffmpeg argument string.
///
/// Phase 0 keeps the INPUT mapping as identity (server and worker share the media path), always
/// rewrites the OUTPUT directory to a worker-local scratch dir, and resolves server-local auxiliary
/// sidecar placeholders (subtitles, font directories, concat files) to <c>&lt;localOutputDir&gt;/aux/...</c>
/// using the escaping rules appropriate for each argument context.
/// </summary>
public static class PathMapper
{
    public static string RewriteArguments(string arguments, AssignJob assign, string localOutputDir)
    {
        var rewritten = arguments;

        // Output: server output_dir -> local scratch dir.
        if (!string.IsNullOrEmpty(assign.OutputDir))
        {
            rewritten = rewritten.Replace(assign.OutputDir, localOutputDir, StringComparison.Ordinal);
        }

        // Input: identity in Phase 0; honor an explicit map if provided.
        var map = assign.PathMap;
        if (map is not null && !string.IsNullOrEmpty(map.InputFrom))
        {
            rewritten = rewritten.Replace(map.InputFrom, map.InputTo, StringComparison.Ordinal);
        }

        // Auxiliary sidecars: placeholders -> <localOutputDir>/aux/<rel_path>, preserving escaping.
        if (assign.AuxPaths.Count > 0)
        {
            var auxRoot = Path.Combine(localOutputDir, AuxFileStaging.AuxSubdirName);
            foreach (var mapping in assign.AuxPaths)
            {
                if (string.IsNullOrEmpty(mapping.Token) || string.IsNullOrEmpty(mapping.AuxRelPath))
                {
                    continue;
                }

                var localPath = AuxFileStaging.ResolveSafePath(auxRoot, mapping.AuxRelPath);
                var escaped = EscapePath(localPath, mapping.EscapeMode);
                rewritten = rewritten.Replace(mapping.Token, escaped, StringComparison.Ordinal);
            }
        }

        return rewritten;
    }

    /// <summary>
    /// Formats a worker-local filesystem path according to the ffmpeg syntax context it is being
    /// substituted into.
    /// </summary>
    public static string EscapePath(string path, AuxEscapeMode mode) => mode switch
    {
        AuxEscapeMode.AuxEscapeFilterSingleQuoted => EscapeFilterSingleQuoted(path),
        AuxEscapeMode.AuxEscapeFilterUnquoted => EscapeFilterUnquoted(path),
        AuxEscapeMode.AuxEscapeCliDoubleQuoted => EscapeCliDoubleQuoted(path),
        AuxEscapeMode.AuxEscapeCliUnquoted => EscapeCliUnquoted(path),
        _ => path,
    };

    /// <summary>
    /// Matches Jellyfin's <c>MediaEncoder.EscapeSubtitleFilterPath</c>: double-escapes for an
    /// ffmpeg single-quoted filter option inside a double-quoted CLI argument.
    /// </summary>
    public static string EscapeFilterSingleQuoted(string path) =>
        path
            .Replace('\\', '/')
            .Replace(":", "\\:", StringComparison.Ordinal)
            .Replace("'", @"'\\\''", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>
    /// Escapes a path for an unquoted ffmpeg filter option value inside a double-quoted CLI argument.
    /// </summary>
    public static string EscapeFilterUnquoted(string path)
    {
        var normalized = path.Replace('\\', '/');
        var sb = new StringBuilder(normalized.Length + 8);
        foreach (char c in normalized)
        {
            if (c is ':' or '\'' or '"' or ',' or ';' or '[' or ']' or ' ')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Escapes a path placed inside <c>"..."</c> in a <c>ProcessStartInfo.Arguments</c> string.
    /// </summary>
    public static string EscapeCliDoubleQuoted(string path)
    {
        var sb = new StringBuilder(path.Length + 4);
        int backslashes = 0;
        foreach (char c in path)
        {
            if (c == '\\')
            {
                backslashes++;
                sb.Append(c);
            }
            else if (c == '"')
            {
                // Double preceding backslashes so they don't escape our escape backslash, then escape '"'.
                sb.Append('\\', backslashes + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                backslashes = 0;
                sb.Append(c);
            }
        }

        // Trailing backslashes right before the closing '"' must also be doubled.
        if (backslashes > 0)
        {
            sb.Append('\\', backslashes);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats a path for an unquoted CLI argument position; wraps in double quotes if needed.
    /// </summary>
    public static string EscapeCliUnquoted(string path)
    {
        bool needsQuotes = false;
        foreach (char c in path)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        return needsQuotes ? "\"" + EscapeCliDoubleQuoted(path) + "\"" : path;
    }
}
