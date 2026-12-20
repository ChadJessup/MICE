namespace MICE.ML
{
    /// <summary>
    /// Retries file operations that Windows refuses while another program has the file open for a moment (the status
    /// command, a watcher reading status.json, a picture being sent, dream copying a checkpoint).
    /// </summary>
    public static class Retry
    {
        /// <summary>
        /// Runs <paramref name="action"/>, trying again up to 20 times, 100 ms apart (about 2 seconds), when it fails with
        /// an access or sharing error; the last failure is thrown.
        /// </summary>
        public static void FileOperation(Action action)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (Exception exception) when (attempt < 20 && exception is UnauthorizedAccessException or IOException)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }
}
