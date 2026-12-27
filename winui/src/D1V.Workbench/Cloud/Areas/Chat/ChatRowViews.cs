using D1V.Controls.Markdown;
using D1V.Controls.Theme;
using D1V.Core.Cloud.Chat;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>The elements of the transcript rows (ChatMessageViews.swift).</summary>
internal sealed class ChatRowViews(ChatSessionModel model, Action<string?> openPreview)
{
    private const int OutputDisplayLimit = 6_000;

    public FrameworkElement Create(ChatRow row)
    {
        var view = Build(row);
        var copy = ChatRows.CopyText(row);
        if (copy.Length > 0 && row is not ContentRow { Content: TextContent })
        {
            var menu = new MenuFlyout();
            menu.Items.Add(Ui.MenuItem(CloudStrings.T("Chat_Copy"), Glyph.Copy, () => Ui.CopyText(copy)));
            view.ContextFlyout = menu;
        }
        return view;
    }

    /// <summary>The element for a row that changed: streamed text is appended in place, expanders stay open.</summary>
    public FrameworkElement Update(FrameworkElement element, ChatRow row)
    {
        if (element is StreamingMarkdownView markdown && row is ContentRow { Content: TextContent text })
        {
            var shown = markdown.Document.Text;
            if (text.Text.StartsWith(shown, StringComparison.Ordinal)) markdown.Append(text.Text[shown.Length..]);
            else markdown.Text = text.Text;
            return markdown;
        }
        var next = Create(row);
        if (element is Expander was && next is Expander now) now.IsExpanded = was.IsExpanded;
        return next;
    }

    private FrameworkElement Build(ChatRow row)
    {
        var p = Ui.Palette;
        switch (row)
        {
            case UserRow user:
                return User(user.Message);
            case ToolsRow tools:
                return Tools(tools.Calls);
            case ContentRow content:
                switch (content.Content)
                {
                    case TextContent text:
                        return new StreamingMarkdownView { Text = text.Text };
                    case ThinkingContent thinking:
                        return Fold(CloudStrings.T("Chat_Thinking"), () => Ui.Text(thinking.Text, 13, p.SecondaryText, wrap: true, selectable: true));
                    case CodeContent code:
                        return Output(code.Text, code.Subtype.StartsWith("tool_result_error", StringComparison.Ordinal));
                    case ResultContent result:
                        return Result(result.Json);
                    case GitCommitContent commit:
                        return Commit(commit);
                    case GitPushContent push:
                        return Card(push.Success ? "\uE73E" : "\uE783", push.Success ? p.Success : p.Failure,
                            push.Success ? CloudStrings.TF("Chat_Pushed", push.Branch.Length == 0 ? "main" : push.Branch) : CloudStrings.T("Chat_PushFailed"),
                            push.Success ? null : push.Error);
                    case DeploymentContent deployment:
                        return Deployment(deployment.Status);
                    case FailureContent failure:
                        return CloudUi.Notice(failure.Message.Length == 0 ? CloudStrings.T("Chat_AgentError") : failure.Message, InfoBarSeverity.Error);
                    case CancelledContent:
                        return Ui.Row(6, Ui.Icon(Glyph.Stop, 11, p.SecondaryText), Ui.Text(CloudStrings.T("Chat_Stopped"), 12, p.SecondaryText));
                    case RawContent raw:
                        return Fold(CloudStrings.T("Chat_Details"),
                            () => Output(ChatJson.Parse(raw.Json) is { } e ? e.Pretty() : raw.Json, false));
                }
                break;
        }
        return new Grid();
    }

    // MARK: User

