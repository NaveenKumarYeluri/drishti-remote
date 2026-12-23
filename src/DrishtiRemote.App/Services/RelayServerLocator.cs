namespace DrishtiRemote.App.Services;

/// <summary>Locates the framework-dependent relay server assembly usable by an installed .NET runtime.</summary>
public static class RelayServerLocator
{
    public const string ServerAssemblyFileName = "DrishtiRemote.Server.dll";
    private const string ServerRelativeDirectory = "src/DrishtiRemote.Server/bin";

    /// <summary>
    /// Looks for the relay server packaged beside the app first (relay\DrishtiRemote.Server.dll, then the app
    /// folder), then walks up the source tree to a local build output for development runs.
    /// </summary>
    public static string? Find() => FindFrom(AppContext.BaseDirectory);

    public static string? FindFrom(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return null;
        }

        try
        {
            var root = Path.GetFullPath(baseDirectory);
            var packaged = Path.Combine(root, "relay", ServerAssemblyFileName);
            if (File.Exists(packaged))
            {
                return packaged;
            }

            var besideApp = Path.Combine(root, ServerAssemblyFileName);
            if (File.Exists(besideApp))
            {
                return besideApp;
            }

            var looksLikeRelease = root.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
            string[] configurations = looksLikeRelease ? ["Release", "Debug"] : ["Debug", "Release"];

            var directory = new DirectoryInfo(root);
            for (var level = 0; level < 8 && directory is not null; level++, directory = directory.Parent)
            {
                foreach (var configuration in configurations)
                {
                    var candidate = Path.Combine(directory.FullName, ServerRelativeDirectory, configuration, "net11.0", ServerAssemblyFileName);
                    if (File.Exists(candidate))
                    {
                        return Path.GetFullPath(candidate);
                    }
                }
            }
        }
        catch
        {
            // Fall through to "not found".
        }

        return null;
    }
}
