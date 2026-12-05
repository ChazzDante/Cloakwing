using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace Cloakwing.Client;

/// <summary>
/// Thin client of the local service over the named pipe. Every integration (MCP server, CLI,
/// Office add-in, clipboard guard) uses this. No engine logic here.
/// </summary>
public sealed class LocalServiceClient : IDisposable
{
    private readonly string _pipeName;

    public LocalServiceClient(string? pipeName = null)
    {
        _pipeName = pipeName ?? PipeNames.Current;
    }

    public async Task<JsonObject> CallAsync(string method, JsonObject? parameters = null)
    {
        using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Guid.NewGuid().ToString("N"),
            ["method"] = method,
            ["params"] = parameters ?? new JsonObject(),
        };

        var payload = Encoding.UTF8.GetBytes(request.ToJsonString());
        await client.WriteAsync(BitConverter.GetBytes(payload.Length), 0, 4);
        await client.WriteAsync(payload, 0, payload.Length);
        await client.FlushAsync();

        var lenBuf = new byte[4];
        await ReadExactAsync(client, lenBuf);
        int len = BitConverter.ToInt32(lenBuf, 0);
        if (len <= 0 || len > PipeNames.MaxMessageBytes) throw new IOException("Invalid response length from the host.");
        var respBuf = new byte[len];
        await ReadExactAsync(client, respBuf);

        var response = JsonNode.Parse(Encoding.UTF8.GetString(respBuf))!.AsObject();
        if (response["error"] is JsonObject err)
            throw new InvalidOperationException($"{err["code"]}: {err["message"]}");
        return response["result"]!.AsObject();
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer, read, buffer.Length - read);
            if (n == 0) throw new EndOfStreamException("The host closed the connection.");
            read += n;
        }
    }

    public void Dispose() { }
}
