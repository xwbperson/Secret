namespace Secret.Core;

public sealed record ImportSummary(int Files, int Folders, int Skipped, string[] Details);

public sealed partial class VaultSession
{
    public Task<ImportSummary> ImportPathsAsync(Guid destination, IEnumerable<string> sources,
        CancellationToken token = default, IProgress<TransferProgress>? progress = null)
    {
        string[] paths = sources.ToArray();
        CancellationTokenSource cancellation;
        lock (gate)
        {
            RequireOpen();
            FolderIn(destination);
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(active.Token, token);
        }
        return Task.Run(async () =>
        {
            using (cancellation)
                return await ImportPaths(destination, paths, cancellation.Token, progress).ConfigureAwait(false);
        });
    }

    private async Task<ImportSummary> ImportPaths(Guid destination, string[] sources,
        CancellationToken token, IProgress<TransferProgress>? progress)
    {
        var details = new List<string>();
        int files = 0, folders = 0, skipped = 0;
        var pending = new Stack<(string Path, Guid Parent)>(sources.Reverse().Select(path => (path, destination)));
        while (pending.TryPop(out var next))
        {
            token.ThrowIfCancellationRequested();
            string path = next.Path;
            try
            {
                FileAttributes attributes = File.GetAttributes(path);
                bool directory = (attributes & FileAttributes.Directory) != 0;
                if (directory && (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("目录链接已跳过。");
                path = platform.CanonicalPath(path);
                if (IsWorkspacePath(path))
                    throw new IOException("这是当前工作区内的文件或目录。");

                if (directory)
                {
                    var children = Directory.GetFileSystemEntries(path);
                    Array.Sort(children, StringComparer.OrdinalIgnoreCase);
                    string name = new DirectoryInfo(path).Name.TrimEnd(Path.DirectorySeparatorChar, ':');
                    Guid added = await Mutate(() => AddFolder(next.Parent, name, keepBoth: true, token)).ConfigureAwait(false);
                    folders++;
                    for (int i = children.Length - 1; i >= 0; i--) pending.Push((children[i], added));
                }
                else
                {
                    await ImportAsync(next.Parent, next.Path, token).ConfigureAwait(false);
                    files++;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or System.ComponentModel.Win32Exception)
            {
                skipped++;
                if (details.Count < 12)
                    details.Add($"{Path.GetFileName(Path.TrimEndingDirectorySeparator(path))}  {ex.Message}");
            }

            progress?.Report(new(files + folders + skipped, 0, $"正在导入  {files} 个文件 · {folders} 个目录"));
        }
        return new(files, folders, skipped, details.ToArray());
    }
}
