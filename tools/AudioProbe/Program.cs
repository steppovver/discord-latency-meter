using System.Globalization;
using System.Runtime.InteropServices;
using DelayMeasure.WindowsAudio;

namespace DelayMeasure.AudioProbe;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length == 0 || args is ["--help"])
            return Usage(0);

        try
        {
            if (args is ["list"])
            {
                PrintEndpoints(ProbeMode.Capture, WasapiProbe.List(ProbeMode.Capture));
                PrintEndpoints(ProbeMode.Loopback, WasapiProbe.List(ProbeMode.Loopback));
                return 0;
            }
            if (args[0] is not ("capture" or "loopback"))
                return Usage(2);
            var mode = args[0] == "capture" ? ProbeMode.Capture : ProbeMode.Loopback;
            string? id = null;
            int seconds = 60;
            bool delayCheck = false;
            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--endpoint" when i + 1 < args.Length && !args[i + 1].StartsWith("--"):
                        id = args[++i];
                        break;
                    case "--seconds" when i + 1 < args.Length &&
                        int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out seconds) &&
                        seconds is >= 1 and <= 300:
                        i++;
                        break;
                    case "--delay-check":
                        delayCheck = true;
                        break;
                    default:
                        return Usage(2);
                }
            }

            if (id is null)
            {
                var endpoints = WasapiProbe.List(mode);
                PrintEndpoints(mode, endpoints);
                if (endpoints.Count == 0)
                    return 2;
                if (Console.IsInputRedirected)
                {
                    Console.Error.WriteLine("Specify --endpoint with the complete ID shown by list.");
                    return 2;
                }
                Console.Write("Select an endpoint by number: ");
                if (!int.TryParse(Console.ReadLine(), out int number) || number < 1 || number > endpoints.Count)
                    return 2;
                id = endpoints[number - 1].Id;
            }

            using var cancellation = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += cancel;
            try
            {
                return WasapiProbe.Run(mode, id, TimeSpan.FromSeconds(seconds), delayCheck, Console.Out, cancellation.Token);
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException or OverflowException)
        {
            Console.Error.WriteLine($"AudioProbe 0x{error.HResult:X8}: {error.Message}");
            return 1;
        }
    }

    private static void PrintEndpoints(ProbeMode mode, IReadOnlyList<AudioEndpoint> endpoints)
    {
        Console.WriteLine(mode == ProbeMode.Capture ? "Capture endpoints (microphones)" : "Render endpoints (loopback)");
        for (int i = 0; i < endpoints.Count; i++)
            Console.WriteLine($"  {i + 1}. {endpoints[i].Name} | {endpoints[i].Id}");
        if (endpoints.Count == 0)
            Console.WriteLine("  No active endpoints.");
    }

    private static int Usage(int exitCode)
    {
        Console.WriteLine("AudioProbe list");
        Console.WriteLine("AudioProbe capture|loopback [--endpoint ID] [--seconds 1..300] [--delay-check]");
        return exitCode;
    }
}
