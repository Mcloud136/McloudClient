using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace McloudClient.Core;

/// <summary>
/// 内核 IPC 客户端：命名管道 + u32 BE 长度前缀 + JSON 帧。
/// 单连接按请求 id 多路复用；唯一写锁保证帧完整，后台唯一 reader 分发响应。
/// </summary>
public sealed class IpcClient : IDisposable
{
    private const int MaxFrame = 1024 * 1024;
    private const int MaxInFlight = 64;
    private const ushort Version = 1;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);

    private readonly string _pipeName;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _inFlight = new(MaxInFlight, MaxInFlight);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly object _sync = new();
    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private long _nextId;
    private bool _disposed;

    public IpcClient(string pipeName) => _pipeName = pipeName;

    /// <summary>发送请求并等待响应，返回 result JSON。</summary>
    public async Task<JsonElement> RequestAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        var paramsJson = JsonSerializer.Serialize(parameters ?? new { });
        return await RequestRawAsync(method, paramsJson, ct);
    }

    /// <summary>发送请求（params 为原始 JSON 字符串，避免大对象二次序列化）。</summary>
    public async Task<JsonElement> RequestRawAsync(string method, string paramsJson, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var timeoutCts = new CancellationTokenSource(RequestTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var token = linkedCts.Token;
        await _inFlight.WaitAsync(token);
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        await using var registration = token.Register(() => completion.TrySetCanceled(token)).ConfigureAwait(false);

        try
        {
            var pipe = await EnsureConnectedAsync(token);
            var json = Encoding.UTF8.GetBytes(
                $"{{\"type\":\"request\",\"v\":{Version},\"id\":{id},\"method\":{JsonSerializer.Serialize(method)},\"params\":{paramsJson}}}");
            await WriteFrameAsync(pipe, json, token);
            return await completion.Task;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new IpcException($"IPC 请求超时（{RequestTimeout.TotalSeconds:F0}s）: {method}");
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _inFlight.Release();
        }
    }

    private async Task<NamedPipeClientStream> EnsureConnectedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_sync)
        {
            if (_pipe is { IsConnected: true } && _readerTask is { IsCompleted: false })
                return _pipe;
        }

        await _connectLock.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lock (_sync)
            {
                if (_pipe is { IsConnected: true } && _readerTask is { IsCompleted: false })
                    return _pipe;
            }

            await StopReaderAsync();
            var name = _pipeName.Replace(@"\\.\pipe\", "");
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                // 连接超时独立于请求超时：内核由 GUI 自动拉起，就绪后应快速接受连接。
                await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, ct);
                var readerCts = new CancellationTokenSource();
                var readerTask = ReadResponsesAsync(pipe, readerCts.Token);
                lock (_sync)
                {
                    _pipe = pipe;
                    _readerCts = readerCts;
                    _readerTask = readerTask;
                }
                return pipe;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                pipe.Dispose();
                throw new IpcException("内核未运行或无响应，请重启客户端");
            }
            catch (TimeoutException)
            {
                pipe.Dispose();
                throw new IpcException("内核未运行或无响应，请重启客户端");
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
        finally { _connectLock.Release(); }
    }

    private async Task WriteFrameAsync(NamedPipeClientStream pipe, byte[] body, CancellationToken ct)
    {
        if (body.Length > MaxFrame) throw new IpcException("frame too large");
        var header = BitConverter.GetBytes((uint)body.Length);
        if (BitConverter.IsLittleEndian) Array.Reverse(header);

        await _writeLock.WaitAsync(ct);
        try
        {
            await pipe.WriteAsync(header, ct);
            await pipe.WriteAsync(body, ct);
            await pipe.FlushAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    private async Task ReadResponsesAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var body = await ReadFrameAsync(pipe, ct);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var type = root.GetProperty("type").GetString();
                if (type == "event") continue;
                if (type != "response") throw new IpcException($"unexpected IPC message type: {type}");

                var id = root.GetProperty("id").GetInt64();
                if (!_pending.TryGetValue(id, out var completion)) continue;
                if (root.GetProperty("ok").GetBoolean())
                    completion.TrySetResult(root.GetProperty("result").Clone());
                else
                {
                    var error = root.TryGetProperty("error", out var e)
                        ? e.GetProperty("message").GetString() : "unknown error";
                    completion.TrySetException(new IpcException(error ?? "unknown error"));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { failure = ex; }
        finally { FailPending(failure ?? new IpcException("pipe closed")); }
    }

    private static async Task<byte[]> ReadFrameAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        var header = new byte[4];
        await ReadExactAsync(pipe, header, ct);
        if (BitConverter.IsLittleEndian) Array.Reverse(header);
        var len = BitConverter.ToUInt32(header);
        if (len > MaxFrame) throw new IpcException($"frame too large: {len}");
        var body = new byte[len];
        await ReadExactAsync(pipe, body, ct);
        return body;
    }

    private static async Task ReadExactAsync(NamedPipeClientStream pipe, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(offset), ct);
            if (read == 0) throw new IpcException("pipe closed");
            offset += read;
        }
    }

    private void FailPending(Exception error)
    {
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var completion))
                completion.TrySetException(error);
    }

    private async Task StopReaderAsync()
    {
        NamedPipeClientStream? pipe;
        CancellationTokenSource? readerCts;
        Task? readerTask;
        lock (_sync)
        {
            pipe = _pipe;
            readerCts = _readerCts;
            readerTask = _readerTask;
            _pipe = null;
            _readerCts = null;
            _readerTask = null;
        }
        if (readerCts != null) await readerCts.CancelAsync();
        pipe?.Dispose();
        if (readerTask != null)
        {
            try { await readerTask; }
            catch (Exception ex) when (ex is IpcException or IOException or ObjectDisposedException or OperationCanceledException) { }
        }
        readerCts?.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _readerCts?.Cancel();
            _pipe?.Dispose();
        }
        FailPending(new ObjectDisposedException(nameof(IpcClient)));
        _connectLock.Dispose();
        _writeLock.Dispose();
        _inFlight.Dispose();
    }
}

public sealed class IpcException(string message) : Exception(message);