using System.Diagnostics;
using Island.App.Diagnostics;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Island.Windows.Tests;

public sealed class SerilogTraceListenerTests
{
    private sealed class Collector : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void Trace_errors_and_warnings_reach_the_log_with_their_level_and_text()
    {
        var sink = new Collector();
        using Logger logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger();
        using var listener = new SerilogTraceListener(logger);

        // What Trace.TraceError("...: {0}", ex) hands every listener.
        listener.TraceEvent(null, "DynamicIsland", TraceEventType.Error, 0, "Could not save the Angry session: {0}", "disk full");
        listener.TraceEvent(null, "DynamicIsland", TraceEventType.Warning, 0, "FCM key could not be protected");

        Assert.Collection(sink.Events,
            e =>
            {
                Assert.Equal(LogEventLevel.Error, e.Level);
                Assert.Contains("Could not save the Angry session: disk full", e.RenderMessage());
            },
            e =>
            {
                Assert.Equal(LogEventLevel.Warning, e.Level);
                Assert.Contains("FCM key could not be protected", e.RenderMessage());
            });
    }
}
