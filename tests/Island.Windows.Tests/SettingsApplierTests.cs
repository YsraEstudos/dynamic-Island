using Island.App.Composition;
using Island.Core.Abstractions;
using Island.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Island.Windows.Tests;

public sealed class SettingsApplierTests
{
    private sealed class FlakyStore : ISettingsStore
    {
        public bool Fail { get; set; }
        public Action? OnSave { get; set; }
        public int Saves { get; private set; }
        public IslandSettings Load() => new();
        public void Save(IslandSettings settings)
        {
            OnSave?.Invoke();
            if (Fail) throw new IOException("disk unavailable");
            Saves++;
        }
    }

    private static (SettingsApplier Applier, SettingsHolder Holder, FlakyStore Store) Create()
    {
        var holder = new SettingsHolder(new IslandSettings());
        var store = new FlakyStore();
        return (new SettingsApplier(holder, store, NullLogger<SettingsApplier>.Instance), holder, store);
    }

    [Fact]
    public void Failed_save_keeps_values_applied_but_is_not_reported_as_saved()
    {
        var (applier, holder, store) = Create();
        store.Fail = true;
        int saved = 0, applied = 0;
        var failures = new List<Exception>();
        applier.Saved = () => saved++;
        applier.Applied = () => applied++;
        applier.SaveFailed = failures.Add;

        var changed = holder.Current with { Minimized = !holder.Current.Minimized };
        applier.Apply(changed);

        Assert.Same(changed, holder.Current);
        Assert.Equal(1, applied);
        Assert.Equal(0, saved);
        Assert.Single(failures);
        Assert.True(applier.IsSaveFailing);
    }

    [Fact]
    public void Repeated_failures_report_once_and_a_later_success_recovers()
    {
        var (applier, holder, store) = Create();
        store.Fail = true;
        int saved = 0, failures = 0;
        applier.Saved = () => saved++;
        applier.SaveFailed = _ => failures++;

        applier.Apply(holder.Current);
        applier.Apply(holder.Current);
        Assert.Equal(1, failures);

        store.Fail = false;
        applier.Apply(holder.Current);
        Assert.Equal(1, saved);
        Assert.False(applier.IsSaveFailing);

        store.Fail = true;
        applier.Apply(holder.Current);
        Assert.Equal(2, failures);
    }

    [Fact]
    public void Saving_callback_runs_before_store_write_and_saved_after()
    {
        var (applier, holder, store) = Create();
        var order = new List<string>();
        applier.Saving = () => order.Add("saving");
        store.OnSave = () => order.Add("save");
        applier.Saved = () => order.Add("saved");

        applier.Apply(holder.Current);

        Assert.Equal(["saving", "save", "saved"], order);
    }
}
