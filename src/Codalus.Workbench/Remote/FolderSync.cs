using System.Collections.Concurrent;
using System.Security.Cryptography;
using Codalus.Remote.Protocol;
using Codalus.Rpc;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Remote;

/// <summary>What a sync did: files sent, files deleted there, files that were already the same, and the bytes sent.</summary>
public sealed record FolderSyncResult(int Sent, int Deleted, int Unchanged, long Bytes);

/// <summary>
/// Keeps a copy of a local folder on another machine through its <c>codalus-server</c> (M68c, Pair to Mac): the files
/// Git would track there (tracked, and untracked but not ignored; every file when the folder isn't in a repository),
/// never build output (<c>bin</c>, <c>obj</c>) or tools' folders. The copy's own files are read as a digest (sizes and
/// SHA-256) in one request, and only the files that differ are sent; the copy's files that aren't here any more are
/// deleted, so a build there sees what this machine has.
/// </summary>
public static class FolderSync
{
    /// <summary>Folders never copied, nor read there: build output, Git's and the tools' own.</summary>
    public static readonly IReadOnlyList<string> Excluded = ["bin", "obj", ".git", ".vs", ".idea", ".codalus", "node_modules"];

    private static readonly RemoteJsonContext Json = RemoteJsonContext.Default;

    /// <summary>How many files are sent at once (the connection multiplexes them).</summary>
    private const int Parallelism = 8;

    /// <summary>
    /// The folder a solution's copy is made of: its Git repository's root (a solution's projects and build files may be
    /// anywhere in it), else the solution's own folder.
    /// </summary>
    public static async Task<string> RootOfAsync(string solutionFolder, ProcessRunner run, CancellationToken cancellationToken)
    {
        try
        {
            var (code, output) = await run("git", ["rev-parse", "--show-toplevel"], solutionFolder, cancellationToken).ConfigureAwait(false);
            if (code == 0 && output.Trim() is { Length: > 0 } top && Directory.Exists(top))
            {
                return Path.GetFullPath(top);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // No git: the solution's folder.
        }

        return Path.GetFullPath(solutionFolder);
    }

    /// <summary>
    /// The files to copy, relative to <paramref name="root"/> with <c>/</c>: <c>git ls-files</c>' when it's a
    /// repository, else every file; never under an <see cref="Excluded"/> folder, and only files that exist (a file
    /// deleted but not committed is still listed by Git).
    /// </summary>
    public static async Task<IReadOnlyList<string>> LocalFilesAsync(string root, ProcessRunner run, CancellationToken cancellationToken)
    {
        IEnumerable<string>? listed = null;
        try
        {
            var (code, output) = await run("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], root, cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                listed = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // No git: every file.
        }

        listed ??= Walk(root);
        return [.. listed
            .Select(p => p.Replace('\\', '/'))
            .Where(p => !p.Split('/').SkipLast(1).Any(Excluded.Contains))
            .Where(p => File.Exists(Path.Combine(root, p)))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
    }

    private static IEnumerable<string> Walk(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            foreach (var directory in Directory.EnumerateDirectories(folder))
            {
                if (!Excluded.Contains(Path.GetFileName(directory)) && new DirectoryInfo(directory).LinkTarget is null)
                {
                    pending.Push(directory);
                }
            }

            foreach (var file in Directory.EnumerateFiles(folder))
            {
                yield return Path.GetRelativePath(root, file);
            }
        }
    }

    /// <summary>
    /// Makes <paramref name="remoteRoot"/> on the server (a path of that machine) hold <paramref name="files"/> of
    /// <paramref name="localRoot"/>, sending only what differs and deleting what isn't here. <paramref name="progress"/>
    /// hears each file sent.
    /// </summary>
    public static async Task<FolderSyncResult> SyncAsync(RemoteConnection connection, string localRoot, IReadOnlyList<string> files, string remoteRoot, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var there = await DigestAsync(connection.Control, remoteRoot, cancellationToken).ConfigureAwait(false);
        var wanted = new HashSet<string>(files, StringComparer.Ordinal);
        var sent = 0;
        var unchanged = 0;
        var bytes = 0L;
        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken }, async (file, ct) =>
        {
            var content = await File.ReadAllBytesAsync(Path.Combine(localRoot, file), ct).ConfigureAwait(false);
            if (there.TryGetValue(file, out var remote) && remote.Size == content.Length && remote.Sha256 == Convert.ToHexStringLower(SHA256.HashData(content)))
            {
                Interlocked.Increment(ref unchanged);
                return;
            }

            await connection.Control.InvokeAsync(RemoteMethods.WriteFile, new WriteFileParams(Join(remoteRoot, file), content), Json.WriteFileParams, Json.EmptyResult, ct).ConfigureAwait(false);
            Interlocked.Increment(ref sent);
            Interlocked.Add(ref bytes, content.Length);
            progress?.Report(file);
        }).ConfigureAwait(false);

        var gone = there.Keys.Where(p => !wanted.Contains(p)).ToList();
        var deleted = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(gone, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = cancellationToken }, async (file, ct) =>
        {
            try
            {
                await connection.Control.InvokeAsync(RemoteMethods.Delete, new DeleteParams(Join(remoteRoot, file), false), Json.DeleteParams, Json.EmptyResult, ct).ConfigureAwait(false);
                deleted.Add(file);
            }
            catch (JsonRpcRemoteException)
            {
                // Gone already, or held there: the build reads what's left.
            }
        }).ConfigureAwait(false);

        return new FolderSyncResult(sent, deleted.Count, unchanged, bytes);
    }

    /// <summary>
    /// Sends one file of <paramref name="localRoot"/> to the copy in <paramref name="remoteRoot"/> (M68d: a file saved
    /// while <c>dotnet watch</c> runs there on the copy, which then applies it). False, and nothing sent, for a file
    /// outside the root, in a folder the copy leaves out (<see cref="Excluded"/>), or gone.
    /// </summary>
    public static async Task<bool> SendAsync(RemoteConnection connection, string localRoot, string localFile, string remoteRoot, CancellationToken cancellationToken)
    {
        var relative = Path.GetRelativePath(localRoot, localFile);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return false;
        }

        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts[..^1].Any(p => Excluded.Contains(p, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        byte[] content;
        try
        {
            content = await File.ReadAllBytesAsync(localFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }

        await connection.Control.InvokeAsync(RemoteMethods.WriteFile, new WriteFileParams(Join(remoteRoot, string.Join('/', parts)), content), Json.WriteFileParams, Json.EmptyResult, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>The copy's files by relative path (none when the folder isn't there yet).</summary>
    public static async Task<Dictionary<string, FileDigest>> DigestAsync(JsonRpcConnection control, string remoteRoot, CancellationToken cancellationToken)
    {
        var result = await control.InvokeAsync(RemoteMethods.Digest, new DigestParams(remoteRoot, Excluded), Json.DigestParams, Json.DigestResult, cancellationToken).ConfigureAwait(false);
        return result.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
    }

    /// <summary><paramref name="relative"/> (with <c>/</c>) under a folder of the other machine, in that machine's form.</summary>
    public static string Join(string remoteRoot, string relative) =>
        remoteRoot.Contains('\\', StringComparison.Ordinal) && !remoteRoot.Contains('/', StringComparison.Ordinal)
            ? remoteRoot.TrimEnd('\\') + "\\" + relative.Replace('/', '\\')
            : remoteRoot.TrimEnd('/') + "/" + relative;
}
