using System.Text.Json;
using D1V.Core.Account;

namespace D1V.Core.Cloud;

// The preview deploy and production release of DeploymentModels.swift.

/// <summary>Response of <c>POST …/preview</c> and <c>GET …/preview/status</c>.</summary>
public sealed record DeployResponse(bool Success, string Message = "", string? ErrorSummary = null, string? Url = null)
{
    public static DeployResponse From(JsonElement e) => new(
        Lenient.Bool(e, "success") ?? false,
        Read.Str(e, "message"),
        Lenient.Str(e, "error_summary"),
        new[] { Lenient.Str(e, "production_url"), Lenient.Str(e, "vercel_url") }.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)));
}

public enum PreviewDeployPhase { Idle, Building, Ready, Failed }

/// <param name="Detail">The provider's stage while building (may be null), the error when failed.</param>
public sealed record PreviewDeployState(PreviewDeployPhase Phase, string? Detail = null, Uri? Url = null);

/// <summary>
/// Turns successive <c>preview/status</c> responses into a state. The deploy runs in the
/// background after it is accepted, so for a short while the status still describes the previous
/// one: "ready" or "failed" is only believed once an in-progress state was seen, or after the grace period.
/// </summary>
public sealed class PreviewDeployTracker(DateTimeOffset startedAt)
{
    public static readonly TimeSpan GracePeriod = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(600);
    private bool _sawInProgress;

    public PreviewDeployState Interpret(DeployResponse response, DateTimeOffset now)
    {
        var elapsed = now - startedAt;
        var settled = _sawInProgress || elapsed >= GracePeriod;
        var building = new PreviewDeployState(PreviewDeployPhase.Building);
        if (elapsed >= Timeout) return new(PreviewDeployPhase.Failed, response.ErrorSummary ?? response.Message);
        if (response.Success) return settled ? new(PreviewDeployPhase.Ready, Url: CloudLinks.Web(response.Url)) : building;
        var message = response.Message.Trim();
        var lowered = message.ToLowerInvariant();
        const string prefix = "deployment state:";
        if (lowered.StartsWith(prefix, StringComparison.Ordinal))
        {
            var stage = message[prefix.Length..].Trim().ToUpperInvariant();
            if (stage is "ERROR" or "CANCELED" or "CANCELLED" or "FAILED")
                return settled ? new(PreviewDeployPhase.Failed, response.ErrorSummary ?? stage) : building;
            _sawInProgress = true;
            return new(PreviewDeployPhase.Building, stage.Length == 0 ? null : stage);
        }
        if (lowered == "dev project is being prepared")
        {
            _sawInProgress = true;
            return building;
        }
        if (lowered is "no deployment found" or "deployment status temporarily unavailable" or "") return building;
        return settled ? new(PreviewDeployPhase.Failed, response.ErrorSummary ?? message) : building;
    }
}

public sealed record ReleaseVariable(string Key, string? Summary = null, bool IsSensitive = true, bool IsPlatformManaged = false,
    string? ValuePreview = null, bool ProdConfigured = false, string? RecommendedAction = null)
{
    public static ReleaseVariable From(JsonElement e) => new(Read.Str(e, "key"), Lenient.Str(e, "description"),
        Lenient.Bool(e, "is_sensitive") ?? true, Lenient.Str(e, "source") == "platform", Lenient.Str(e, "value_preview"),
        Lenient.Bool(e, "prod_configured") ?? false, Lenient.Str(e, "recommended_action"));
}

/// <summary><c>GET /api/deployment/{id}/release-preflight</c>.</summary>
public sealed record ReleasePreflight(bool FirstRelease, string Mode, string DevDatabase, string ProdDatabase, bool CanCopyDevelopmentData,
    IReadOnlyList<ReleaseVariable> Variables)
{
    public static ReleasePreflight From(JsonElement e)
    {
        var db = Lenient.Obj(e, "database");
        return new(Lenient.Bool(e, "first_release") ?? false, Lenient.Str(e, "mode") ?? "isolated",
            (db is { } a ? Lenient.Str(a, "dev_status") : null) ?? "not_configured",
            (db is { } b ? Lenient.Str(b, "prod_status") : null) ?? "not_created",
            db is { } c && (Lenient.Bool(c, "can_copy_development_data") ?? false),
            Read.List(e, "variables", ReleaseVariable.From).Where(v => v.Key.Length > 0).ToList());
    }
}

public enum ReleaseEnvAction { ReuseDev, UseProdExisting, SetProd, Omit }

public static class ReleaseEnvActions
{
    public static string Wire(this ReleaseEnvAction action) => action switch
    {
        ReleaseEnvAction.ReuseDev => "reuse_dev",
        ReleaseEnvAction.UseProdExisting => "use_prod_existing",
        ReleaseEnvAction.SetProd => "set_prod",
        _ => "omit",
    };

