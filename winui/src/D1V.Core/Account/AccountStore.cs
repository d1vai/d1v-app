using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using D1V.Core.Store;
using D1V.Core.Workbench;

namespace D1V.Core.Account;

/// <summary>Where the session is (AuthStore.Phase).</summary>
public enum AccountPhase
{
    /// <summary>Reading the stored session at launch.</summary>
    Restoring,
    SignedOut,
    SignedIn,
    /// <summary>Leaving one account for another: nothing of either is shown until the old one is cleared.</summary>
    Switching,
}

/// <summary>Why a session ended.</summary>
public enum AccountSessionEnd { SignedOut, Expired, Switched }

/// <summary>
/// An account kept on this PC for switching. Holds nothing secret: its token is in the token
/// store under the account's id.
/// </summary>
public sealed record SavedAccount(long Id, string Name, string? Email, string Picture)
{
    internal static SavedAccount From(AccountUser user) => new(user.Id, user.DisplayName, user.Email, user.Picture);
}

/// <summary>
/// The signed-in session: the token (in <see cref="IAccountTokenStore"/>), the current user and
/// plan, every sign-in flow and the other accounts saved on this PC (AuthStore.swift and the plan
/// part of MembershipStore.swift).
///
/// Lives on the UI thread (<see cref="IUiDispatcher"/>), like <c>LocalAgentStore</c>: call it there,
/// and <see cref="PropertyChanged"/> is raised there. Signals from the API client (a refreshed
/// token, a session the server rejected) arrive from any thread and are posted to it.
///
/// Tokens are kept only in the token store and in the API client's memory. The user, plan and
/// saved accounts (no secrets) are cached in the settings store so an offline launch still shows them.
/// </summary>
public sealed class AccountStore : INotifyPropertyChanged
{
    /// <summary>New accounts are attached to this invitation (AuthStore.defaultInviteCode).</summary>
    public const string DefaultInviteCode = "D1VLAB";
    public const string UserCacheKey = "account.userCache";
    public const string MembershipCacheKey = "account.membershipCache";
    public const string SavedAccountsKey = "account.savedAccounts";
    /// <summary>A web sign-in waits this long for its callback.</summary>
    public static readonly TimeSpan OAuthWindow = TimeSpan.FromMinutes(15);
    /// <summary>How often a signed-in app checks whether the token is due for a refresh.</summary>
    public static readonly TimeSpan RefreshCheckInterval = TimeSpan.FromMinutes(30);

    private readonly AccountApiClient _api;
    private readonly IAccountTokenStore _tokens;
    private readonly ISettingsStore _cache;
    private readonly IUiDispatcher _ui;
    private readonly IAccountLog? _log;
    private readonly TimeProvider _time;
    private PendingOAuth? _pending;
    private (BrowserSignIn Request, DateTimeOffset StartedAt)? _browser;
    private ITimer? _refreshTimer;
    private int _membershipGeneration;
    private Task? _membershipLoad;

    private AccountPhase _phase = AccountPhase.Restoring;
    private AccountUser? _user;
    private AccountMembership? _membership;
    private bool _sessionExpired;
    private List<SavedAccount> _accounts;
    private bool _addingAccount;
    private bool _switching;
    private AccountApiException? _switchError;
    private int _sessionNumber;
    /// <summary>Bumped by every change of session, to drop the result of an overtaken one.</summary>
    private int _epoch;
    /// <summary>What still clears the account being left; the next one starts after it.</summary>
    private Task _cleanup = Task.CompletedTask;

    public AccountStore(AccountApiClient api, IAccountTokenStore tokens, ISettingsStore cache, IUiDispatcher ui, IAccountLog? log = null, TimeProvider? time = null)
    {
        _api = api;
        _tokens = tokens;
        _cache = cache;
        _ui = ui;
        _log = log;
        _time = time ?? TimeProvider.System;
        _accounts = ReadAccounts(cache.Get(SavedAccountsKey));
        _api.SessionInvalid += token => _ui.Post(() => ExpireSession(token));
        _api.TokenRefreshed += OnTokenRefreshed;
    }

