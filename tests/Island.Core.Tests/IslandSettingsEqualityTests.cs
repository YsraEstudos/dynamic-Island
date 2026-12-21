using System.Reflection;
using Island.Core.Configuration;
using Island.Core.Pomodoro;

namespace Island.Core.Tests;

/// <summary>
/// Pins the hand-written value equality: every public settable property must change Equals when its value
/// changes, so a new setting cannot silently fall out of comparison (notifications, save deduplication, and
/// scheduler reapplication all depend on it).
/// </summary>
public sealed class IslandSettingsEqualityTests
{
    [Fact]
    public void Every_public_setting_changes_value_equality()
    {
        var defaults = new IslandSettings();
        var properties = typeof(IslandSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.SetMethod is not null)
            .ToArray();

        Assert.NotEmpty(properties);
        foreach (PropertyInfo property in properties)
        {
            object? changed = DifferentValue(property);
            var modified = new IslandSettings();
            property.SetValue(modified, changed);

            Assert.False(defaults.Equals(modified), $"IslandSettings.Equals ignores {property.Name}");
        }
    }

    private static object? DifferentValue(PropertyInfo property)
    {
        object? current = property.GetValue(new IslandSettings());
        Type type = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
        if (type == typeof(int)) return (int)current! + 1;
        if (type == typeof(double)) return (double)current! + 1;
        if (type == typeof(bool)) return !(bool)current!;
        if (type == typeof(string)) return string.IsNullOrEmpty((string?)current) ? "changed" : (string)current! + "-changed";
        if (type.IsEnum)
        {
            Array values = Enum.GetValues(type);
            object? first = values.GetValue(0);
            return Equals(current, first) && values.Length > 1 ? values.GetValue(1) : first;
        }
        if (type == typeof(IReadOnlyList<string>)) return new[] { "changed-widget" };
        if (type == typeof(IReadOnlyList<int>)) return new[] { 7 };
        if (type == typeof(IReadOnlyList<PomodoroProfile>))
            return new[] { new PomodoroProfile { Id = "changed", Name = "Mudado" } };
        throw new InvalidOperationException($"No distinct-value generator for {property.Name} ({property.PropertyType}).");
    }
}