    private FrameworkElement User(ChatMessage message)
    {
        var p = Ui.Palette;
        var column = Ui.Column(6);
        var sent = model.SentImages(message.Id);
        var images = Ui.Row(6);
        foreach (var attachment in sent) images.Children.Add(Thumbnail(attachment.Data));
        if (sent.Count == 0)
            foreach (var url in message.Attachments)
                if (D1V.Core.Cloud.CloudLinks.Web(url) is { } address) images.Children.Add(Thumbnail(new BitmapImage(address) { DecodePixelWidth = 168 }));
        if (images.Children.Count > 0)
        {
            images.HorizontalAlignment = HorizontalAlignment.Right;
            column.Children.Add(images);
        }
        var text = string.Join("\n", message.Texts);
        if (text.Length > 0)
        {
            column.Children.Add(new Border
            {
                Child = Ui.Text(text, D1VTypography.Body, p.OnAccent, wrap: true, selectable: true),
                Background = p.Accent,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 8, 14, 8),
                HorizontalAlignment = HorizontalAlignment.Right,
            });
        }
        if (message.Delivery == ChatDelivery.Pending)
        {
            var sending = Ui.Text(CloudStrings.T("Chat_Sending"), 12, p.SecondaryText);
            sending.HorizontalAlignment = HorizontalAlignment.Right;
            column.Children.Add(sending);
        }
        else if (message.Delivery == ChatDelivery.Failed)
        {
            var retry = Ui.Button(CloudStrings.T("Chat_NotSent"), (_, _) => model.Retry(message.Id), glyph: Glyph.Refresh);
            retry.HorizontalAlignment = HorizontalAlignment.Right;
            column.Children.Add(retry);
        }
        column.Margin = new Thickness(44, 0, 0, 0);
        return column;
    }

    public static FrameworkElement Thumbnail(byte[] data, double size = 84)
    {
        var image = new BitmapImage { DecodePixelWidth = (int)size * 2 };
        D1V.Controls.AsyncHandler.Run(async () =>
        {
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(data);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            await image.SetSourceAsync(stream);
        });
        return Thumbnail(image, size);
    }

    private static FrameworkElement Thumbnail(BitmapImage source, double size = 84)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(8),
            Background = new ImageBrush { ImageSource = source, Stretch = Stretch.UniformToFill },
        };
        AutomationProperties.SetName(border, CloudStrings.T("Chat_AttachedImage"));
        return border;
    }

    // MARK: Tools

    private static FrameworkElement Tools(IReadOnlyList<ToolCall> calls)
    {
        if (calls.Count == 1) return Call(calls[0]);
        var failures = calls.Count(c => c.Status == ToolStatus.Error);
        var running = calls.LastOrDefault(c => c.Status == ToolStatus.Processing);
        var detail = running is not null ? string.Join(" · ", new[] { running.Name, ToolSummary.Subtitle(running) }.Where(s => s is not null))
            : failures > 0 ? CloudStrings.TF("Chat_Failed", failures) : null;
        return Fold(Header(running is not null ? ToolStatus.Processing : failures > 0 ? ToolStatus.Error : ToolStatus.Done,
            CloudStrings.TF("Chat_Tools", calls.Count), detail), () =>
        {
            var list = Ui.Column(8);
            foreach (var call in calls) list.Children.Add(Call(call));
            return list;
        }, CloudStrings.TF("Chat_Tools", calls.Count));
    }

    private static FrameworkElement Call(ToolCall call)
    {
        var p = Ui.Palette;
        var name = call.Name == "output" ? CloudStrings.T("Chat_Output") : call.Name;
        return Fold(Header(call.Status, name, ToolSummary.Subtitle(call)), () =>
        {
            var body = Ui.Column(6);
            if (ToolSummary.InputText(call) is { } input)
            {
                body.Children.Add(Ui.SectionTitle(CloudStrings.T("Chat_Input"), p));
                body.Children.Add(Output(input, false));
            }
            if (call.Output is { Length: > 0 } output)
            {
                body.Children.Add(Ui.SectionTitle(CloudStrings.T("Chat_Output"), p));
                body.Children.Add(Output(output, call.OutputIsError));
            }
            return body;
        }, name);
    }

    private static FrameworkElement Header(ToolStatus status, string title, string? detail)
    {
        var p = Ui.Palette;
        var (glyph, brush, word) = status switch
        {
            ToolStatus.Processing => ("\uE916", p.Running, "Chat_Running"),
            ToolStatus.Done => ("\uE73E", p.Success, "Chat_Succeeded"),
            ToolStatus.Error => ("\uE783", p.Failure, "Chat_ToolFailed"),
            _ => (Glyph.Stop, p.Waiting, "Chat_Stopped"),
        };
        var icon = Ui.Icon(glyph, 12, brush);
        AutomationProperties.SetName(icon, CloudStrings.T(word));
        return Ui.Columns("Auto,*", 10, icon, Ui.Column(2, Ui.Text(title, 14, p.Text),
            detail is null ? null : Ui.Text(detail, 12, p.SecondaryText, mono: true, maxLines: 1)));
    }

    private static Expander Fold(object header, Func<FrameworkElement> content, string? name = null)
    {
        var expander = new Expander
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(expander, name ?? header as string ?? "");
        // Built when first opened: most cards never are.
        expander.RegisterPropertyChangedCallback(Expander.IsExpandedProperty, (_, _) =>
        {
            if (expander.IsExpanded) expander.Content ??= content();
        });
        return expander;
    }

    /// <summary>Monospaced output, capped in height and length so huge logs stay cheap to draw.</summary>
    private static FrameworkElement Output(string text, bool isError)
    {
        var p = Ui.Palette;
        var shown = text.Length > OutputDisplayLimit ? "…" + text[^OutputDisplayLimit..] : text;
        return new Border
        {
            Background = p.CodeBackground,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = new ScrollViewer
            {
                MaxHeight = 220,
                Content = Ui.Text(shown, 12, isError ? p.Failure : p.Text, wrap: true, mono: true, selectable: true),
            },
        };
    }

    // MARK: Cards

    private static FrameworkElement Card(string glyph, Brush brush, string title, string? detail, params UIElement?[] more)
    {
        var p = Ui.Palette;
        var head = Ui.Columns("Auto,*", 10, Ui.Icon(glyph, 14, brush),
            Ui.Column(2, Ui.Text(title, 14, p.Text, wrap: true), string.IsNullOrEmpty(detail) ? null : Ui.Text(detail, 12, p.SecondaryText, wrap: true, maxLines: 3)));
        var column = Ui.Column(8, head);
        foreach (var child in more)
            if (child is not null) column.Children.Add(child);
        return Ui.Card(column, p);
    }

    private static FrameworkElement Commit(GitCommitContent commit)
    {
        var p = Ui.Palette;
        var files = commit.Files.Count == 0 ? null : Fold(CloudStrings.TF("Chat_Files", commit.Files.Count),
            () => Ui.Text(string.Join("\n", commit.Files), 12, p.Text, wrap: true, mono: true, selectable: true));
        return Card("\uE81E", p.Link, CloudStrings.T("Chat_Committed"), commit.Message.Length == 0 ? "—" : commit.Message, files);
    }

    private FrameworkElement Deployment(DeploymentStatus status)
    {
        var p = Ui.Palette;
        var (title, glyph, brush) = status.Phase switch
        {
            DeploymentPhase.Started => ("Chat_DeployStarted", "\uE916", p.Running),
            DeploymentPhase.Checking => ("Chat_DeployChecking", "\uE916", p.Running),
            DeploymentPhase.AutoFixing => ("Chat_DeployFixing", "\uE916", p.Running),
            DeploymentPhase.Succeeded => ("Chat_DeployDone", "\uE73E", p.Success),
            DeploymentPhase.Failed => ("Chat_DeployFailed", "\uE783", p.Failure),
            _ => ("Chat_DeployGaveUp", "\uE783", p.Failure),
        };
        var detail = status.Phase == DeploymentPhase.Succeeded ? status.Url?.Replace("https://", "", StringComparison.Ordinal)
            : status.RetryCount is > 0 and var n ? CloudStrings.TF("Chat_Attempt", n) : null;
        var open = status.Phase == DeploymentPhase.Succeeded
            ? Ui.Button(CloudStrings.T("Chat_OpenPreview"), (_, _) => openPreview(status.Url))
            : null;
        var log = status.Detail is { Length: > 0 } text ? Fold(CloudStrings.T("Chat_BuildLog"), () => Output(text, true)) : null;
        return Card(glyph, brush, CloudStrings.T(title), detail, open, log);
    }

    private static FrameworkElement Result(string json)
    {
        var p = Ui.Palette;
        var payload = ChatJson.Parse(json) ?? ChatJson.None;
        var failed = payload.At("is_error").Flag() == true
            || (payload.At("subtype").Text() ?? "").Contains("error", StringComparison.OrdinalIgnoreCase);
        var summary = ChatPayloadParser.ResultText(payload);
        var line = CloudStrings.T(failed ? "Chat_DoneErrors" : "Chat_Done");
        if (payload.At("duration_ms").Int() is > 0 and var ms)
        {
            var time = TimeSpan.FromMilliseconds(ms);
            line += " · " + (time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds}s" : $"{time.Seconds}s");
        }
        return Ui.Column(6, summary.Length > 0 ? new StreamingMarkdownView { Text = summary } : null,
            Ui.Row(6, Ui.Icon(failed ? "\uE783" : "\uE73E", 11, failed ? p.Failure : p.Success), Ui.Text(line, 12, p.SecondaryText)));
    }
}
