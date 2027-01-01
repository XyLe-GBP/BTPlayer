namespace BTPlayer
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            bool audioDiagnosticsMode = args.Contains("--audio-diagnostics", StringComparer.OrdinalIgnoreCase);
            using var mutex = new Mutex(false, "BTPlayer.AudioPlayback");

            bool hasHandle = false;
            try
            {
                try
                {
                    hasHandle = mutex.WaitOne(0, false);
                }
                catch (System.Threading.AbandonedMutexException)
                {
                    hasHandle = true;
                }
                if (hasHandle == false)
                {
                    MessageBox.Show("Multiple launch of applications is not allowed.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                ApplicationConfiguration.Initialize();
                Application.Run(new FormMain(audioDiagnosticsMode));
            }
            finally
            {
                if (hasHandle)
                {
                    mutex.ReleaseMutex();
                }
            }
        }
    }
}