    /// <summary>A store that starts signed in (demo mode, screenshots, tests).</summary>
    public static AccountStore SignedIn(AccountApiClient api, AccountUser user, string token, IUiDispatcher ui, AccountMembership? membership = null)
    {
        var store = new AccountStore(api, new MemoryAccountTokenStore(token), new InMemorySettingsStore(), ui);
        api.Token = token;
        store._user = user;
        store._membership = membership;
        store._phase = AccountPhase.SignedIn;
        store.Remember(user, token);
        return store;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Signed in (on sign-in and on a restored session). On the UI thread.</summary>
    public event Action? SignedInEvent;

    /// <summary>The session ended: signed out here, or expired. On the UI thread, after the state was cleared.</summary>
    public event Action<AccountSessionEnd>? SessionEnded;

    public AccountApiClient Api => _api;

    public AccountPhase Phase { get => _phase; private set => Set(ref _phase, value, nameof(Phase)); }
    public bool IsSignedIn => _phase == AccountPhase.SignedIn;
    public AccountUser? User { get => _user; private set => Set(ref _user, value, nameof(User)); }
    public AccountMembership? Membership { get => _membership; private set => Set(ref _membership, value, nameof(Membership)); }
    public AccountPlan Plan => _membership?.Plan ?? AccountPlan.Free;

    /// <summary>Every account saved on this PC, the current one included, in the order added.</summary>
    public IReadOnlyList<SavedAccount> Accounts => _accounts;
    public IReadOnlyList<SavedAccount> OtherAccounts => _accounts.Where(a => a.Id != _user?.Id).ToList();
    /// <summary>The sign-in screen is shown to add an account; the current one stays signed in until another sign-in succeeds.</summary>
    public bool IsAddingAccount { get => _addingAccount; private set => Set(ref _addingAccount, value, nameof(IsAddingAccount)); }
    public bool IsSwitching { get => _switching; private set => Set(ref _switching, value, nameof(IsSwitching)); }
    /// <summary>Why the last switch did not happen. Cleared by whoever showed it, and by the next attempt.</summary>
    public AccountApiException? SwitchError { get => _switchError; set => Set(ref _switchError, value, nameof(SwitchError)); }
    /// <summary>Bumped each time an account starts a session.</summary>
    public int SessionNumber => _sessionNumber;

    /// <summary>Set when the server rejected the stored session; the sign-in screen says so. Cleared by the next sign-in or sign-out.</summary>
    public bool SessionExpired { get => _sessionExpired; set => Set(ref _sessionExpired, value, nameof(SessionExpired)); }

    /// <summary>A web sign-in is waiting for its callback from the browser.</summary>
    public OAuthProvider? PendingProvider => _pending is { } p && !p.IsExpired(_time.GetUtcNow()) ? p.Provider : null;

    // MARK: Launch

    /// <summary>Restores the stored session: shows the cached user at once, then refreshes it and the plan.</summary>
    public async Task RestoreAsync()
    {
        if (_phase != AccountPhase.Restoring) return;
        string? token = null;
        try { token = AccountApiClient.NormalizedToken(_tokens.Read()); }
        catch (Exception e) { _log.Trace($"account: the stored session could not be read ({e.GetType().Name})"); }
        if (token is null)
        {
            Phase = AccountPhase.SignedOut;
            return;
        }
        _api.Token = token;
        User = AccountUser.FromCacheJson(_cache.Get(UserCacheKey));
        Membership = AccountMembership.FromCacheJson(_cache.Get(MembershipCacheKey));
        // An install from before account switching has only the active token: list it at once.
        if (User is { } cached) Remember(cached, token);
        Phase = AccountPhase.SignedIn;
        _log.Trace("account: session restored");
        SignedInEvent?.Invoke();
        StartRefreshTimer();
        // Offline or a failure: keep the cached user; a rejected session ends through SessionInvalid.
        try { await RefreshUserAsync(); } catch (AccountApiException) { }
        _ = RefreshMembershipAsync();
        _ = _api.RefreshIfDueAsync();
    }

    // MARK: Sign-in flows

    public Task SendVerificationCodeAsync(string email) => SignInApi().SendVerificationCodeAsync(email.Trim());

    public async Task SignInWithCodeAsync(string email, string code) =>
        await CompleteLoginAsync(await SignInApi().LoginWithCodeAsync(email.Trim(), code.Trim()), "email code");

    public async Task SignInWithPasswordAsync(string email, string password) =>
        await CompleteLoginAsync(await SignInApi().LoginWithPasswordAsync(email.Trim(), password), "password");

    /// <summary>
    /// Starts a web sign-in: returns the page to open in the system browser. The callback
    /// (<c>d1vai://login?app_state=…&amp;code=…</c>) finishes it through <see cref="HandleCallbackAsync"/>,
    /// within <see cref="OAuthWindow"/>. A new start replaces the previous one.
    /// </summary>
    public Uri BeginOAuth(OAuthProvider provider)
    {
        CancelBrowserSignIn();
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _pending = new PendingOAuth(provider, state, _time.GetUtcNow());
        Raise(nameof(PendingProvider));
        _log.Trace($"account: web sign-in started ({provider.Id()})");
        return _api.OAuthStartUrl(provider, OAuthCallback.RedirectFor(state));
    }

    /// <summary>The "Continue with D1V" the user is finishing in the browser.</summary>
    public BrowserSignIn? PendingBrowserSignIn => _browser is { } b && _time.GetUtcNow() - b.StartedAt <= OAuthWindow ? b.Request : null;

    /// <summary>Starts "Continue with D1V" and returns the page to open. The answer comes back through <see cref="HandleCallbackAsync"/>.</summary>
    public Uri BeginBrowserSignIn()
    {
        CancelOAuth();
        var request = new BrowserSignIn();
        _browser = (request, _time.GetUtcNow());
        Raise(nameof(PendingBrowserSignIn));
        _log.Trace("account: browser sign-in started");
        return request.Url();
    }

    public void CancelBrowserSignIn()
    {
        if (_browser is null) return;
        _browser = null;
        Raise(nameof(PendingBrowserSignIn));
    }

    private async Task<bool> FinishBrowserSignInAsync(Uri url)
    {
        if (PendingBrowserSignIn is not { } request || !request.Matches(url))
        {
            _log.Trace("account: ignored a sign-in callback with no sign-in waiting");
            return false;
        }
        // A second copy of the same link finds nothing to answer.
        CancelBrowserSignIn();
        var code = OAuthCallback.Code(url);
        await CompleteLoginAsync(await SignInApi().AppExchangeAsync(code, request.Verifier), BrowserSignIn.Provider);
        return true;
    }

    /// <summary>The user gave up waiting for the browser.</summary>
    public void CancelOAuth()
    {
        if (_pending is null) return;
        _pending = null;
        Raise(nameof(PendingProvider));
    }

    /// <summary>
    /// Finishes a web sign-in from the <c>d1vai://login</c> callback. False (nothing done) when the
    /// URL is not a login callback, someone is signed in and not adding an account, or no sign-in started here is
    /// waiting for this callback (missing, expired, or a different <c>app_state</c>): a link from
    /// any web page must not sign the app into another account. Throws when the provider reported
    /// an error or the exchange failed.
    /// </summary>
    public async Task<bool> HandleCallbackAsync(Uri url)
    {
        if (!OAuthCallback.IsLoginCallback(url) || (IsSignedIn && !IsAddingAccount)) return false;
        if (BrowserSignIn.IsCallback(url)) return await FinishBrowserSignInAsync(url);
        var pending = _pending;
        if (pending is null || pending.IsExpired(_time.GetUtcNow()))
        {
            _log.Trace("account: ignored a sign-in callback with no sign-in waiting");
            return false;
        }
        if (!CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(OAuthCallback.State(url) ?? ""), System.Text.Encoding.UTF8.GetBytes(pending.State)))
        {
            _log.Trace("account: ignored a sign-in callback for another sign-in");
            return false;
        }
        _pending = null;
        Raise(nameof(PendingProvider));
        var provider = OAuthCallback.Provider(url) is { } named && named == pending.Provider ? named : pending.Provider;
        var code = OAuthCallback.Code(url);
        await CompleteLoginAsync(await SignInApi().OAuthExchangeAsync(provider, code), provider.Id());
        return true;
    }

