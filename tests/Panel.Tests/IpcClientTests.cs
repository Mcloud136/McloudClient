using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using McloudClient.Core;
using Xunit;

namespace Panel.Tests;

public sealed class IpcClientTests
{
    private static string PipeName(string tag) => $"mcloud-ipc-test-{Guid.NewGuid():N}-{tag}";

    private static async Task<byte[]> ReadFrameAsync(PipeStream pipe, CancellationToken ct)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct);
        if (BitConverter.IsLittleEndian) Array.Reverse(header);
        var length = BitConverter.ToUInt32(header);
        var body = new byte[length];
        await pipe.ReadExactlyAsync(body, ct);
        return body;
    }

    private static async Task WriteResponseAsync(PipeStream pipe, long id, int value, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "response", v = 1, id, ok = true, result = new { value }
        });
        var header = BitConverter.GetBytes((uint)json.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(header);
        await pipe.WriteAsync(header, ct);
        await pipe.WriteAsync(json, ct);
        await pipe.FlushAsync(ct);
    }

    [Fact]
    public async Task ConcurrentResponses_AreRoutedById_WhenReturnedOutOfOrder()
    {
        var name = PipeName("route");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new IpcClient($@"\\.\pipe\{name}");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connect = server.WaitForConnectionAsync(cts.Token);
        var slow = client.RequestAsync("slow", null, cts.Token);
        var fast = client.RequestAsync("fast", null, cts.Token);
        await connect;

        using var first = JsonDocument.Parse(await ReadFrameAsync(server, cts.Token));
        using var second = JsonDocument.Parse(await ReadFrameAsync(server, cts.Token));
        var requests = new[] { first.RootElement, second.RootElement }
            .ToDictionary(x => x.GetProperty("method").GetString()!, x => x.GetProperty("id").GetInt64());
        await WriteResponseAsync(server, requests["fast"], 2, cts.Token);
        await WriteResponseAsync(server, requests["slow"], 1, cts.Token);

        Assert.Equal(2, (await fast).GetProperty("value").GetInt32());
        Assert.Equal(1, (await slow).GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task CanceledRequest_RemovesPending_AndLaterRequestsStillWork()
    {
        var name = PipeName("cancel");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new IpcClient($@"\\.\pipe\{name}");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connect = server.WaitForConnectionAsync(cts.Token);
        using var cancel = new CancellationTokenSource();
        var canceled = client.RequestAsync("cancel", null, cancel.Token);
        await connect;
        using var first = JsonDocument.Parse(await ReadFrameAsync(server, cts.Token));
        var canceledId = first.RootElement.GetProperty("id").GetInt64();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        var next = client.RequestAsync("next", null, cts.Token);
        using var second = JsonDocument.Parse(await ReadFrameAsync(server, cts.Token));
        var nextId = second.RootElement.GetProperty("id").GetInt64();
        Assert.NotEqual(canceledId, nextId);
        // 迟到响应应被忽略，不影响后续请求。
        await WriteResponseAsync(server, canceledId, 99, cts.Token);
        await WriteResponseAsync(server, nextId, 7, cts.Token);
        Assert.Equal(7, (await next).GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task Disconnect_FailsAllPendingRequests()
    {
        var name = PipeName("disconnect");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new IpcClient($@"\\.\pipe\{name}");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connect = server.WaitForConnectionAsync(cts.Token);
        var tasks = Enumerable.Range(0, 8).Select(_ => client.RequestAsync("wait", null, cts.Token)).ToArray();
        await connect;
        for (var i = 0; i < tasks.Length; i++) _ = await ReadFrameAsync(server, cts.Token);
        server.Dispose();
        var results = await Task.WhenAll(tasks.Select(async t => await Record.ExceptionAsync(() => t)));
        Assert.All(results, ex => Assert.IsType<IpcException>(ex));
    }
}