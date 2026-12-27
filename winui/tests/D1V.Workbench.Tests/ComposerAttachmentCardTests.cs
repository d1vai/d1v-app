using D1V.Core.Composer;
using D1V.Core.Protocol;
using D1V.Workbench.Common;
using D1V.Workbench.Composer;

namespace D1V.Workbench.Tests;

public sealed class ComposerAttachmentCardTests
{
    private static ComposerAttachment File(string path, LocalAttachmentKind kind = LocalAttachmentKind.File, long? bytes = null,
        ComposerAttachmentStatus status = ComposerAttachmentStatus.Ready, string? pasted = null) =>
        new(Path.GetFileName(path), kind, null, path, bytes, status, PastedText: pasted);

    [Fact]
    public void ACardOpensByWhatItHolds()
    {
        Assert.Equal(ComposerCardAction.EditText, ComposerAttachmentCards.Click(File("a.txt", pasted: "x")));
        Assert.Equal(ComposerCardAction.PreviewImage, ComposerAttachmentCards.Click(File("a.png", LocalAttachmentKind.Image)));
        Assert.Equal(ComposerCardAction.None,
            ComposerAttachmentCards.Click(File("", LocalAttachmentKind.Image, status: ComposerAttachmentStatus.Preparing)));
        Assert.Equal(ComposerCardAction.OpenFile, ComposerAttachmentCards.Click(File("data.csv")));
        // Opening a script would run it.
        Assert.Equal(ComposerCardAction.None, ComposerAttachmentCards.Click(File("setup.ps1")));
    }

    [Fact]
    public void ThePreviewStepsThroughTheReadyImages()
    {
        var first = File("a.png", LocalAttachmentKind.Image);
        var second = File("b.png", LocalAttachmentKind.Image);
        var images = ComposerAttachmentCards.Images([first, File("c.csv"),
            File("", LocalAttachmentKind.Image, status: ComposerAttachmentStatus.Preparing), second]);
        Assert.Equal([first, second], images);
    }

    [Fact]
    public void APastedTextShowsItsFirstLinesCutShort()
    {
        var text = "one\r\n\r\n" + new string('x', 200) + "\r\n" + string.Join("\r\n", Enumerable.Range(0, 20));
        var lines = ComposerAttachmentCards.PreviewLines(text);
        Assert.Equal(ComposerAttachmentCards.PreviewLineCount, lines.Count);
        Assert.Equal("one", lines[0]);
        Assert.Equal("", lines[1]);
        Assert.Equal(ComposerAttachmentCards.PreviewLineLength, lines[2].Length);
    }

    [Fact]
    public void AFileSaysItsTypeAndSize()
    {
        Assert.Equal("CSV · 12 KB", ComposerAttachmentCards.Subtitle(File("data.csv", bytes: 12_000)));
        Assert.Equal("PDF", ComposerAttachmentCards.Subtitle(File("a", LocalAttachmentKind.Pdf)));
        Assert.Equal(ViewStrings.T("ComposerFile"), ComposerAttachmentCards.Subtitle(File("Makefile")));
    }

    [Fact]
    public void EditingKeepsThePastesLineBreaks()
    {
        Assert.Equal("a\rb\rc", ComposerAttachmentCards.EditorText("a\r\nb\nc"));
        Assert.Null(ComposerAttachmentCards.EditedText("a\rb", "a\r\nb"));
        Assert.Equal("a\r\nc", ComposerAttachmentCards.EditedText("a\rc", "a\r\nb"));
        Assert.Equal("a\nc", ComposerAttachmentCards.EditedText("a\rc", "a\nb"));
        Assert.Equal("", ComposerAttachmentCards.EditedText("", "a"));
    }
}
