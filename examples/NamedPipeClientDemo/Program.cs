using System.Text;
using System.Threading.Tasks;

namespace NamedPipeClientDemo;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: NamedPipeClientDemo <PIPE_NAME_FROM_STDOUT> [cycles=6] [freshCycles=3] [minSeconds=5] [maxSeconds=15] [idleMin=1] [idleMax=3]");
            return 1;
        }

        var pipeName = args[0];
        int cycles = args.Length > 1 && int.TryParse(args[1], out var c) ? Math.Max(1, c) : 6;
        int freshCycles = args.Length > 2 && int.TryParse(args[2], out var fc) ? Math.Clamp(fc, 0, cycles) : Math.Min(3, cycles);
        int argIndex = 3;
        int minSeconds = args.Length > argIndex && int.TryParse(args[argIndex++], out var mins) ? Math.Max(1, mins) : 5;
        int maxSeconds = args.Length > argIndex && int.TryParse(args[argIndex++], out var maxs) ? Math.Max(minSeconds, maxs) : 15;
        int idleMin = args.Length > argIndex && int.TryParse(args[argIndex++], out var idmin) ? Math.Max(0, idmin) : 1;
        int idleMax = args.Length > argIndex && int.TryParse(args[argIndex++], out var idmax) ? Math.Max(idleMin, idmax) : 3;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("(Ctrl+C) cancelling..."); };

        try
        {
            // Fresh per-cycle connections
            for (int i = 0; i < freshCycles && !cts.IsCancellationRequested; i++)
            {
                Console.WriteLine($"\n=== Fresh cycle {i + 1}/{cycles} ===");
                await using var voting = new Voting(new Voting.Config { PipeName = pipeName, ReuseConnections = false }, cts.Token);

                if (!await voting.StartAsync()) { Console.Error.WriteLine("start failed"); break; }
                var vs = await voting.WaitForVoteStartAsync(10_000);
                if (!string.IsNullOrEmpty(vs)) Console.WriteLine($"[DATA] {vs}");

                if (!await voting.EndAsync()) Console.Error.WriteLine("end failed");
                var vr = await voting.WaitForVoteResultAsync(10_000);
                if (!string.IsNullOrEmpty(vr)) Console.WriteLine($"[DATA] {vr}");

                if (i + 1 < cycles)
                {
                    int idle = Random.Shared.Next(idleMin, idleMax + 1);
                    Console.WriteLine($"Idling {idle}s before next cycle...");
                    try { await Task.Delay(TimeSpan.FromSeconds(idle), cts.Token); } catch { }
                }
            }

            // Reuse a single connection for remaining cycles
            if (freshCycles < cycles && !cts.IsCancellationRequested)
            {
                Console.WriteLine($"\n=== Reuse connection for remaining {cycles - freshCycles} cycle(s) ===");
                await using var voting = new Voting(new Voting.Config { PipeName = pipeName, ReuseConnections = true }, cts.Token);
                for (int i = freshCycles; i < cycles && !cts.IsCancellationRequested; i++)
                {
                    Console.WriteLine($"\n=== Reuse cycle {i + 1}/{cycles} ===");

                    if (!await voting.StartAsync()) { Console.Error.WriteLine("start failed"); break; }
                    var vs = await voting.WaitForVoteStartAsync(10_000);
                    if (!string.IsNullOrEmpty(vs)) Console.WriteLine($"[DATA] {vs}");

                    if (!await voting.EndAsync()) { Console.Error.WriteLine("end failed"); break; }
                    var vr = await voting.WaitForVoteResultAsync(10_000);
                    if (!string.IsNullOrEmpty(vr)) Console.WriteLine($"[DATA] {vr}");

                    if (i + 1 < cycles)
                    {
                        int idle = Random.Shared.Next(idleMin, idleMax + 1);
                        Console.WriteLine($"Idling {idle}s before next cycle...");
                        try { await Task.Delay(TimeSpan.FromSeconds(idle), cts.Token); } catch { }
                    }
                }
            }

            Console.WriteLine("All cycles completed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Client error: {ex.Message}");
            return 2;
        }
    }
}
