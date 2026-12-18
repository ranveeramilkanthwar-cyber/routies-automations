using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Routines.LenovoBridge;

namespace Routines.Windows.Services;

public sealed class LenovoBridgeClient
{
    private const string PipeName = "RoutinesLenovoBridge";

    public async Task<BridgeResponse> SendAsync(string command, string? value = null, CancellationToken ct = default)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await client.ConnectAsync(timeoutCts.Token);

            await using var writer = new StreamWriter(client, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);

            await writer.WriteLineAsync(JsonSerializer.Serialize(new BridgeRequest(command, value)));
            var line = await reader.ReadLineAsync(timeoutCts.Token);
            return line is null
                ? new BridgeResponse(false, "Empty response from LenovoBridge")
                : JsonSerializer.Deserialize<BridgeResponse>(line) ?? new BridgeResponse(false, "Invalid bridge JSON");
        }
        catch (TimeoutException)
        {
            return new BridgeResponse(false, "LenovoBridge pipe not running (run Routines.LenovoBridge --install-task to enable LOQ controls)");
        }
        catch (Exception ex)
        {
            return new BridgeResponse(false, $"LenovoBridge unavailable: {ex.Message}");
        }
    }
}
