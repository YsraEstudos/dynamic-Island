using Island.App.Composition;
using Island.App.Widgets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Island.Windows.Tests;

/// <summary>
/// Guards against the app failing to start because a constructor needs something nobody registered
/// (v0.4.12 shipped with QuickNotesWindowManager needing an unregistered Func&lt;bool&gt;).
/// </summary>
public sealed class ServiceRegistrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryRegisteredService_CanBeResolved(bool demo)
    {
        var services = new ServiceCollection();
        ServiceRegistration.Configure(services, demo, NullLoggerFactory.Instance);

        // ValidateOnBuild checks every constructor dependency without creating the WPF objects.
        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.NotNull(provider);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void All_factories_Resolve_WithoutMissingDependencies_OrTouchingUserData(bool demo)
    {
        string dataDir = Path.Combine(Path.GetTempPath(), "island-di-factories-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new ServiceCollection();
            ServiceRegistration.Configure(services, demo, NullLoggerFactory.Instance, dataDir);
            using ServiceProvider provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

            // ValidateOnBuild does not execute ImplementationFactory lambdas; resolving every factory-backed
            // singleton here catches a missing GetRequiredService inside a lambda (the v0.4.12 failure mode).
            // ShelfContext is constructor-injected now, so it is resolved explicitly as well (its dependencies are
            // also checked by ValidateOnBuild). Productions stores point at dataDir instead of %LocalAppData%.
            foreach (ServiceDescriptor descriptor in services.Where(d =>
                         d.ImplementationFactory is not null || d.ServiceType == typeof(ShelfContext)))
            {
                object? resolved = provider.GetRequiredService(descriptor.ServiceType);
                Assert.NotNull(resolved);
            }
        }
        finally
        {
            try { Directory.Delete(dataDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
