using System.IO.Pipes;
using System.Text;

namespace NamedPipeClientDemo.Tools;

public sealed class WriteTool : IToolClientCommand
{
    public string Name => "write";

    private NamedPipeClientStream? _data; // not used for now, but parity with others
    private readonly ControlClient _control;
    private readonly CancellationToken _ct;

    public WriteTool(ControlClient control, CancellationToken ct)
    {
        _control = control;
        _ct = ct;
    }

    public async Task ConnectAsync(string basePipeName, CancellationToken ct)
    {
        // Currently write tool may not expose a dedicated data pipe; keep placeholder in case added later
        _data = new NamedPipeClientStream(".", basePipeName + "-" + Name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await _data.ConnectAsync(1000, ct); } catch { }
    }

    public async Task<bool> WriteAsync(string text)
    {
        // Command verb: write:<text>
        return await _control.SendAndAckAsync($"write:{text}");
    }

    public async ValueTask DisposeAsync()
    {
        try { _data?.Dispose(); } catch { }
        await Task.CompletedTask;
    }
}
