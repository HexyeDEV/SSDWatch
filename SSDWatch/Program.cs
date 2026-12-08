namespace SSDWatch
{
    internal static class Program
    {
        private const string MutexName = @"Local\SSDWatch_SingleInstance_Mutex";
        private const string ActivateEventName = @"Local\SSDWatch_Activate_Event";

        [STAThread]
        static void Main()
        {
            using var singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
            using var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);

            if (!createdNew)
            {
                activateEvent.Set();
                return;
            }

            ApplicationConfiguration.Initialize();
            Application.Run(new Form1(activateEvent));
        }
    }
}
