using LogTide.SDK.Breadcrumbs;
using LogTide.SDK.Core;
using LogTide.SDK.Enums;
using LogTide.SDK.Models;
using LogTide.SDK.Tracing;

namespace LogTide.SDK.AI.Tests;

/// <summary>A client whose span methods always throw.</summary>
public sealed class BrokenClient : ILogTideClient
{
    public Span StartSpan(string name, string? parentSpanId = null) => throw new InvalidOperationException("broken");
    public Span StartSpan(string name, SpanOptions options) => throw new InvalidOperationException("broken");
    public void FinishSpan(Span span, SpanStatus status = SpanStatus.Ok) => throw new InvalidOperationException("broken");
    public void Log(LogEntry entry) { }
    public void Debug(string service, string message, Dictionary<string, object?>? metadata = null) { }
    public void Info(string service, string message, Dictionary<string, object?>? metadata = null) { }
    public void Warn(string service, string message, Dictionary<string, object?>? metadata = null) { }
    public void Error(string service, string message, Dictionary<string, object?>? metadata = null) { }
    public void Error(string service, string message, Exception exception) { }
    public void Critical(string service, string message, Dictionary<string, object?>? metadata = null) { }
    public void Critical(string service, string message, Exception exception) { }
    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void AddBreadcrumb(Breadcrumb breadcrumb) { }
    public ClientMetrics GetMetrics() => new();
    public void ResetMetrics() { }
    public CircuitState GetCircuitBreakerState() => CircuitState.Closed;
    public void Dispose() { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
