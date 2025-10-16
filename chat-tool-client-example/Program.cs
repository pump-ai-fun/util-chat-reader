using System.Reflection.Emit;
using System.Text;
using System.Threading.Tasks;

namespace NamedPipeClientDemo;

public static class Program
{
    private static async Task RunScenarioAsync(string label, ChatToolClient client, CancellationToken ct, string? listenArg = null, string? voteArg = null)
    {
        Console.WriteLine($"\n=== Scenario: {label} (listenArg={(listenArg ?? "<none>")}, voteArg={(voteArg ?? "<none>")}) ===");

        // Start a listener for this scenario so events are handled by two clients (this + dedicated listener)
        await client.ListenStartAsync(async line =>
        {
            Console.WriteLine($"[{label} LISTEN DATA] {line}");
            await Task.CompletedTask;
        }, ct, listenArg);

        var ok = await client.WriteAsync($"Hello from {label}!");
        Console.WriteLine(ok ? $"[{label} WRITE] sent" : $"[{label} WRITE] failed");

        var voteStart = await client.VoteStartAsync(5000, voteArg);
        Console.WriteLine(!string.IsNullOrEmpty(voteStart) ? $"[{label} DATA] {voteStart}" : $"[{label}] vote-start no data");

        // Give a short window for some messages
        try { await Task.Delay(1500, ct); } catch { }

        var voteEnd = await client.VoteEndAsync(10000);
        Console.WriteLine(!string.IsNullOrEmpty(voteEnd) ? $"[{label} DATA] {voteEnd}" : $"[{label}] vote-end no data");

        await client.ListenStopAsync();
    }

    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: NamedPipeClientDemo <PIPE_NAME_FROM_STDOUT>");
            return 1;
        }

        var pipeName = args[0];

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("(Ctrl+C) cancelling..."); };

        try
        {
            // Dedicated long-lived listener client (kept alive across scenarios)
            await using var dedicatedClient = new ChatToolClient(new ChatToolClient.Config { PipeName = pipeName, ReuseConnections = true }, cts.Token);
            await dedicatedClient.VoteStartAsync(commandsArg: "!up");
            await dedicatedClient.ListenStartAsync(async line =>
            {
                Console.WriteLine($"[Dedicated LISTEN DATA] {line}");
                await Task.CompletedTask;
            }, cts.Token, commandsArg: "!up!down!left!right");

            // Client A: no args (runs while dedicated listener is active)
            await using (var clientA = new ChatToolClient(new ChatToolClient.Config { PipeName = pipeName, ReuseConnections = true }, cts.Token))
            {
                await RunScenarioAsync("ClientA", clientA, cts.Token);
            }

            // Small pause between client handoff (dedicated listener remains connected)
            try { await Task.Delay(1000, cts.Token); } catch { }

            // Client B: with args for both listen and vote (two listeners active: dedicated + ClientB)
            await using (var clientB = new ChatToolClient(new ChatToolClient.Config { PipeName = pipeName, ReuseConnections = true }, cts.Token))
            {
                string arg = "!up!down!left!right";
                await RunScenarioAsync("ClientB", clientB, cts.Token, listenArg: arg, voteArg: arg);
            }

            // Optional: Client C to validate reconnect after B (still overlapping with dedicated listener)
            try { await Task.Delay(1000, cts.Token); } catch { }
            await using (var clientC = new ChatToolClient(new ChatToolClient.Config { PipeName = pipeName, ReuseConnections = true }, cts.Token))
            {
                await RunScenarioAsync("ClientC", clientC, cts.Token, listenArg: null, voteArg: "!left!right");
            }

            // Stop and dispose the dedicated listener last
            await dedicatedClient.ListenStopAsync();
            var voteEnd = await dedicatedClient.VoteEndAsync(10000);
            Console.WriteLine(!string.IsNullOrEmpty(voteEnd) ? $"[Dedicated DATA] {voteEnd}" : $"[Dedicated] vote-end no data");
            await dedicatedClient.VoteEndAsync();

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Client error: {ex.Message}");
            return 2;
        }
    }
}
