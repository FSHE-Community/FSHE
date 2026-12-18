using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;

namespace FSHE.Services;

/// <summary>文件操作进度快照（回调可能来自后台线程）。</summary>
public readonly record struct FileOperationProgress(
    string CurrentPath,
    long BytesDone,
    long TotalBytes,
    int FilesDone,
    int TotalFiles,
    bool IsCompleted);

/// <summary>单个粘贴项的执行结果。</summary>
public sealed record PasteItemResult(string Source, string Destination, bool IsDirectory, bool Succeeded, Exception? Error);

/// <summary>
/// 纯托管的后台文件操作引擎：异步复制/移动、递归目录、并发文件流、进度回调与取消。
/// 不引用任何 UI 类型，可在任意线程调用。
/// </summary>
public static class FileOperationService
{
    private const int BufferSize = 1024 * 1024;
    private const int DefaultParallelism = 4;
    private const long ProgressReportBytes = 4L * 1024 * 1024;
    private const long ProgressReportTicks = TimeSpan.TicksPerSecond / 10;

    private static readonly EnumerationOptions EnumOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
        AttributesToSkip = 0,
    };

    /// <summary>生成不冲突的目标路径（支持传入已预留路径，避免多个源解析到同名目标）。</summary>
    public static string GetUniquePath(string path, bool isDirectory, ISet<string>? reserved = null)
    {
        bool IsTaken(string candidate)
        {
            if (reserved?.Contains(candidate) == true) return true;
            return isDirectory ? Directory.Exists(candidate) : File.Exists(candidate);
        }

        if (!IsTaken(path)) return path;

        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var dir = Path.GetDirectoryName(trimmed) ?? string.Empty;
        var fileName = Path.GetFileName(trimmed);
        var nameNoExt = isDirectory ? fileName : Path.GetFileNameWithoutExtension(fileName);
        var ext = isDirectory ? string.Empty : Path.GetExtension(fileName);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{nameNoExt} ({i}){ext}");
            if (!IsTaken(candidate)) return candidate;
        }
    }

    /// <summary>
    /// 按资源管理器语义批量粘贴：跳过不存在的源与同目录粘贴，自动避让重名；
    /// 单项失败不影响后续项；取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<IReadOnlyList<PasteItemResult>> PasteAsync(
        IReadOnlyList<string> sources,
        string targetDirectory,
        bool move,
        Action<FileOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PasteItemResult>();
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw)) continue;

            string source;
            try { source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw)); }
            catch { continue; }

            var isDir = Directory.Exists(source);
            if (!isDir && !File.Exists(source)) continue;

            var name = Path.GetFileName(source);
            if (string.IsNullOrEmpty(name)) continue;

            // 同目录粘贴：直接忽略
            var parent = Path.GetDirectoryName(source);
            if (string.Equals(parent, target, StringComparison.OrdinalIgnoreCase)) continue;

            // 把文件夹粘贴到它自己内部：忽略，避免无限递归
            if (isDir && IsSameOrSubPath(target, source)) continue;

            var destination = GetUniquePath(Path.Combine(target, name), isDir, reserved);
            reserved.Add(destination);

            try
            {
                await CopyOrMoveAsync(source, destination, move, progress, cancellationToken).ConfigureAwait(false);
                results.Add(new PasteItemResult(source, destination, isDir, true, null));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                results.Add(new PasteItemResult(source, destination, isDir, false, ex));
            }
        }

        return results;
    }

    /// <summary>异步复制或移动单个文件/文件夹（destination 须不存在）。</summary>
    public static Task CopyOrMoveAsync(
        string source,
        string destination,
        bool move,
        Action<FileOperationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var fullSource = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var fullDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));

        if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("源路径与目标路径相同。");

        if (Directory.Exists(fullSource))
        {
            if (IsSameOrSubPath(fullDestination, fullSource))
                throw new IOException("不能将文件夹复制到其自身内部。");
            return CopyOrMoveDirectoryAsync(fullSource, fullDestination, move, progress, cancellationToken);
        }

        if (File.Exists(fullSource))
            return CopyOrMoveFileAsync(fullSource, fullDestination, move, progress, cancellationToken);

        throw new FileNotFoundException("源文件或文件夹不存在。", fullSource);
    }

    private static async Task CopyOrMoveFileAsync(
        string source, string destination, bool move,
        Action<FileOperationProgress>? progress, CancellationToken ct)
    {
        var info = new FileInfo(source);
        var size = info.Length;
        var tracker = new ProgressTracker(progress, size, 1);

        if (move && TryMoveFile(source, destination))
        {
            tracker.AddBytes(source, size);
            tracker.AddFile(source);
            tracker.Complete(destination);
            return;
        }

        var parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        await CopyFileAsync(source, destination, tracker, ct).ConfigureAwait(false);
        if (move)
        {
            try { File.Delete(source); }
            catch { /* 源文件删除失败时保留已复制的目标文件 */ }
        }
        tracker.Complete(destination);
    }

    private static async Task CopyOrMoveDirectoryAsync(
        string source, string destination, bool move,
        Action<FileOperationProgress>? progress, CancellationToken ct)
    {
        if (move)
        {
            try
            {
                Directory.Move(source, destination);
                var tracker = new ProgressTracker(progress, 0, 0);
                tracker.Complete(destination);
                return;
            }
            catch (IOException ex) when (IsCrossDevice(ex))
            {
                // 跨卷移动：退化为复制 + 删除源
            }
        }

        try
        {
            await CopyDirectoryAsync(source, destination, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteDirectory(destination);
            throw;
        }

        if (move)
        {
            try { Directory.Delete(source, recursive: true); }
            catch { /* 源目录删除失败时保留已复制的目标目录 */ }
        }
    }

    private static bool TryMoveFile(string source, string destination)
    {
        try
        {
            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Move(source, destination);
            return true;
        }
        catch (IOException ex) when (IsCrossDevice(ex))
        {
            // 跨卷移动：交给异步复制完成后删除源
            return false;
        }
    }

    private static bool IsCrossDevice(IOException ex) => (ex.HResult & 0xFFFF) == 17; // ERROR_NOT_SAME_DEVICE

    private static async Task CopyDirectoryAsync(
        string source, string destination,
        Action<FileOperationProgress>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var plan = BuildCopyPlan(source, destination);
        var tracker = new ProgressTracker(progress, plan.TotalBytes, plan.Files.Count);

        foreach (var dir in plan.Directories)
            Directory.CreateDirectory(dir.Destination);

        await Parallel.ForEachAsync(
            plan.Files,
            new ParallelOptions { MaxDegreeOfParallelism = DefaultParallelism, CancellationToken = ct },
            async (file, token) => await CopyFileAsync(file.Source, file.Destination, tracker, token).ConfigureAwait(false))
            .ConfigureAwait(false);

        // 文件夹时间戳在全部子项写完后自底向上恢复，避免被创建文件的操作覆盖
        for (var i = plan.Directories.Count - 1; i >= 0; i--)
            PreserveDirectoryMetadata(plan.Directories[i].Source, plan.Directories[i].Destination);

        tracker.Complete(destination);
    }

    private static CopyPlan BuildCopyPlan(string sourceRoot, string destinationRoot)
    {
        var plan = new CopyPlan();
        var stack = new Stack<DirPair>();
        stack.Push(new DirPair(sourceRoot, destinationRoot));

        while (stack.Count > 0)
        {
            var pair = stack.Pop();
            plan.Directories.Add(pair);

            IEnumerable<(string Path, bool IsDirectory, long Length, FileAttributes Attributes)> entries;
            try
            {
                entries = new FileSystemEnumerable<(string, bool, long, FileAttributes)>(
                    pair.Source,
                    (ref FileSystemEntry entry) => (
                        entry.ToFullPath(),
                        entry.IsDirectory,
                        entry.IsDirectory ? 0L : entry.Length,
                        entry.Attributes),
                    EnumOptions);
            }
            catch
            {
                continue;
            }

            try
            {
                foreach (var entry in entries)
                {
                    var name = Path.GetFileName(entry.Path);
                    if (string.IsNullOrEmpty(name)) continue;
                    var dest = Path.Combine(pair.Destination, name);

                    if (entry.IsDirectory)
                    {
                        // 不跟随符号链接/联接点，避免递归环
                        if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        stack.Push(new DirPair(entry.Path, dest));
                    }
                    else
                    {
                        plan.Files.Add(new CopyFileEntry(entry.Path, dest, entry.Length));
                        plan.TotalBytes += entry.Length;
                    }
                }
            }
            catch
            {
                // 子目录无权限时跳过，其余内容照常复制
            }
        }

        return plan;
    }

    private static async Task CopyFileAsync(string source, string destination, ProgressTracker tracker, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize,
                             FileOptions.Asynchronous))
            {
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    tracker.AddBytes(source, read);
                }
            }
        }
        catch
        {
            TryDeleteFile(destination);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        PreserveFileMetadata(source, destination);
        tracker.AddFile(source);
    }

    private static void PreserveFileMetadata(string source, string destination)
    {
        try
        {
            var info = new FileInfo(source);
            File.SetCreationTimeUtc(destination, info.CreationTimeUtc);
            File.SetLastWriteTimeUtc(destination, info.LastWriteTimeUtc);
            var attributes = info.Attributes & ~(FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device);
            File.SetAttributes(destination, attributes);
        }
        catch
        {
            // 元数据复制失败不影响文件内容
        }
    }

    private static void PreserveDirectoryMetadata(string source, string destination)
    {
        try
        {
            var info = new DirectoryInfo(source);
            Directory.SetCreationTimeUtc(destination, info.CreationTimeUtc);
            Directory.SetLastWriteTimeUtc(destination, info.LastWriteTimeUtc);
        }
        catch
        {
            // 忽略
        }
    }

    private static bool IsSameOrSubPath(string candidate, string root)
    {
        var c = Path.TrimEndingDirectorySeparator(candidate);
        var r = Path.TrimEndingDirectorySeparator(root);
        if (string.Equals(c, r, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
        }
        catch { /* 忽略清理失败 */ }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { /* 忽略清理失败 */ }
    }

    private readonly record struct DirPair(string Source, string Destination);
    private readonly record struct CopyFileEntry(string Source, string Destination, long Size);

    private sealed class CopyPlan
    {
        public List<DirPair> Directories { get; } = new();
        public List<CopyFileEntry> Files { get; } = new();
        public long TotalBytes { get; set; }
    }

    /// <summary>线程安全的进度聚合与节流上报。</summary>
    private sealed class ProgressTracker
    {
        private readonly Action<FileOperationProgress>? _callback;
        private readonly long _totalBytes;
        private readonly int _totalFiles;
        private long _bytesDone;
        private int _filesDone;
        private long _lastReportBytes;
        private long _lastReportTimestamp;
        private readonly object _reportGate = new();

        public ProgressTracker(Action<FileOperationProgress>? callback, long totalBytes, int totalFiles)
        {
            _callback = callback;
            _totalBytes = totalBytes;
            _totalFiles = totalFiles;
            _lastReportTimestamp = Stopwatch.GetTimestamp();
        }

        public void AddBytes(string path, long bytes)
        {
            var done = Interlocked.Add(ref _bytesDone, bytes);
            if (_callback == null) return;

            var now = Stopwatch.GetTimestamp();
            lock (_reportGate)
            {
                if (now - _lastReportTimestamp < ProgressReportTicks &&
                    done - _lastReportBytes < ProgressReportBytes)
                    return;
                _lastReportTimestamp = now;
                _lastReportBytes = done;
            }

            _callback(new FileOperationProgress(
                path, done, _totalBytes, Volatile.Read(ref _filesDone), _totalFiles, false));
        }

        public void AddFile(string path)
        {
            var done = Interlocked.Increment(ref _filesDone);
            _callback?.Invoke(new FileOperationProgress(
                path, Interlocked.Read(ref _bytesDone), _totalBytes, done, _totalFiles, false));
        }

        public void Complete(string path)
        {
            _callback?.Invoke(new FileOperationProgress(
                path, Interlocked.Read(ref _bytesDone), _totalBytes,
                Volatile.Read(ref _filesDone), _totalFiles, true));
        }
    }
}
