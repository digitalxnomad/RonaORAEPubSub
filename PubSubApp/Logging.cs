using System;

namespace PubSubApp
{
    public static class SimpleLogger
    {
        private static readonly object _lock = new object();
        internal const string DefaultLogFilePath = "c:\\opt\\transactiontree\\pubsub\\log\\pubsub.log";
        private const string DefaultLogFileName = "pubsub.log";
        private static string _logFilePath = DefaultLogFilePath;

        public static void SetLogPath(string path, string projectId)
        {
            _logFilePath = BuildLogFilePath(path, projectId);
        }

        // Empty path keeps the deployed default. A path with an extension is a file template;
        // anything else is a directory that gets pubsub.log. The _<projectId> suffix is always added.
        internal static string BuildLogFilePath(string? path, string projectId)
        {
            string template = string.IsNullOrWhiteSpace(path)
                ? DefaultLogFilePath
                : Path.HasExtension(path) ? path : Path.Combine(path, DefaultLogFileName);

            string? directory = Path.GetDirectoryName(template);
            string fileNameWithoutExt = Path.GetFileNameWithoutExtension(template);
            string ext = Path.GetExtension(template);
            return Path.Combine(directory ?? ".", $"{fileNameWithoutExt}_{projectId}{ext}");
        }

        public static void Log(string message)
        {
            lock (_lock)
            {
                try
                {
                    string logMessage = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} | {message}";
                    Directory.CreateDirectory(Path.GetDirectoryName(_logFilePath) ?? ".");
                    File.AppendAllText(_logFilePath, logMessage + Environment.NewLine);
                    Console.WriteLine(logMessage);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Logging error: {ex.Message}");
                }
            }
        }

        public static void LogError(string message, Exception? ex = null)
        {
            string errorMsg = ex != null ? $"ERROR: {message} - {ex.Message}" : $"ERROR: {message}";
            Log(errorMsg);
        }

        public static void LogInfo(string message)
        {
            Log($"INFO: {message}");
        }

        public static void LogDebug(string message)
        {
            Log($"DEBUG: {message}");
        }

        public static void LogWarning(string message)
        {
            Log($"WARNING: {message}");
        }
    }
}
