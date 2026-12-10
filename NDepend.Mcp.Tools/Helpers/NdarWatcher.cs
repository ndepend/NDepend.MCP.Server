using System.Diagnostics;
using NDepend.Path;
using NDepend.Project;
using FileVersion = (System.DateTime LastWriteTimeUtc, long Length);

namespace NDepend.Mcp.Helpers {

    public record NewAnalysisResultParams(
        IProject Project,
        ILogger Logger,
        IAbsoluteFilePath NewNdarFilePath
    );

    // Watch for when .ndar gets created in the ndepend-out directory, to reload it
    // .ndar is the proprietary NDepend analysis result file format
    public sealed class NdarWatcher : IDisposable {

        private const int DEFAULT_RETRY_DELAY_MS = 200;
        // Counted from the event: the file is created when its writer STARTS, and a large .ndar takes time to write.
        private const int DEFAULT_MAX_WAIT_MS = 2 * 60 * 1000;

        private readonly NewAnalysisResultParams m_Params;
        private readonly FileSystemWatcher m_Watcher;
        private readonly Action<NewAnalysisResultParams> m_OnCreatedHandler;
        private readonly int m_RetryDelayMs;
        private readonly int m_MaxWaitMs;
        private volatile bool m_IsDisposed;

        // The file version handled last: at first the analysis result this watcher is created for, loaded already.
        // Read and written by the watcher callback only, which the FileSystemWatcher never runs twice at a time.
        private string m_HandledFilePath;
        private FileVersion? m_HandledVersion;

        public NdarWatcher(
                NewAnalysisResultParams @params,
                Action<NewAnalysisResultParams> onCreatedHandler,
                int retryDelayMs = DEFAULT_RETRY_DELAY_MS,
                int maxWaitMs = DEFAULT_MAX_WAIT_MS) {
            m_Params = @params;
            m_OnCreatedHandler = onCreatedHandler;
            m_RetryDelayMs = retryDelayMs;
            m_MaxWaitMs = maxWaitMs;
            m_HandledFilePath = m_Params.NewNdarFilePath.ToString()!;
            m_HandledVersion = TryGetFileVersion(m_HandledFilePath);

            m_Watcher = new FileSystemWatcher {
                Path = m_Params.NewNdarFilePath.ParentDirectoryPath.ToString()!,
                Filter = "*.ndar",
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                IncludeSubdirectories = false
            };
            m_Watcher.Created += OnCreatedHandler;
            m_Watcher.Renamed += OnCreatedHandler;
            m_Watcher.Changed += OnCreatedHandler;
            // Raise events only once everything above is set
            m_Watcher.EnableRaisingEvents = true;
        }

        private void OnCreatedHandler(object sender, FileSystemEventArgs e) {
            try {
                HandleFileEvent(e.FullPath);
            } catch (Exception ex) {
                // Whatever happened, this process keeps running on the analysis result already loaded
                try {
                    m_Params.Logger.LogError(ex, $"Cannot load the .ndar file `{e.FullPath}`. The analysis result already loaded is kept.");
                } catch {
                    // A failing logger must not terminate the process either
                }
            }
        }

        private void HandleFileEvent(string fullPath) {
            if (m_IsDisposed) { return; }
            if (!fullPath.TryGetAbsoluteFilePath(out var newNdarFilePath)) { return; }

            var logger = m_Params.Logger;
            var sw = Stopwatch.StartNew();
            if (!TryWaitForFileWritten(fullPath, sw, out FileVersion version)) { return; }

            // Stopped during the wait: a stopped watcher reloads nothing
            if (m_IsDisposed) { return; }

            // One reload per written file, whatever the number of events raised for it
            if (version == m_HandledVersion && string.Equals(fullPath, m_HandledFilePath, StringComparison.OrdinalIgnoreCase)) { return; }
            m_HandledFilePath = fullPath;
            m_HandledVersion = version;

            logger.LogInformation($"Detected new .ndar file created: {newNdarFilePath}");
            var @params = new NewAnalysisResultParams(m_Params.Project, logger, newNdarFilePath);
            while (true) {
                try {
                    m_OnCreatedHandler(@params);
                    return;
                } catch (Exception ex) when (IsFileInUse(ex) && !m_IsDisposed && sw.ElapsedMilliseconds < m_MaxWaitMs) {
                    // Another process opened the file between the wait above and the load
                    logger.LogInformation($"The .ndar file `{fullPath}` is used by another process, retry loading it.");
                    Thread.Sleep(m_RetryDelayMs);
                }
            }
        }

        public void Dispose() {
            // Dispose() can be called multiple times safely
            if (m_IsDisposed) return;
            m_IsDisposed = true;
            m_Watcher.EnableRaisingEvents = false;
            m_Watcher.Created -= OnCreatedHandler;
            m_Watcher.Renamed -= OnCreatedHandler;
            m_Watcher.Changed -= OnCreatedHandler;
            m_Watcher.Dispose();
        }


        // True once the writer is done with the file. False when the file is gone, when this watcher gets disposed
        // or when the file is still not available after m_MaxWaitMs (logged).
        private bool TryWaitForFileWritten(string filePath, Stopwatch sw, out FileVersion version) {
            version = default;

            // Windows: opening for read without sharing the write access fails as long as the writer holds the file,
            // and succeeds while other processes read it.
            // 29Sep2026 (Linux/macOS): Unix does not enforce sharing modes, a file still being written opens
            // at once: wait until its size stops changing instead.
            long lastLength = -1;
            bool isWindows = OperatingSystem.IsWindows();
            while (!m_IsDisposed) {
                try {
                    using var stream = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read);
                    long length = stream.Length;
                    if (isWindows || (length == lastLength && length > 0)) { // stable for one full retry delay = written
                        version = (File.GetLastWriteTimeUtc(stream.SafeFileHandle), length);
                        return true;
                    }
                    lastLength = length;
                } catch (FileNotFoundException) {
                    return false; // Deleted or renamed meanwhile: nothing to load
                } catch (DirectoryNotFoundException) {
                    return false;
                } catch (IOException) {
                    // Still being written
                } catch (UnauthorizedAccessException) {
                    // Access denied for a while: security software that scans the new file, a file being deleted
                }
                if (sw.ElapsedMilliseconds > m_MaxWaitMs) {
                    m_Params.Logger.LogWarning(
                        $"The .ndar file `{filePath}` is still not available after {m_MaxWaitMs / 1000} seconds: it is not loaded, the analysis result already loaded is kept.");
                    return false;
                }
                Thread.Sleep(m_RetryDelayMs);
            }
            return false;
        }

        private static FileVersion? TryGetFileVersion(string filePath) {
            try {
                var fileInfo = new FileInfo(filePath);
                return fileInfo.Exists ? (fileInfo.LastWriteTimeUtc, fileInfo.Length) : null;
            } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) {
                return null;
            }
        }

        // "The process cannot access the file because it is being used by another process":
        // Win32 ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33).
        // AnalysisResultRef.Load() wraps this IOException in an AnalysisException.
        private static bool IsFileInUse(Exception exception) {
            if (!OperatingSystem.IsWindows()) { return false; }
            for (Exception? ex = exception; ex != null; ex = ex.InnerException) {
                if (ex is IOException) {
                    int win32Code = ex.HResult & 0xFFFF;
                    if (win32Code == 32 || win32Code == 33) { return true; }
                }
            }
            return false;
        }
    }
}
