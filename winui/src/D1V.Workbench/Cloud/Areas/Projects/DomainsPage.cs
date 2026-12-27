using D1V.Controls;
using D1V.Controls.Theme;
using D1V.Core.Cloud;
using D1V.Workbench.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace D1V.Workbench.Cloud.Areas.Projects;

/// <summary>Custom domains and their DNS setup (DomainsView.swift).</summary>
public sealed partial class DomainsPage : TabPage
{
    private const string ExampleDomain = "www.example.com";
    private readonly Loader<DomainList> _list;

    public DomainsPage(CloudContext context) : base(context)
    {
        _list = new Loader<DomainList>(() => Api.DomainsAsync());
        Toolbar = Buttons(Ui.Button(T("Domains_Add"), (_, _) => AsyncHandler.Run(AddAsync), accent: true),
            Ui.Button(CloudStrings.T("Cloud_Refresh"), (_, _) => Refresh()));
    }

    protected override void Start()
    {
        _list.Changed += Render;
        if (_list.Value is null) Refresh();
    }

    protected override void Stop() => _list.Changed -= Render;

    public override void Refresh() => AsyncHandler.Run(_list.LoadAsync);

    protected override UIElement Body()
    {
        if (Waiting(_list) is { } waiting) return waiting;
        var list = _list.Value!;
        var column = Ui.Column(12);
        if (CloudLinks.Web(list.PlatformDomain) is { } platform)
            column.Children.Add(CloudUi.Section(T("Domains_BuiltIn"), P,
                Row(Ui.Text(platform.Host, 13, P.Text, selectable: true), Ui.Button(T("Open"), (_, _) => Context.Shell.OpenWeb(platform)))));
        if (list.Domains.Count == 0) column.Children.Add(Ui.EmptyState("\uE774", T("Domains_EmptyTitle"), T("Domains_EmptyDetail"), P));
        foreach (var domain in list.Domains) column.Children.Add(Entry(domain));
        return column;
    }

    private UIElement Entry(ProjectDomain domain)
    {
        var url = CloudLinks.Web(domain.Domain);
        var rows = Ui.Column(8, Row(
            Ui.Column(4, Ui.Text(domain.Domain, D1VTypography.RowTitle, P.Text, D1VTypography.Medium, selectable: true),
                Ui.Row(8, CloudUi.StatusChip((T(domain.IsVerified ? "Domains_Verified" : "Domains_Waiting"),
                    domain.IsVerified ? ProjectStatusTone.Success : ProjectStatusTone.Warning), P),
                    domain.IsPrimary ? CloudUi.StatusChip((T("Domains_Primary"), ProjectStatusTone.Info), P) : null)),
            domain.IsVerified && url is not null ? Ui.Button(T("Open"), (_, _) => Context.Shell.OpenWeb(url)) : null,
            domain.IsVerified ? null : Ui.Button(T("Domains_Verify"), (_, _) => AsyncHandler.Run(() => VerifyAsync(domain))),
            Ui.Button(T("Domains_Remove"), (_, _) => AsyncHandler.Run(() => RemoveAsync(domain)))));
        if (!domain.IsVerified)
        {
            if (!string.IsNullOrEmpty(domain.Error)) rows.Children.Add(CloudUi.Notice(domain.Error, InfoBarSeverity.Warning));
            rows.Children.Add(Note(T(domain.Verification.Count == 0 ? "Domains_NoRecords" : "Domains_AddRecords")));
            foreach (var record in domain.Verification)
                rows.Children.Add(Row(Ui.Text($"{record.Type.ToUpperInvariant()}  {record.Name}  {record.Value}", 12, P.Text, mono: true, wrap: true, selectable: true),
                    Ui.IconButton(Glyph.Copy, T("Domains_CopyValue"), P, (_, _) => Ui.CopyText(record.Value))));
        }
        return Ui.Card(rows, P);
    }

    private async Task AddAsync()
    {
        var input = new TextBox { PlaceholderText = ExampleDomain };
        async Task<string?> Submit()
        {
            if (!DomainName.IsValid(input.Text)) return T("Domains_Invalid");
            var result = await ActionResult.RunAsync(() => Api.AddDomainAsync(DomainName.Normalize(input.Text)));
            return result.Ok ? null : result.Error ?? "";
        }
        if (await Dialogs.FormAsync(this, T("Domains_Add"), Ui.Column(8, Note(T("Domains_AddHint")), input), T("Add"), Submit))
            await _list.LoadAsync();
    }

    private async Task VerifyAsync(ProjectDomain domain)
    {
        ProjectDomain? updated = null;
        if (!Report(await ActionResult.RunAsync(async () => updated = await Api.VerifyDomainAsync(domain.Id)))) return;
        Notify(T(updated!.IsVerified ? "Domains_DidVerify" : "Domains_NotYet"), updated.IsVerified ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        await _list.LoadAsync();
    }

    private async Task RemoveAsync(ProjectDomain domain)
    {
        if (!await Dialogs.ConfirmAsync(this, TF("Domains_RemoveConfirm", domain.Domain), T("Domains_RemoveDetail"), T("Domains_Remove"))) return;
        if (Report(await ActionResult.RunAsync(() => Api.DeleteDomainAsync(domain.Id)), T("Deleted"))) await _list.LoadAsync();
    }
}
