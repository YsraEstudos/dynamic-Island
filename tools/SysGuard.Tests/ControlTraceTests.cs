using System.Globalization;
using System.Text.Json;
using SysGuard.Connect;

namespace SysGuard.Tests;

public sealed class ControlTraceTests
{
    [Fact]
    public void Trace_line_is_valid_json_with_invariant_numbers()
    {
        string dir = Path.Combine(Path.GetTempPath(), "sysguard-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "control-trace.log");
        var previous = Thread.CurrentThread.CurrentCulture;
        ControlTrace.PathOverride = path;
        try
        {
            // Cultura com vírgula decimal: o número tem que sair com ponto (JSON invariante).
            Thread.CurrentThread.CurrentCulture = new CultureInfo("pt-BR");
            ControlTrace.AppendLine(ControlTrace.BuildLine("suppress-sample",
                [("remoteX", (object?)0.5), ("state", (object?)"Remote"), ("n", (object?)42), ("ok", (object?)true)]));
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
            ControlTrace.PathOverride = null;
        }

        try
        {
            string text = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(text.Trim());
            Assert.Equal("suppress-sample", doc.RootElement.GetProperty("ev").GetString());
            Assert.Equal(0.5, doc.RootElement.GetProperty("remoteX").GetDouble());
            Assert.Equal(42, doc.RootElement.GetProperty("n").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("ts").GetString()));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
