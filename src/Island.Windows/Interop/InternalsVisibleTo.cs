using System.Runtime.CompilerServices;

// Lets the test projects reach internal helpers (ClipboardImageConverter, NativeMethods).
[assembly: InternalsVisibleTo("Island.Windows.Tests")]
[assembly: InternalsVisibleTo("Island.App.Tests")]
