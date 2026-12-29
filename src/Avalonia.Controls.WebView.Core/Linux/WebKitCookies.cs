using System.IO;

namespace Avalonia.Controls.Linux;

/// <summary>
/// WebKit keeps cookies only in memory, unless it gets a file for them.
/// </summary>
internal static class WebKitCookies
{
    // WebKitCookiePersistentStorage
    public const int SqliteStorage = 1;

    public static string GetStoragePath(string dataDirectory)
        => Path.Combine(Directory.CreateDirectory(dataDirectory).FullName, "cookies.sqlite");
}
