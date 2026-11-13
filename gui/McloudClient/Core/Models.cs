using System.Text.Json;
using System.Text.Json.Serialization;

namespace McloudClient.Core;

// IPC 契约 DTO（对齐 Rust contract.rs）

public record NodeView(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("health_ms")] int? HealthMs,
    [property: JsonPropertyName("tcp_rtt_ms")] double? TcpRttMs,
    [property: JsonPropertyName("tcp_ok")] bool? TcpOk,
    [property: JsonPropertyName("tcp_error")] string? TcpError);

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