    // MARK: Accounts

    /// <summary>Shows the sign-in screen while the current account stays as it is.</summary>
    public void BeginAddingAccount()
    {
        if (!IsSignedIn) return;
        CancelOAuth();
        CancelBrowserSignIn();
        SwitchError = null;
        IsAddingAccount = true;
    }

    public void CancelAddingAccount()
    {
        if (!IsAddingAccount) return;
        CancelOAuth();
        CancelBrowserSignIn();
        IsAddingAccount = false;
    }

    /// <summary>Signs out of the current account and goes on with the next saved one, if there is one.</summary>
    public async Task SignOutCurrentAsync()
    {
        if (!IsSignedIn) return;
        var next = OtherAccounts.FirstOrDefault()?.Id;
        SignOut();
        if (next is { } id) await SwitchAccountAsync(id);
    }

    /// <summary>Signs out of one account. The others stay saved and signed in.</summary>
    public async Task RemoveAccountAsync(long id)
    {
        if (IsSignedIn && _user?.Id == id) await SignOutCurrentAsync();
        else Forget(id);
    }

    /// <summary>
    /// Signs in to a saved account. Its token is checked first, so nothing changes when the server
    /// cannot be reached; a rejected token removes the account.
    /// </summary>
    public async Task SwitchAccountAsync(long id)
    {
        if (IsSwitching || _phase is not (AccountPhase.SignedIn or AccountPhase.SignedOut)) return;
        if (IsSignedIn && _user?.Id == id)
        {
            CancelAddingAccount();
            return;
        }
        IsSwitching = true;
        try
        {
            SwitchError = null;
            SessionExpired = false;
            string? token = null;
            try { token = AccountApiClient.NormalizedToken(_tokens.Read(id)); }
            catch (Exception e) { _log.Trace($"account: a saved session could not be read ({e.GetType().Name})"); }
            if (token is null)
            {
                Forget(id);
                SessionExpired = true;
                return;
            }
            var api = _api.Scoped(token);
            var rejected = false;
            api.SessionInvalid += _ => rejected = true;
            var epoch = _epoch;
            try
            {
                var fresh = await api.UserInfoAsync();
                if (epoch != _epoch) return;
                // The check may have renewed the token.
                await ActivateAsync(api.Token ?? token, fresh);
                _log.Trace("account: switched");
            }
            catch (AccountApiException e)
            {
                if (epoch != _epoch) return;
                if (rejected)
                {
                    Forget(id);
                    SessionExpired = true;
                    _log.Trace("account: a saved session was rejected");
                }
                else if (!e.IsCancelled) SwitchError = e;
            }
            catch (Exception e)
            {
                // The token could not be stored.
                _log.Trace($"account: not switched ({e.GetType().Name})");
                SwitchError = AccountApiException.From(e);
            }
        }
        finally
        {
            IsSwitching = false;
        }
    }

