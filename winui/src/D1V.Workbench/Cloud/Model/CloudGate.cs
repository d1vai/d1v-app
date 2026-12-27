using D1V.Core.Account;

namespace D1V.Workbench.Cloud;

/// <summary>What a cloud page shows instead of, or around, its content.</summary>
public enum CloudScreen
{
    /// <summary>The stored session is still being read.</summary>
    Restoring,
    SignedOut,
    /// <summary>Offline and nothing loaded yet.</summary>
    Offline,
    Content,
}

public static class CloudGate
{
    public static CloudScreen Evaluate(AccountPhase phase, bool online, bool hasData) => phase switch
    {
        AccountPhase.Restoring or AccountPhase.Switching => CloudScreen.Restoring,
        AccountPhase.SignedOut => CloudScreen.SignedOut,
        _ => !online && !hasData ? CloudScreen.Offline : CloudScreen.Content,
    };
}
