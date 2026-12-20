using System.Runtime.InteropServices;
using TelegramMusicStatus.Services;

namespace TelegramMusicStatus;

internal static class Program
{
    private static async Task Main()
    {
        try
        {
            var app = new ApplicationHost();
            Console.CancelKeyPress += app.OnConsoleCancelKeyPress;
            // docker stop / systemd send SIGTERM, not SIGINT: without this the process would
            // end without restoring the bio. Kept alive (using) for the whole run.
            using var sigterm = RegisterTermination(app);
            await app.RunAsync();
        }
        catch (Exception ex)
        {
            Utils.WriteLine($"Fatal error: {ex.Message}");
            if (!Console.IsInputRedirected)
            {
                Console.WriteLine("Press any key to exit...");
                try
                {
                    Console.ReadKey();
                }
                catch (InvalidOperationException)
                {
                    // No interactive console attached.
                }
            }

            Environment.Exit(1);
        }
    }

    private static PosixSignalRegistration? RegisterTermination(ApplicationHost app)
    {
        try
        {
            return PosixSignalRegistration.Create(PosixSignal.SIGTERM, app.OnTerminationSignal);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or IOException)
        {
            Utils.WriteLine($"SIGTERM handling is not available on this platform ({ex.Message}).");
            return null;
        }
    }
}
