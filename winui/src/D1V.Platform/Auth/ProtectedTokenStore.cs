using System.Security.Cryptography;
using System.Text;
using D1V.Core.Account;

namespace D1V.Platform.Auth;

/// <summary>
/// The account token for this Windows user only (the Mac keeps it in the Keychain): DPAPI with
/// <see cref="DataProtectionScope.CurrentUser"/> and an app-specific entropy, in one file under
/// <c>%LOCALAPPDATA%\D1V\secrets</c>. Another user, or the same file copied to another PC, cannot
/// decrypt it (it then reads as signed out). Writes are atomic (temp file + replace).
/// The other saved accounts' tokens are kept the same way, one file each.
/// The token is never logged and never put in settings, command lines or crash reports.
/// </summary>
public sealed class ProtectedTokenStore : IAccountTokenStore
{
    public const string FileName = "account-session.bin";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ai.d1v.windows.account-token.v1");
    private readonly string _directory;
    private readonly object _gate = new();

    public ProtectedTokenStore(string directory) => _directory = directory;

    public string FilePath => Path.Combine(_directory, FileName);

    private string AccountPath(long accountId) => Path.Combine(_directory, $"account-{accountId.ToString(System.Globalization.CultureInfo.InvariantCulture)}.bin");

    public string? Read() => ReadFile(FilePath);
    public string? Read(long accountId) => ReadFile(AccountPath(accountId));
    public void Write(string token) => WriteFile(FilePath, token);
    public void Write(long accountId, string token) => WriteFile(AccountPath(accountId), token);
    public void Delete() => DeleteFile(FilePath);
    public void Delete(long accountId) => DeleteFile(AccountPath(accountId));

    private string? ReadFile(string path)
    {
        lock (_gate)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
                try { return Encoding.UTF8.GetString(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private void WriteFile(string path, string token)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_directory);
            var plain = Encoding.UTF8.GetBytes(token);
            byte[] sealedBytes;
            try { sealedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, sealedBytes);
            File.Move(temp, path, overwrite: true);
        }
    }

    private void DeleteFile(string path)
    {
        lock (_gate)
        {
            try { File.Delete(path); } catch (DirectoryNotFoundException) { }
            try { File.Delete(path + ".tmp"); } catch (DirectoryNotFoundException) { }
        }
    }

    public override string ToString() => "ProtectedTokenStore(DPAPI, current user)";
}
