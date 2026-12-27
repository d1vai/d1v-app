using System.Runtime.CompilerServices;
using System.Text.Json;
using D1V.Core.Account;
using D1V.Core.Cloud.Chat;
using Microsoft.UI.Xaml;

namespace D1V.Workbench.Cloud.Areas.Chat;

/// <summary>A project's chat (<c>ProjectRoute</c> with the Chat tab).</summary>
public sealed class ChatArea : ICloudArea
{
    /// <summary>Image uploads are multipart, which the account client does not send; tokens come from it per request.</summary>
    private static readonly Lazy<HttpClientAccountHttp> Uploader = new(() => new HttpClientAccountHttp());

    public bool Handles(CloudRoute route) => route is ProjectRoute { Tab: ProjectTab.Chat };

    public UIElement Create(CloudRoute route, CloudContext context)
    {
        var projectId = ((ProjectRoute)route).ProjectId;
        var account = context.Account;
        var owner = account.User?.Id;
        var demo = context.Services.IsDemo;
        var api = new ChatApi(context.Api, demo ? null : Uploader.Value);
        // Demo mode answers HTTP in process; it has no socket, and the demo token goes nowhere.
        IChatStream stream = demo ? new NoStream() : new ChatSocket(context.Api);
        var project = context.Project;
        var model = new ChatSessionModel(projectId, api, stream, context.Services.Settings, new ChatHost
        {
            CanUseWorkspace = () => account.Membership?.CanUseCloudWorkspace ?? true,
            IsAlive = () => account.IsSignedIn && (owner is null || account.User?.Id == owner),
            RefreshPlan = () => D1V.Controls.AsyncHandler.Run(account.RefreshMembershipAsync),
            Deployed = () => { if (project is not null) D1V.Controls.AsyncHandler.Run(project.LoadAsync); },
        });
        return new ChatPage(context, model);
    }

    private sealed class NoStream : IChatStream
    {
        public async IAsyncEnumerable<JsonElement> FramesAsync(string sessionId, string? websocketUrl,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (sessionId.Length >= 0) throw new ChatStreamException(ChatStreamFailure.Unavailable);
            yield break;
        }
    }
}