    /// <summary>
    /// Called while <see cref="SessionEnded"/> is raised: the next account is not set up before
    /// <paramref name="cleanup"/> has ended.
    /// </summary>
    public void DelayNextSession(Task cleanup) => _cleanup = Settled(_cleanup, cleanup);

    private async Task Settled(Task previous, Task next)
    {
        try { await Task.WhenAll(previous, next); }
        catch (Exception e) { _log.Trace($"account: clearing the previous account failed ({e.GetType().Name})"); }
    }

    // MARK: Session

    public async Task RefreshUserAsync()
    {
        var epoch = _epoch;
        var fresh = await _api.UserInfoAsync();
        // Another account may have taken over while the request was in flight.
        if (!IsSignedIn || epoch != _epoch) return;
        User = fresh;
        _cache.Set(UserCacheKey, fresh.ToCacheJson());
        if (_api.Token is { } token) Remember(fresh, token);
    }

    /// <summary>Reloads the plan. Concurrent calls share one request; a failure keeps the last plan.</summary>
    public Task RefreshMembershipAsync()
    {
        if (!IsSignedIn) return Task.CompletedTask;
        if (_membershipLoad is { IsCompleted: false } running) return running;
        var generation = _membershipGeneration;
        _membershipLoad = LoadMembershipAsync(generation);
        return _membershipLoad;
    }

