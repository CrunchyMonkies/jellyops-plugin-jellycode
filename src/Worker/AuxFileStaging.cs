using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.DistributedTranscoding.Contracts;

namespace Jellyfin.Plugin.DistributedTranscoding.Worker;

/// <summary>
/// Reassembles server-streamed <see cref="AuxFileData"/> chunks into a worker's per-job
/// <c>&lt;scratch&gt;/&lt;jobId&gt;/aux/</c> directory with path-traversal protection.
/// </summary>
public sealed class AuxFileStaging : IDisposable
{
    public const string AuxSubdirName = "aux";

    private readonly string _auxRoot;
    private readonly Dictionary<string, FileStream> _open = new(StringComparer.Ordinal);

    public AuxFileStaging(string auxRoot)
    {
        _auxRoot = Path.GetFullPath(auxRoot);
    }

    public string AuxRoot => _auxRoot;

    /// <summary>
    /// Ensures the aux root and every mapped directory (e.g. <c>fontsdir</c>) exist on disk, even
    /// when the server directory had zero files to stream.
    /// </summary>
    public void PrepareDirectories(IEnumerable<AuxPathMapping> mappings)
    {
        Directory.CreateDirectory(_auxRoot);

        foreach (var mapping in mappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.AuxRelPath))
            {
                continue;
            }

            var target = ResolveSafePath(_auxRoot, mapping.AuxRelPath);
            if (mapping.IsDirectory)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }
            }
        }
    }

    /// <summary>
    /// Appends a chunk for <paramref name="relPath"/> under <see cref="AuxRoot"/> and closes the
    /// file when <paramref name="eof"/> is true.
    /// </summary>
    public void WriteChunk(string relPath, ReadOnlyMemory<byte> chunk, bool eof)
    {
        var target = ResolveSafePath(_auxRoot, relPath);

        if (!_open.TryGetValue(relPath, out var stream))
        {
            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            stream = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            _open[relPath] = stream;
        }

        if (!chunk.IsEmpty)
        {
            stream.Write(chunk.Span);
        }

        if (eof)
        {
            stream.Flush();
            stream.Dispose();
            _open.Remove(relPath);
        }
    }

    /// <summary>
    /// Resolves <paramref name="relPath"/> inside <paramref name="auxRoot"/> and rejects rooted
    /// paths or directory traversal attempts (<c>..</c>) that would escape <paramref name="auxRoot"/>.
    /// </summary>
    public static string ResolveSafePath(string auxRoot, string relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath))
        {
            throw new InvalidOperationException("Auxiliary relative path must not be empty.");
        }

        if (relPath.StartsWith('/') || relPath.StartsWith('\\') || Path.IsPathRooted(relPath))
        {
            throw new InvalidOperationException($"Auxiliary path '{relPath}' must be relative.");
        }

        var fullRoot = Path.GetFullPath(auxRoot);
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        var normalized = relPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var combined = Path.GetFullPath(Path.Combine(fullRoot, normalized));

        if (!combined.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Auxiliary path '{relPath}' escapes staging root.");
        }

        return combined;
    }

    public void CloseAll()
    {
        foreach (var stream in _open.Values)
        {
            try
            {
                stream.Dispose();
            }
            catch (IOException)
            {
            }
        }

        _open.Clear();
    }

    public void Dispose() => CloseAll();
}