    public static ReleaseEnvAction? Parse(string? wire) => Enum.GetValues<ReleaseEnvAction>().Where(a => a.Wire() == wire)
        .Select(a => (ReleaseEnvAction?)a).FirstOrDefault();
}

/// <summary>The choices of a release, and the rules for when they can be submitted.</summary>
public sealed class ReleaseDraft
{
    private readonly ReleasePreflight _preflight;

    /// <summary>Keeps a production value when one exists, else follows the server's recommendation.</summary>
    public ReleaseDraft(ReleasePreflight preflight)
    {
        _preflight = preflight;
        foreach (var v in preflight.Variables)
            Actions[v.Key] = v.ProdConfigured ? ReleaseEnvAction.UseProdExisting : ReleaseEnvActions.Parse(v.RecommendedAction) ?? ReleaseEnvAction.Omit;
    }

    public bool CopyDevelopmentData { get; set; }
    public bool ConfirmedReuse { get; set; }
    public Dictionary<string, ReleaseEnvAction> Actions { get; } = new(StringComparer.Ordinal);
    /// <summary>Production values typed for <see cref="ReleaseEnvAction.SetProd"/>: secrets.</summary>
    public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

    public bool CanCopyData => _preflight.FirstRelease && _preflight.CanCopyDevelopmentData;

    /// <summary>"Keep production value" only makes sense when production already has one.</summary>
    public IReadOnlyList<ReleaseEnvAction> Available(ReleaseVariable variable) =>
        Enum.GetValues<ReleaseEnvAction>().Where(a => a != ReleaseEnvAction.UseProdExisting || variable.ProdConfigured).ToList();

    public bool RequiresReuseConfirmation => Actions.ContainsValue(ReleaseEnvAction.ReuseDev);

    public bool CanSubmit => Actions.All(a => a.Value != ReleaseEnvAction.SetProd || !string.IsNullOrWhiteSpace(Values.GetValueOrDefault(a.Key)))
        && (!RequiresReuseConfirmation || ConfirmedReuse);

    public byte[] ToJson(string projectId, DateTimeOffset now) => ProjectsApi.Json(w =>
    {
        w.WriteString("idempotency_key", $"app-{projectId}-{now.ToUnixTimeMilliseconds()}");
        w.WriteBoolean("confirm_managed_reuse", RequiresReuseConfirmation && ConfirmedReuse);
        w.WriteBoolean("copy_development_data", CanCopyData && CopyDevelopmentData);
        w.WriteStartArray("environment_decisions");
        foreach (var variable in _preflight.Variables)
        {
            var action = Actions[variable.Key];
            w.WriteStartObject();
            w.WriteString("key", variable.Key);
            w.WriteString("action", action.Wire());
            if (action == ReleaseEnvAction.SetProd) w.WriteString("value", Values.GetValueOrDefault(variable.Key, ""));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    });
}

/// <summary>The steps of a release, in order.</summary>
public enum ReleasePhase { Preflight, ProvisioningDatabase, ValidatingSchema, CopyingDevelopmentData, MergingCode, SyncingEnvironment, Deploying, Verifying, Completed }

public enum ReleaseStepState { Pending, Active, Done, Failed }

public sealed record ProductionRelease(string Id, string Status, ReleasePhase Phase, bool FirstRelease = false, bool CopyDevelopmentData = false,
    string? ErrorCode = null, string? ErrorMessage = null, string? ProductionUrl = null)
{
    public bool IsActive => Status is "pending" or "running";
    public bool IsSucceeded => Status == "succeeded";
    public bool IsFailed => Status == "failed";

    public IReadOnlyList<ReleasePhase> Steps => Enum.GetValues<ReleasePhase>().Where(p => p switch
    {
        ReleasePhase.ProvisioningDatabase => FirstRelease,
        ReleasePhase.CopyingDevelopmentData => CopyDevelopmentData,
        ReleasePhase.Completed => false,
        _ => true,
    }).ToList();

    public ReleaseStepState StateOf(ReleasePhase step)
    {
        if (IsSucceeded || step < Phase) return ReleaseStepState.Done;
        if (step > Phase) return ReleaseStepState.Pending;
        return IsFailed ? ReleaseStepState.Failed : ReleaseStepState.Active;
    }

    public static ProductionRelease From(JsonElement e) => new(
        Read.Str(e, "release_id", "id"),
        Lenient.Str(e, "status") ?? "pending",
        Enum.TryParse<ReleasePhase>((Lenient.Str(e, "phase") ?? "").Replace("_", ""), ignoreCase: true, out var phase) ? phase : ReleasePhase.Preflight,
        Lenient.Bool(e, "first_release") ?? false,
        Lenient.Bool(e, "copy_development_data") ?? false,
        Lenient.Str(e, "error_code"),
        Lenient.Str(e, "error_message") ?? Lenient.Str(e, "error"),
        Lenient.Str(e, "production_url"));
}
