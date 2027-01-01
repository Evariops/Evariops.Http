namespace Evariops.Http.Tests;

/// <summary>Files that are written and replaced while others read them. Windows lets nobody do so at the very moment that somebody has one open: whoever does, tries again.</summary>
internal static class Disk
{
    public static void Write(string path, string text) => UntilDone(() => File.WriteAllText(path, text));

    /// <summary>Puts a file in the place of another.</summary>
    public static void Move(string from, string to) => UntilDone(() => File.Move(from, to, overwrite: true));

    private static void UntilDone(Action does)
    {
        for (long end = Environment.TickCount64 + 20_000; ; Thread.Sleep(1))
        {
            try
            {
                does();
                return;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && Environment.TickCount64 < end && e is (IOException or UnauthorizedAccessException))
            {
            }
        }
    }
}
