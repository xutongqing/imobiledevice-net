using iMobileDevice.Managed.Afc;
using iMobileDevice.Managed.Services;

namespace iMobileDevice.Tools;

internal static class AfcShell
{
    internal static async Task RunAsync(AfcClient afc, string cwd, CrashReportsClient? crash, CancellationToken token, string[]? tools = null)
    {
        var pipeline = new ShellPipeline(tools ?? []);
        var shell = new AfcFileShell(afc, cwd, crash);
        while (true)
        {
            if (!Console.IsInputRedirected) Console.Error.Write($"{shell.WorkingDirectory}> ");
            string? line = await Console.In.ReadLineAsync(token);
            if (line == null) return;
            try
            {
                bool exit = false;
                await pipeline.RunAsync(line, async (args, output) =>
                {
                    exit = await shell.ExecuteAsync(args, output, Console.Error, token);
                }, token);
                if (exit) return;
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { Console.Error.WriteLine(ex.Message); }
        }
    }
}
