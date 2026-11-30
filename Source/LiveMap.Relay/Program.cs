using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// The live map relay executable. Exit codes follow the tile server (ADR 0019): 0 success, 1 failure, 2 invalid configuration,
    /// 130 stopped by SIGINT or SIGTERM after a clean shutdown.
    /// </summary>
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            RelayOptions options;
            try
            {
                options = RelayOptions.FromSettings(RelayConfigLoader.Load(args));
            }
            catch (RelayConfigurationException error)
            {
                Console.Error.WriteLine(error.Message);
                return 2;
            }

            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += cancel;
            using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
            using var sigint = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
            try
            {
                await using var host = new RelayHost(options);
                try
                {
                    await host.StartAsync(stop.Token).ConfigureAwait(false);
                }
                catch (System.IO.IOException)
                {
                    Console.Error.WriteLine("Cannot listen on the configured address and port.");
                    return 1;
                }

                try
                {
                    await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // SIGINT or SIGTERM
                }

                await host.StopAsync().ConfigureAwait(false);
                return 130;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return 130;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Live map relay failed ({error.GetType().Name}).");
                return 1;
            }
            finally
            {
                Console.CancelKeyPress -= cancel;
            }
        }
    }
}
