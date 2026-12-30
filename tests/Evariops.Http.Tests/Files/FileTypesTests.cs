using System.Text;
using Evariops.Http.Files;

namespace Evariops.Http.Tests.Files;

/// <summary>What a browser is told that a file is.</summary>
public sealed class FileTypesTests
{
    [Theory]
    [InlineData("/www/index.html", "text/html; charset=utf-8")]
    [InlineData("/www/app.js", "text/javascript")]
    [InlineData("/www/app.min.mjs", "text/javascript")]
    [InlineData("/www/app.wasm", "application/wasm")] // by another name, a browser does not compile it as it comes
    [InlineData("/www/site.webmanifest", "application/manifest+json")]
    [InlineData("/www/film.mp4", "video/mp4")]
    [InlineData("/www/doc.pdf", "application/pdf")]
    [InlineData("/www/PHOTO.JPG", "image/jpeg")]
    [InlineData("/www/a.WoFf2", "font/woff2")]
    [InlineData("/www/.html", "text/html; charset=utf-8")]
    [InlineData("a.css", "text/css")]
    [InlineData("/www/app.js.br", "application/octet-stream")] // who asks for the variant by its name wants its bytes
    [InlineData("/www/a.unknown", "application/octet-stream")]
    [InlineData("/www/a.longerthananyofthem", "application/octet-stream")]
    [InlineData("/www/a.", "application/octet-stream")]
    [InlineData("/www/html", "application/octet-stream")]
    [InlineData("/www/a.js/file", "application/octet-stream")]
    [InlineData("/www/a.é", "application/octet-stream")]
    [InlineData("html", "application/octet-stream")]
    [InlineData("", "application/octet-stream")]
    public void A_file_is_what_its_name_ends_with(string path, string type) => Assert.Equal(type, Encoding.ASCII.GetString(FileTypes.Of(Encoding.UTF8.GetBytes(path))));
}
