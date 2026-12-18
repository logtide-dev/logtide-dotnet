namespace LogTide.SDK.Tracing;

/// <summary>
/// Switch set by the OpenTelemetry preset (<c>LogTide.SDK.OpenTelemetry</c>). While enabled, the ASP.NET Core
/// middleware does not start its own server span: the request's <see cref="System.Diagnostics.Activity"/>
/// is the server span, and logs, response headers and exceptions use it.
/// </summary>
public static class OpenTelemetryBridge
{
    private static volatile bool _enabled;

    /// <summary>True when an OpenTelemetry tracer provider exports spans to LogTide.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }
}
