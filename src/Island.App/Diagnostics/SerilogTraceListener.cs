using System.Diagnostics;
using System.Globalization;
using Serilog;
using Serilog.Events;

namespace Island.App.Diagnostics;

/// <summary>
/// Sends <see cref="Trace"/> output to the app log. Core and Windows code that has no logger reports failures through
/// <c>Trace.TraceError</c>/<c>TraceWarning</c>; without a listener those messages went nowhere in the published build.
/// </summary>
public sealed class SerilogTraceListener(ILogger logger) : TraceListener
{
    /// <summary>Installs the listener once, replacing the default debugger-only output.</summary>
    public static void Install(ILogger logger)
    {
        if (Trace.Listeners.OfType<SerilogTraceListener>().Any()) return;
        Trace.Listeners.Add(new SerilogTraceListener(logger));
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message) =>
        Emit(eventType, message ?? "");

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id,
        string? format, params object?[]? args) =>
        Emit(eventType, args is { Length: > 0 } && format is not null
            ? string.Format(CultureInfo.InvariantCulture, format, args)
            : format ?? "");

    public override void Write(string? message) => Emit(TraceEventType.Information, message ?? "");

    public override void WriteLine(string? message) => Emit(TraceEventType.Information, message ?? "");

    private void Emit(TraceEventType type, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        LogEventLevel level = type switch
        {
            TraceEventType.Critical => LogEventLevel.Fatal,
            TraceEventType.Error => LogEventLevel.Error,
            TraceEventType.Warning => LogEventLevel.Warning,
            TraceEventType.Verbose => LogEventLevel.Debug,
            _ => LogEventLevel.Information,
        };
        logger.Write(level, "[Trace] {Message}", message);
    }
}
