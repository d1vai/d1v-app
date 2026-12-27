using D1V.Core.Composer;
using D1V.Core.Protocol;
using D1V.Workbench.Common;
using D1V.Workbench.Inspector;

namespace D1V.Workbench.Composer;

/// <summary>How an attachment's card looks.</summary>
public enum ComposerCardKind { Image, PastedText, File }

/// <summary>What a click on a card does.</summary>
public enum ComposerCardAction { None, PreviewImage, EditText, OpenFile }

/// <summary>The rules of the attachment cards above the field (ComposerAttachmentStrip in ComposerViews.swift).</summary>
public static class ComposerAttachmentCards
{
    public const int PreviewLineCount = 8;
    public const int PreviewLineLength = 80;

    public static ComposerCardKind Kind(ComposerAttachment attachment) =>
        attachment.PastedText is not null ? ComposerCardKind.PastedText
        : attachment.Kind == LocalAttachmentKind.Image ? ComposerCardKind.Image : ComposerCardKind.File;

    /// <summary>
    /// A pasted text opens in its editor, a ready image in the preview, any other file with its
    /// program; never one that Windows would run rather than show.
    /// </summary>
    public static ComposerCardAction Click(ComposerAttachment attachment)
    {
        if (attachment.PastedText is not null) return ComposerCardAction.EditText;
        if (!attachment.IsReady) return ComposerCardAction.None;
        if (attachment.Kind == LocalAttachmentKind.Image) return ComposerCardAction.PreviewImage;
        return FileOpenPolicy.IsRisky(attachment.Path) ? ComposerCardAction.None : ComposerCardAction.OpenFile;
    }

    /// <summary>The images the preview steps through.</summary>
    public static IReadOnlyList<ComposerAttachment> Images(IEnumerable<ComposerAttachment> attachments) =>
        attachments.Where(a => a.IsReady && Kind(a) == ComposerCardKind.Image).ToList();

    /// <summary>The first lines of a pasted text, each cut rather than wrapped.</summary>
    public static IReadOnlyList<string> PreviewLines(string text) => Lines(text).Split('\n')
        .Take(PreviewLineCount).Select(line => line.Length > PreviewLineLength ? line[..PreviewLineLength] : line).ToList();

    /// <summary>"CSV · 12 KB".</summary>
    public static string Subtitle(ComposerAttachment attachment)
    {
        var type = attachment.Kind == LocalAttachmentKind.Pdf ? "PDF" : Path.GetExtension(attachment.Path).TrimStart('.').ToUpperInvariant();
        var parts = new[] { type, attachment.Bytes is { } bytes ? ComposerByteCount.Format(bytes) : "" };
        var joined = string.Join(" · ", parts.Where(part => part.Length > 0));
        return joined.Length > 0 ? joined : ViewStrings.T("ComposerFile");
    }

    /// <summary>A pasted text as the editor's TextBox holds it (<c>\r</c> line breaks).</summary>
    public static string EditorText(string text) => Lines(text).Replace('\n', '\r');

    /// <summary>
    /// The text to save from the editor, with the line breaks the paste had; null when nothing was
    /// changed (the file is then left as it is).
    /// </summary>
    public static string? EditedText(string edited, string original)
    {
        var lines = Lines(edited);
        if (lines == Lines(original)) return null;
        return original.Contains("\r\n", StringComparison.Ordinal) ? lines.Replace("\n", "\r\n") : lines;
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
