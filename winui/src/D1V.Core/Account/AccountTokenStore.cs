namespace D1V.Core.Account;

/// <summary>
/// Where the bearer token lives between launches (KeychainStore.swift: the app keeps only this one
/// secret). The Windows implementation encrypts it for the current Windows user
/// (D1V.Platform.Auth). Implementations are thread-safe and never log the value.
/// </summary>
public interface IAccountTokenStore
{
    /// <summary>The stored token, or null (none, or unreadable — e.g. copied from another user).</summary>
    string? Read();

    void Write(string token);

    /// <summary>Removes the token; no error when there is none.</summary>
    void Delete();

    // The same three for the token of one saved account (for switching), each kept apart.

    string? Read(long accountId);

    void Write(long accountId, string token);

    void Delete(long accountId);
}

/// <summary>A token store in memory: demo mode, screenshots and tests.</summary>
public sealed class MemoryAccountTokenStore(string? token = null) : IAccountTokenStore
{
    private readonly object _gate = new();
    private string? _token = token;
    private readonly Dictionary<long, string> _accounts = [];

    /// <summary>How many times the token was written (tests).</summary>
    public int Writes { get; private set; }

    public string? Read() { lock (_gate) return _token; }

    public void Write(string token) { lock (_gate) { _token = token; Writes++; } }

    public void Delete() { lock (_gate) _token = null; }

    public string? Read(long accountId) { lock (_gate) return _accounts.GetValueOrDefault(accountId); }

    public void Write(long accountId, string token) { lock (_gate) _accounts[accountId] = token; }

    public void Delete(long accountId) { lock (_gate) _accounts.Remove(accountId); }

    public override string ToString() => $"MemoryAccountTokenStore({(Read() is null ? "empty" : "set")})";
}
