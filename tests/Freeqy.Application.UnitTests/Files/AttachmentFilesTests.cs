using System.Text;
using Freeqy.Application.Abstractions.Storage;
using Freeqy.Domain.Files;

namespace Freeqy.Application.UnitTests.Files;

public class AttachmentFilesTests
{
    private static readonly byte[] Pdf = "%PDF-1.7\n"u8.ToArray();
    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];
    private static readonly byte[] Exe = "MZ\x90\x00\x03\x00\x00\x00"u8.ToArray();

    private static Task<string?> Detect(byte[] bytes, string name) => AttachmentFiles.DetectContentTypeAsync(new MemoryStream(bytes), name);

    [Theory]
    [InlineData("report.pdf", "application/pdf")]
    [InlineData("REPORT.PDF", "application/pdf")]
    public async Task A_pdf_is_detected_from_its_bytes(string name, string expected) =>
        (await Detect(Pdf, name)).ShouldBe(expected);

    [Theory]
    [InlineData("srs.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("budget.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("demo.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation")]
    [InlineData("code.zip", "application/zip")]
    public async Task Office_files_and_zips_share_the_zip_signature(string name, string expected) =>
        (await Detect(Zip, name)).ShouldBe(expected);

    [Fact]
    public async Task Images_are_accepted() => (await Detect(Png, "screen.png")).ShouldBe("image/png");

    [Fact]
    public async Task A_gif_is_accepted() => (await Detect("GIF89a\x01\x00"u8.ToArray(), "anim.gif")).ShouldBe("image/gif");

    [Theory]
    [InlineData("virus.pdf")]
    [InlineData("virus.docx")]
    [InlineData("virus.png")]
    public async Task A_renamed_executable_is_refused(string name) => (await Detect(Exe, name)).ShouldBeNull();

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("script.js")]
    [InlineData("noextension")]
    public async Task Other_extensions_are_refused(string name) => (await Detect(Pdf, name)).ShouldBeNull();

    [Fact]
    public async Task A_png_named_pdf_is_refused() => (await Detect(Png, "fake.pdf")).ShouldBeNull();

    [Fact]
    public async Task Utf8_text_is_accepted_including_arabic()
    {
        (await Detect(Encoding.UTF8.GetBytes("# Notes\nملاحظات المشروع"), "notes.md")).ShouldBe("text/markdown");
        (await Detect("plain"u8.ToArray(), "readme.txt")).ShouldBe("text/plain");
    }

    [Fact]
    public async Task Binary_named_txt_is_refused()
    {
        (await Detect([0x41, 0x00, 0x42], "data.txt")).ShouldBeNull();
        (await Detect([0xC3, 0x28], "bad.txt")).ShouldBeNull();
        (await Detect([], "empty.txt")).ShouldBeNull();
    }

    [Fact]
    public async Task A_long_text_cut_inside_a_character_is_still_text()
    {
        // 8 KB sample boundary falls in the middle of a two-byte Arabic letter
        var text = Encoding.UTF8.GetBytes("a" + new string('م', 6000));
        (await Detect(text, "long.txt")).ShouldBe("text/plain");
    }

    [Fact]
    public async Task Detection_leaves_the_stream_at_the_start()
    {
        var stream = new MemoryStream(Pdf);
        await AttachmentFiles.DetectContentTypeAsync(stream, "a.pdf");
        stream.Position.ShouldBe(0);
    }

    [Theory]
    [InlineData("C:\\Users\\me\\Desktop\\srs.pdf", "srs.pdf")]
    [InlineData("../../etc/passwd.txt", "passwd.txt")]
    [InlineData("  report.pdf  ", "report.pdf")]
    [InlineData("tab\there.pdf", "tabhere.pdf")]
    public void File_names_lose_their_path(string raw, string expected) =>
        AttachmentFiles.CleanFileName(raw).ShouldBe(expected);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("folder/")]
    [InlineData("..")]
    public void Empty_names_are_refused(string raw) => AttachmentFiles.CleanFileName(raw).ShouldBeNull();

    [Fact]
    public void Long_names_are_cut_but_keep_the_extension()
    {
        var name = AttachmentFiles.CleanFileName(new string('a', 400) + ".pdf")!;
        name.Length.ShouldBe(FileLimits.FileNameMaxLength);
        name.ShouldEndWith(".pdf");
    }
}
