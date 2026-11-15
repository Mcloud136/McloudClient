using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace McloudClient.Core;

/// <summary>
/// 内核 IPC 客户端：命名管道 + u32 BE 长度前缀 + JSON 帧。
/// 协议对齐 Rust client-core/src/protocol.rs（VERSION=1, MAX_FRAME=1MiB）。
/// </summary>
public sealed class IpcClient : IDisposable
{
    private const int MaxFrame = 1024 * 1024;
    private const ushort Version = 1;
    private readonly string _pipeName;
    private NamedPipeClientStream? _pipe;
    private long _nextId;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public IpcClient(string pipeName)
    {
        _pipeName = pipeName;
    }

    /// <summary>发送请求并等待响应，返回 result JSON。</summary>
    public async Task<JsonElement> RequestAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        var paramsJson = JsonSerializer.Serialize(parameters ?? new { });
        return await RequestRawAsync(method, paramsJson, ct);
    }

    /// <summary>发送请求（params 为原始 JSON 字符串，避免大对象二次序列化）。</summary>
    public async Task<JsonElement> RequestRawAsync(string method, string paramsJson, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await EnsureConnectedAsync(ct);
            var id = Interlocked.Increment(ref _nextId);
            var json = Encoding.UTF8.GetBytes(
                $"{{\"type\":\"request\",\"v\":{Version},\"id\":{id},\"method\":\"{method}\",\"params\":{paramsJson}}}");
            await WriteFrameAsync(json, ct);
            var response = await ReadFrameAsync(ct);
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;
            if (root.GetProperty("ok").GetBoolean())
            {
                return root.GetProperty("result").Clone();
            }
            var error = root.TryGetProperty("error", out var e) ? e.GetProperty("message").GetString() : "unknown error";
            throw new IpcException(error ?? "unknown error");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_pipe is { IsConnected: true }) return;
        _pipe?.Dispose();
        // 管道名去掉 \\.\pipe\ 前缀（NamedPipeClientStream 只需要名称）
        var name = _pipeName.Replace(@"\\.\pipe\", "");
        _pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await _pipe.ConnectAsync(3000, ct);
    }

    private async Task WriteFrameAsync(byte[] body, CancellationToken ct)
    {
        if (body.Length > MaxFrame) throw new IpcException("frame too large");
        var header = BitConverter.GetBytes((uint)body.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(header);
        await _pipe!.WriteAsync(header, ct);
        await _pipe.WriteAsync(body, ct);
        await _pipe.FlushAsync(ct);
    }

    private async Task<byte[]> ReadFrameAsync(CancellationToken ct)
    {
        var header = new byte[4];
        await ReadExactAsync(header, ct);
        if (BitConverter.IsLittleEndian) Array.Reverse(header);
        var len = BitConverter.ToUInt32(header);
        if (len > MaxFrame) throw new IpcException($"frame too large: {len}");
        var body = new byte[len];
        await ReadExactAsync(body, ct);
        return body;
    }

    private async Task ReadExactAsync(byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await _pipe!.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) throw new IpcException("pipe closed");
            offset += read;
        }
    }

    public void Dispose()
    {
        _pipe?.Dispose();
        _lock.Dispose();
    }
}

public sealed class IpcException(string message) : Exception(message);