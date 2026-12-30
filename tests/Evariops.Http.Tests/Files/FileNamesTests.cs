using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>What a client asks for is a name below the directory or is nothing, on either system: those of Windows are tried on Linux too.</summary>
public sealed class FileNamesTests
{
    private static string? Read(string asked, bool isOfWindows)
    {
        Span<byte> into = stackalloc byte[FileNames.Most];
        return FileNames.TryRead(Encoding.UTF8.GetBytes(asked), into, isOfWindows, out int length) ? Encoding.UTF8.GetString(into[..length]) : null;
    }

    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("a/b/c.txt", "a/b/c.txt")]
    [InlineData("a%20b/%C3%A9t%C3%A9.txt", "a b/été.txt")]
    [InlineData(".hidden", ".hidden")]
    [InlineData("...", "...")]
    [InlineData("a:b", "a:b")]
    [InlineData("", null)]
    [InlineData("/a", null)]
    [InlineData("a/", null)]
    [InlineData("a//b", null)]
    [InlineData(".", null)]
    [InlineData("a/../b", null)]
    [InlineData("%2e%2e/b", null)]
    [InlineData("a%2Fb", null)]
    [InlineData("a%5Cb", null)]
    [InlineData("..%5Cb", null)]
    [InlineData("a%00b", null)]
    public void A_name_stays_below(string asked, string? expected) => Assert.Equal(expected, Read(asked, isOfWindows: false));

    /// <summary>There a name has more that it cannot have, and a colon leads to what a file has beside its bytes. What the system takes as it is written has its own separators.</summary>
    [Theory]
    [InlineData("a.txt", "a.txt")]
    [InlineData("a/b/c.txt", @"a\b\c.txt")]
    [InlineData("a%20b/%C3%A9t%C3%A9.txt", @"a b\été.txt")]
    [InlineData("a.txt.", "a.txt.")] // a name of its own, which no file has but by the same way
    [InlineData("a.txt%20", "a.txt ")]
    [InlineData("NUL", "NUL")]
    [InlineData("a.txt::$DATA", null)]
    [InlineData("a.txt%3A%3A$DATA", null)]
    [InlineData("a.txt:other", null)]
    [InlineData("C:/Windows/win.ini", null)]
    [InlineData("..%5C..%5CWindows", null)]
    [InlineData("a/..%5C..%5Cb", null)]
    [InlineData("a/../b", null)]
    [InlineData("a//b", null)]
    [InlineData("*", null)]
    [InlineData("a%3F", null)]
    [InlineData("a%22b", null)]
    [InlineData("%3Ca%3E", null)]
    [InlineData("a%7Cb", null)]
    [InlineData("a%09b", null)]
    [InlineData("a%1Fb", null)]
    public void A_name_of_Windows_does_too(string asked, string? expected) => Assert.Equal(expected, Read(asked, isOfWindows: true));

    [Theory]
    [InlineData(@"C:\site", @"\\?\C:\site")]
    [InlineData(@"C:\", @"\\?\C:\")]
    [InlineData(@"\\server\share\site", @"\\?\UNC\server\share\site")]
    [InlineData(@"\\?\C:\site", @"\\?\C:\site")]
    [InlineData(@"\\.\C:\site", @"\\.\C:\site")]
    public void Windows_takes_a_path_as_it_is(string path, string expected) => Assert.Equal(expected, FileNames.AsItIs(path));

    /// <summary>As many ways to write a name as two to the power of its letters: a file is not to be kept once for each.</summary>
    [Theory]
    [InlineData("/Site/Page-1.html", "/sITE/pAGE-1.HTML", true)]
    [InlineData("/site/a", "/site/a", true)]
    [InlineData("/site/a", "/site/b", false)]
    [InlineData("/site/a", "/site/ab", false)]
    [InlineData("/site/[", "/site/{", false)] // a letter apart, and no letters
    [InlineData("/site/@", "/site/`", false)]
    public void On_Windows_a_name_is_the_same_in_capitals(string one, string other, bool areSame)
    {
        byte[] first = Encoding.UTF8.GetBytes(one), second = Encoding.UTF8.GetBytes(other);
        Assert.Equal(areSame, FileNames.AreSame(first, second, isOfWindows: true));
        Assert.Equal(areSame, FileNames.HashOf(first, isOfWindows: true) == FileNames.HashOf(second, isOfWindows: true));
        Assert.Equal(one == other, FileNames.AreSame(first, second, isOfWindows: false));
        Assert.Equal(one == other, FileNames.HashOf(first, isOfWindows: false) == FileNames.HashOf(second, isOfWindows: false));
    }

    [Fact]
    public void A_path_may_be_longer_than_what_is_kept_at_hand()
    {
        byte[] path = Encoding.ASCII.GetBytes(new string('A', 5000)), lower = Encoding.ASCII.GetBytes(new string('a', 5000));
        Assert.Equal(FileNames.HashOf(path, isOfWindows: true), FileNames.HashOf(lower, isOfWindows: true));
    }
}
