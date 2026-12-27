using System.Text.Json;
using D1V.Core.Json;

namespace D1V.Core.Protocol;

// Cloud Computer (`remote.*`): d1v-cli/docs/local-daemon/remote-control.md, sections 4 to 6.

/// <summary>The link between the daemon and the relay.</summary>
public enum LocalRemoteConnection { Off, Connecting, Online, Offline, Rejected, Unknown }

/// <summary>What a device may do.</summary>
public enum LocalRemoteAccess { View, Control, Full, Unknown }

/// <summary>A device that was let in; also a device of the account that was not yet.</summary>
public sealed record LocalRemoteDevice(string DeviceId, string Name, string Platform, string Model = "",
    LocalRemoteAccess Access = LocalRemoteAccess.Unknown, bool Online = false, long AddedAt = 0, long LastSeenAt = 0) : IWire<LocalRemoteDevice>
{
    public static LocalRemoteDevice Read(JsonElement e) => new(e.Str("device_id"), e.StrOr("name", ""), e.StrOr("platform", ""), e.StrOr("model", ""),
        e.OptEnum<LocalRemoteAccess>("access") ?? LocalRemoteAccess.Unknown, e.BoolOr("online", false), e.LongOr("added_at", 0), e.LongOr("last_seen_at", 0));

    public void Write(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("device_id", DeviceId);
        w.WriteString("name", Name);
        w.WriteString("platform", Platform);
        w.WriteString("model", Model);
        w.Enum("access", Access);
        w.WriteBoolean("online", Online);
        w.WriteNumber("added_at", AddedAt);
        w.WriteNumber("last_seen_at", LastSeenAt);
        w.WriteEndObject();
    }
}

/// <summary>A device asking to be let in.</summary>
/// <param name="ExpiresAt">Unix ms; 0 when the daemon gives none.</param>
public sealed record LocalRemoteRequest(string RequestId, string DeviceId, string Name, string Platform, string Model, string Code, long ExpiresAt = 0)
    : IWire<LocalRemoteRequest>
{
    public bool IsExpired(DateTimeOffset now) => ExpiresAt > 0 && ExpiresAt <= now.ToUnixTimeMilliseconds();

    public static LocalRemoteRequest Read(JsonElement e) => new(e.Str("request_id"), e.StrOr("device_id", ""), e.StrOr("name", ""),
        e.StrOr("platform", ""), e.StrOr("model", ""), e.StrOr("code", ""), e.LongOr("expires_at", 0));

    public void Write(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("request_id", RequestId);
        w.WriteString("device_id", DeviceId);
        w.WriteString("name", Name);
        w.WriteString("platform", Platform);
        w.WriteString("model", Model);
        w.WriteString("code", Code);
        w.WriteNumber("expires_at", ExpiresAt);
        w.WriteEndObject();
    }
}

/// <summary><c>RemoteStatus</c>.</summary>
public sealed record LocalRemoteStatus : IWire<LocalRemoteStatus>
{
    public bool Enabled { get; init; }
    public LocalRemoteConnection Connection { get; init; } = LocalRemoteConnection.Off;
    public string? Problem { get; init; }
    public string Name { get; init; } = "";
    public string HostId { get; init; } = "";
    public string? AccountId { get; init; }
    public string? AccountLabel { get; init; }
    public bool KeepAwake { get; init; } = true;
    public ValueList<LocalRemoteDevice> Devices { get; init; } = ValueList<LocalRemoteDevice>.Empty;
    public ValueList<LocalRemoteRequest> Requests { get; init; } = ValueList<LocalRemoteRequest>.Empty;
    /// <summary>Devices of the account that are not in <see cref="Devices"/>.</summary>
    public ValueList<LocalRemoteDevice> SignedIn { get; init; } = ValueList<LocalRemoteDevice>.Empty;
    /// <summary>The relay's last word on the plan; an older daemon or relay says nothing.</summary>
    public bool Paused { get; init; }
    public string? Plan { get; init; }
    public int? MaxComputers { get; init; }

    public static LocalRemoteStatus Read(JsonElement e) => new()
    {
        Enabled = e.Bool("enabled"),
        Connection = e.OptEnum<LocalRemoteConnection>("connection") ?? LocalRemoteConnection.Unknown,
        Problem = e.OptStr("problem"),
        Name = e.StrOr("name", ""),
        HostId = e.StrOr("host_id", ""),
        AccountId = e.OptStr("account_id") is { Length: > 0 } id ? id : null,
        AccountLabel = e.OptStr("account_label"),
        KeepAwake = e.BoolOr("keep_awake", true),
        Devices = e.ListOr("devices", LocalRemoteDevice.Read),
        Requests = e.ListOr("requests", LocalRemoteRequest.Read),
        SignedIn = e.ListOr("signed_in", LocalRemoteDevice.Read),
        Paused = e.BoolOr("paused", false),
        Plan = e.OptStr("plan"),
        MaxComputers = e.OptLong("max_computers") is { } max ? (int)max : null,
    };

    public void Write(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteBoolean("enabled", Enabled);
        w.Enum("connection", Connection);
        w.Opt("problem", Problem);
        w.WriteString("name", Name);
        w.WriteString("host_id", HostId);
        w.Opt("account_id", AccountId);
        w.Opt("account_label", AccountLabel);
        w.WriteBoolean("keep_awake", KeepAwake);
        List("devices", Devices);
        List("requests", Requests);
        List("signed_in", SignedIn);
        w.WriteBoolean("paused", Paused);
        w.Opt("plan", Plan);
        w.Opt("max_computers", (long?)MaxComputers);
        w.WriteEndObject();

        void List<T>(string name, ValueList<T> items) where T : IWire<T>
        {
            w.WritePropertyName(name);
            w.WriteStartArray();
            foreach (var item in items) item.Write(w);
            w.WriteEndArray();
        }
    }
}

/// <summary><c>remote.enable</c> params. The user token is a secret: <c>ToString</c> never shows it.</summary>
public sealed record LocalRemoteEnableParams(string UserToken, string AccountId, string AccountLabel, string Name) : IWire<LocalRemoteEnableParams>
{
    public static LocalRemoteEnableParams Read(JsonElement e) => new(e.Str("user_token"), e.Str("account_id"), e.StrOr("account_label", ""), e.StrOr("name", ""));

    public void Write(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("user_token", UserToken);
        w.WriteString("account_id", AccountId);
        w.WriteString("account_label", AccountLabel);
        w.WriteString("name", Name);
        w.WriteEndObject();
    }

    public override string ToString() => $"LocalRemoteEnableParams {{ AccountId = {AccountId}, UserToken = <redacted> }}";
}
