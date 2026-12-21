using Island.Core.Budgets;

namespace Island.Core.Tests;

public sealed class CorePurityTests
{
    private static readonly string[] ForbiddenAssemblies =
    [
        "PresentationFramework",
        "PresentationCore",
        "WindowsBase",
        "System.Xaml",
        "System.Windows.Forms",
        "WindowsFormsIntegration",
        "System.Drawing",
        "System.Drawing.Common"
    ];

    private static readonly string[] ForbiddenPrefixes =
    [
        "Presentation",
        "WindowsForms",
        "UIAutomation",
        "System.Windows.Forms",
        "System.Drawing",
        "System.Windows"
    ];

    private static readonly string[] AllowedPrefixes =
    [
        "System",
        "Microsoft.CSharp",
        "netstandard",
        "mscorlib",
        "ImageMagick",
        "Magick.NET",
        "PdfSharp"
    ];

    [Fact]
    public void Core_does_not_reference_wpf_or_winforms_assemblies()
    {
        string[] references = GetCoreReferences();

        Assert.DoesNotContain(references, name => ForbiddenAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain(references, name => ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Core_only_references_the_bcl_and_direct_package_dependencies()
    {
        string[] references = GetCoreReferences();

        string[] unexpected = references
            .Where(name => !AllowedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(unexpected);
    }

    private static string[] GetCoreReferences() =>
        typeof(BudgetBook).Assembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name ?? string.Empty)
            .ToArray();
}
