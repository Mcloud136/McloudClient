using System.Text.Json;
using System.Text.Json.Serialization;

namespace McloudClient.Core;

// IPC 契约 DTO（对齐 Rust contract.rs）

public record NodeView(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("health_ms")] int? HealthMs,
    [property: JsonPropertyName("tcp_rtt_ms")] double? TcpRttMs,
    [property: JsonPropertyName("tcp_ok")] bool? TcpOk,
    [property: JsonPropertyName("tcp_error")] string? TcpError,
    [property: JsonPropertyName("node_id")] ulong NodeId = 0,
    [property: JsonPropertyName("ech_status")] string? EchStatus = null);

public record NodeGroupView(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("selected")] string Selected,
    [property: JsonPropertyName("members")] List<string> Members);

public record NodesSnapshot(
    [property: JsonPropertyName("groups")] List<NodeGroupView> Groups,
    [property: JsonPropertyName("nodes")] List<NodeView> Nodes);

public record ProbeNodesResult(
    [property: JsonPropertyName("results")] List<NodeProbeOutcome> Results);

public record NodeProbeOutcome(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("reachable")] bool Reachable,
    [property: JsonPropertyName("rtt_ms")] double? RttMs,
    [property: JsonPropertyName("error_code")] string? ErrorCode);

public record SelectNodeResult(
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("selected")] string Selected);

public record LogTailResult(
    [property: JsonPropertyName("lines")] List<string> Lines);

public record MetricsView(
    [property: JsonPropertyName("uptime_s")] long UptimeS,
    [property: JsonPropertyName("rules")] int Rules,
    [property: JsonPropertyName("connections_active")] long Active,
    [property: JsonPropertyName("connections_total")] long Total,
    [property: JsonPropertyName("bytes_up")] long BytesUp,
    [property: JsonPropertyName("bytes_down")] long BytesDown);

public record DnsDiagnostics(
    [property: JsonPropertyName("server_enabled")] bool ServerEnabled,
    [property: JsonPropertyName("resolver_route")] string ResolverRoute,
    [property: JsonPropertyName("fakeip_entries")] long FakeipEntries);

public record CrashDiagnostics(
    [property: JsonPropertyName("panic_count")] int PanicCount,
    [property: JsonPropertyName("last_panic")] string? LastPanic);

public record LogDiagnostics(
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("size_bytes")] long? SizeBytes);

public record DiagnosticsView(
    [property: JsonPropertyName("uptime_s")] long UptimeS,
    [property: JsonPropertyName("rules")] int Rules,
    [property: JsonPropertyName("connections_active")] long Active,
    [property: JsonPropertyName("connections_total")] long Total,
    [property: JsonPropertyName("bytes_up")] long BytesUp,
    [property: JsonPropertyName("bytes_down")] long BytesDown,
    [property: JsonPropertyName("dns")] DnsDiagnostics Dns,
    [property: JsonPropertyName("crash")] CrashDiagnostics Crash,
    [property: JsonPropertyName("log")] LogDiagnostics Log);