    private async Task LoadMembershipAsync(int generation)
    {
        try
        {
            var fresh = await _api.MembershipAsync();
            if (generation != _membershipGeneration || !IsSignedIn) return;
            Membership = fresh;
            _cache.Set(MembershipCacheKey, fresh.ToCacheJson());
        }
        catch (AccountApiException e)
        {
            _log.Trace($"account: plan not refreshed ({e.Kind})");
        }
    }

    /// <summary>The app came back to the foreground or online: refresh the token if due, and the plan.</summary>
    public async Task RefreshOnActivationAsync()
    {
        if (!IsSignedIn) return;
        await _api.RefreshIfDueAsync();
        await RefreshMembershipAsync();
    }

    /// <summary>
    /// Signing out only clears local state (and the daemon's default environment, see
    /// AccountWorkbenchLink); the server keeps no session to revoke from here. The account is
    /// removed from the saved ones.
    /// </summary>
    public void SignOut()
    {
        var wasSignedIn = IsSignedIn;
        if (wasSignedIn && _user is { } user) Forget(user.Id);
        ClearSession();
        SessionExpired = false;
        _log.Trace("account: signed out");
        if (wasSignedIn) SessionEnded?.Invoke(AccountSessionEnd.SignedOut);
    }

    private AccountApiClient SignInApi() => IsSignedIn ? _api.Scoped(null) : _api;

    private async Task CompleteLoginAsync(string rawToken, string method)
    {
        var token = AccountApiClient.NormalizedToken(rawToken) ?? throw new AccountApiException(AccountErrorKind.Decoding, "Empty token");
        // The current account keeps the shared client until this one is accepted.
        var api = _api.Scoped(token);
        var fresh = await api.UserInfoAsync();
        if (!fresh.HasReferralCode)
        {
            // New accounts are attached to the default invitation. Best effort: never blocks sign-in.
            try
            {
                await api.AcceptInvitationAsync(DefaultInviteCode);
                try { fresh = await api.UserInfoAsync(); } catch (AccountApiException) { }
            }
            catch (AccountApiException) { }
        }
        _log.Trace($"account: signed in ({method})");
        await ActivateAsync(api.Token ?? token, fresh);
    }

    /// <summary>
    /// Makes <paramref name="token"/> the session. Leaving another account, its cleanup ends before
    /// the new token is used or the new user shown.
    /// </summary>
    private async Task ActivateAsync(string token, AccountUser fresh)
    {
        var changes = IsSignedIn && _user?.Id != fresh.Id;
        _tokens.Write(token);
        Remember(fresh, token);
        _cache.Set(UserCacheKey, fresh.ToCacheJson());
        SessionExpired = false;
        SwitchError = null;
        if (changes)
        {
            _api.Token = null;
            _cache.Set(MembershipCacheKey, null);
            DropSessionState();
            Phase = AccountPhase.Switching;
            User = null;
            Membership = null;
            SessionEnded?.Invoke(AccountSessionEnd.Switched);
        }
        var epoch = ++_epoch;
        await _cleanup;
        if (epoch != _epoch) return;
        _api.Token = token;
        User = fresh;
        IsAddingAccount = false;
        if (_phase != AccountPhase.SignedIn) _sessionNumber++;
        Phase = AccountPhase.SignedIn;
        SignedInEvent?.Invoke();
        StartRefreshTimer();
        _ = RefreshMembershipAsync();
    }

