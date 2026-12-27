using D1V.Core.Account;
using D1V.Core.Cloud;

namespace D1V.Workbench.Cloud;

/// <summary>The profile, sign-in email and password, and account deletion (ProfileView.swift).</summary>
public sealed class ProfileModel(AccountPagesApi api, AccountStore account)
{
    /// <summary>The word to type before deleting. Not translated.</summary>
    public const string DeleteWord = "DELETE";
    public const int MinimumPasswordLength = 8;

    public CloudRemote<UserProfile> Profile { get; } = new();

    public bool HasEmail => !string.IsNullOrEmpty(account.User?.Email);

    public Task LoadAsync() => Profile.LoadAsync(() => api.ProfileAsync());

    /// <summary>The changed company fields, as the body of the update.</summary>
    public IReadOnlyDictionary<string, string> Changes(string company, string website, string industry)
    {
        var changes = new Dictionary<string, string>();
        if (Profile.Value is not { } original) return changes;
        if (company != original.CompanyName) changes["company_name"] = company;
        if (website != original.CompanyWebsite) changes["company_website"] = website;
        if (industry != original.Industry) changes["industry"] = industry;
        return changes;
    }

    public Task<string?> SaveAsync(string company, string website, string industry)
    {
        var changes = Changes(company, website, industry);
        return CloudAction.RunAsync(async () =>
        {
            if (changes.Count == 0) return;
            await api.UpdateProfileAsync(changes);
            if (Profile.Value is { } original)
                Profile.Set(original with { CompanyName = company, CompanyWebsite = website, Industry = industry });
            await RefreshUserAsync();
        });
    }

    public static bool IsEmail(string? email) => email?.Trim() is { } e && e.Contains('@') && e.Contains('.');
    public static bool IsValidPassword(string password, string confirmation) =>
        password.Length >= MinimumPasswordLength && password == confirmation;

    public Task<string?> SendEmailCodeAsync(string email) =>
        CloudAction.RunAsync(() => api.SendEmailCodeAsync(email.Trim(), HasEmail));

    public Task<string?> ConfirmEmailAsync(string email, string code) => CloudAction.RunAsync(async () =>
    {
        await api.ConfirmEmailAsync(email.Trim(), code.Trim(), HasEmail);
        await RefreshUserAsync();
    });

    public Task<string?> SetPasswordAsync(string password) => CloudAction.RunAsync(() => api.SetPasswordAsync(password));

    public Task<string?> SendDeleteCodeAsync() => CloudAction.RunAsync(() => api.SendDeleteAccountCodeAsync());

    public static bool CanDelete(string code, string word) =>
        code.Trim().Length >= 4 && word.Trim().Equals(DeleteWord, StringComparison.OrdinalIgnoreCase);

    /// <summary>Permanent. The view asks once more before calling this; signs out when it worked.</summary>
    public Task<string?> DeleteAccountAsync(string code, string word) => CanDelete(code, word)
        ? CloudAction.RunAsync(async () =>
        {
            await api.DeleteAccountAsync(code.Trim());
            // The deleted account goes; another saved one takes over.
            _ = account.SignOutCurrentAsync();
        })
        : Task.FromResult<string?>("");

    private async Task RefreshUserAsync()
    {
        // The change is made; a stale header is not worth an error.
        try { await account.RefreshUserAsync(); } catch (AccountApiException) { }
    }
}