    /// <summary>Only for the token in use: a late answer to the previous account says nothing about this one.</summary>
    private void ExpireSession(string token)
    {
        if (!IsSignedIn || _api.Token != token) return;
        if (_user is { } user) Forget(user.Id);
        ClearSession();
        SessionExpired = true;
        _log.Trace("account: session expired");
        SessionEnded?.Invoke(AccountSessionEnd.Expired);
    }

    private void ClearSession()
    {
        _epoch++;
        _api.Token = null;
        try { _tokens.Delete(); } catch (Exception e) { _log.Trace($"account: the stored session could not be removed ({e.GetType().Name})"); }
        _cache.Set(UserCacheKey, null);
        _cache.Set(MembershipCacheKey, null);
        DropSessionState();
        IsAddingAccount = false;
        User = null;
        Membership = null;
        Phase = AccountPhase.SignedOut;
    }

    private void DropSessionState()
    {
        _membershipGeneration++;
        _membershipLoad = null;
        _browser = null;
        _pending = null;
        _refreshTimer?.Dispose();
        _refreshTimer = null;
    }

    /// <summary>Saves or updates the account. Does nothing when its token cannot be stored.</summary>
    private void Remember(AccountUser user, string token)
    {
        if (user.Id <= 0) return;
        try
        {
            if (_tokens.Read(user.Id) != token) _tokens.Write(user.Id, token);
        }
        catch (Exception e)
        {
            _log.Trace($"account: the account could not be saved ({e.GetType().Name})");
            return;
        }
        var account = SavedAccount.From(user);
        var index = _accounts.FindIndex(a => a.Id == user.Id);
        if (index >= 0 && _accounts[index] == account) return;
        var next = _accounts.ToList();
        if (index >= 0) next[index] = account; else next.Add(account);
        SaveAccounts(next);
    }

    private void Forget(long id)
    {
        try { _tokens.Delete(id); }
        catch (Exception e) { _log.Trace($"account: a saved session could not be removed ({e.GetType().Name})"); }
        if (_accounts.Any(a => a.Id == id)) SaveAccounts(_accounts.Where(a => a.Id != id).ToList());
    }

    private void SaveAccounts(List<SavedAccount> accounts)
    {
        _accounts = accounts;
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartArray();
            foreach (var a in accounts)
            {
                w.WriteStartObject();
                w.WriteNumber("id", a.Id);
                w.WriteString("name", a.Name);
                if (a.Email is not null) w.WriteString("email", a.Email);
                w.WriteString("picture", a.Picture);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        _cache.Set(SavedAccountsKey, Encoding.UTF8.GetString(stream.ToArray()));
        Raise(nameof(Accounts));
    }

    private static List<SavedAccount> ReadAccounts(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray()
                .Select(e => new SavedAccount(Lenient.Long(e, "id") ?? 0, Lenient.Str(e, "name") ?? "", Lenient.Str(e, "email"), Lenient.Str(e, "picture") ?? ""))
                .Where(a => a.Id > 0).DistinctBy(a => a.Id).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void OnTokenRefreshed(string token)
    {
        // Any thread. Stored only while that token is still the session's.
        _ui.Post(() =>
        {
            if (!IsSignedIn || _api.Token != token) return;
            try
            {
                _tokens.Write(token);
                if (_user is { } user) Remember(user, token);
            }
            catch (Exception e) { _log.Trace($"account: the refreshed session could not be stored ({e.GetType().Name})"); }
        });
    }

    private void StartRefreshTimer()
    {
        _refreshTimer?.Dispose();
        _refreshTimer = _time.CreateTimer(_ => _ = _api.RefreshIfDueAsync(), null, RefreshCheckInterval, RefreshCheckInterval);
    }

    private void Set<T>(ref T field, T value, string name)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
        if (name == nameof(Phase)) Raise(nameof(IsSignedIn));
        if (name == nameof(Membership)) Raise(nameof(Plan));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private sealed record PendingOAuth(OAuthProvider Provider, string State, DateTimeOffset StartedAt)
    {
        public bool IsExpired(DateTimeOffset now) => now - StartedAt > OAuthWindow;
        public override string ToString() => $"PendingOAuth({Provider})";
    }

    public override string ToString() => $"AccountStore({Phase})";
}
