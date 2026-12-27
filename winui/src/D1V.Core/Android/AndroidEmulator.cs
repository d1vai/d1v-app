using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace D1V.Core.Android;

/// <summary>A virtual device that is running, and how to reach its controls (AndroidEmulator.swift).</summary>
/// <param name="Width">The screen's width in pixels, upright. Touches are given in it.</param>
public sealed record AndroidEmulator(string Name, string Serial, int Port, string? Token, int Width, int Height)
{
    /// <summary>The token stays out of logs and error reports.</summary>
    public override string ToString() => $"{Name} ({Serial}, port {Port})";

    /// <summary>Every running emulator leaves a file here, whoever started it.</summary>
    public static string RunningFolder(string localAppData) => Path.Combine(localAppData, "Temp", "avd", "running");

    /// <summary>The running emulators; <paramref name="alive"/> drops the files a crashed one left behind.</summary>
    public static IReadOnlyList<AndroidEmulator> Running(string folder, Func<int, bool> alive)
    {
        string[] entries;
        try { entries = Directory.Exists(folder) ? Directory.GetFiles(folder, "pid_*.ini") : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        var result = new List<AndroidEmulator>();
        foreach (var entry in entries)
        {
            var name = Path.GetFileNameWithoutExtension(entry);
            if (!int.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 || !alive(pid)) continue;
            if (AndroidSdk.Settings(entry) is { } settings && From(settings) is { } emulator) result.Add(emulator);
        }
        result.Sort((a, b) => AndroidSdk.NaturalCompare(a.Name, b.Name));
        return result;
    }

    public static AndroidEmulator? From(IReadOnlyDictionary<string, string> settings)
    {
        if (!ushort.TryParse(settings.GetValueOrDefault("grpc.port"), out var port) || port == 0) return null;
        if (!ushort.TryParse(settings.GetValueOrDefault("port.serial"), out var console)) return null;
        // The id is the file's name; the name can be one made for people.
        var name = settings.GetValueOrDefault("avd.id") is { } id && !id.StartsWith('<') ? id : settings.GetValueOrDefault("avd.name");
        if (name is null) return null;
        var config = settings.GetValueOrDefault("avd.dir") is { Length: > 0 } dir ? AndroidSdk.Settings(Path.Combine(dir, "config.ini")) : null;
        int.TryParse(config?.GetValueOrDefault("hw.lcd.width"), out var width);
        int.TryParse(config?.GetValueOrDefault("hw.lcd.height"), out var height);
        if (width <= 0 || height <= 0) (width, height) = (1080, 2400);
        var token = settings.GetValueOrDefault("grpc.token") is { Length: > 0 } t ? t : null;
        return new(name, "emulator-" + console, port, token, width, height);
    }
}

/// <summary>A frame of the screen as BGRA pixels, top row first.</summary>
/// <param name="Rotation">Quarter turns of the device, as Android counts them.</param>
public sealed record AndroidFrame(int Width, int Height, int Rotation, byte[] Pixels);

public enum AndroidKey { Back, Home, Overview }

/// <summary>The messages of <c>android.emulation.control.EmulatorController</c> D1V sends and reads.</summary>
public static class EmulatorMessages
{
    public static (string Method, byte[] Body) Touch(int x, int y, bool down)
    {
        var message = new ProtoWriter();
        message.Message(1, touch =>
        {
            touch.Int(1, x);
            touch.Int(2, y);
            touch.Int(4, down ? 512 : 0);
        });
        return ("sendTouch", message.ToArray());
    }

    /// <summary>A key by its web name: "Enter", "ArrowUp" …</summary>
    public static (string Method, byte[] Body) Press(string key)
    {
        var message = new ProtoWriter();
        message.Int(2, 2);
        message.String(4, key);
        return ("sendKey", message.ToArray());
    }

    public static (string Method, byte[] Body) Press(AndroidKey key) =>
        Press(key switch { AndroidKey.Back => "GoBack", AndroidKey.Home => "GoHome", _ => "AppSwitch" });

    /// <summary>Android's key events only know ASCII. Anything else goes over the clipboard.</summary>
    public static IReadOnlyList<(string Method, byte[] Body)> Type(string text)
    {
        if (text.Length is 0 or > 64 || text.Any(c => c is < ' ' or > '~')) return Paste(text);
        var message = new ProtoWriter();
        message.String(5, text);
        return [("sendKey", message.ToArray())];
    }

    public static IReadOnlyList<(string Method, byte[] Body)> Paste(string text)
    {
        if (text.Length == 0) return [];
        var clip = new ProtoWriter();
        clip.String(1, text);
        var key = new ProtoWriter();
        key.Int(1, 1);
        key.Int(2, 2);
        key.Int(3, 135); // KEY_PASTE
        return [("setClipboard", clip.ToArray()), ("sendKey", key.ToArray())];
    }

    public static (string Method, byte[] Body) Turn(bool landscape)
    {
        var message = new ProtoWriter();
        message.Int(1, 1);
        message.Message(3, value => value.Floats(1, [0, 0, landscape ? 90 : 0]));
        return ("setPhysicalModel", message.ToArray());
    }

    /// <summary>Asks for RGBA frames no larger than 1440 pixels on a side.</summary>
    public static byte[] ScreenshotFormat()
    {
        var message = new ProtoWriter();
        message.Int(1, 1);
        message.Int(3, 1440);
        message.Int(4, 1440);
        return message.ToArray();
    }

    /// <summary>EmulatorStatus.booted.</summary>
    public static bool Booted(ReadOnlyMemory<byte> status)
    {
        var reader = new ProtoReader(status);
        while (reader.Next(out var field, out var number, out _))
            if (field == 3) return number != 0;
        return false;
    }

    /// <summary>An Image message; null also for the empty picture of a screen that is off.</summary>
    public static AndroidFrame? Frame(ReadOnlyMemory<byte> message)
    {
        long width = 0, height = 0;
        var rotation = 0;
        ReadOnlyMemory<byte> pixels = default;
        var reader = new ProtoReader(message);
        while (reader.Next(out var field, out _, out var data))
        {
            if (field == 4) pixels = data;
            if (field != 1) continue;
            var format = new ProtoReader(data);
            while (format.Next(out var inner, out var number, out var bytes))
            {
                if (inner == 3) width = (long)number;
                else if (inner == 4) height = (long)number;
                else if (inner == 2)
                {
                    var turn = new ProtoReader(bytes);
                    while (turn.Next(out var f, out var value, out _))
                        if (f == 1) rotation = (int)(value & 3);
                }
            }
        }
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || pixels.Length != width * height * 4) return null;
        var bgra = pixels.ToArray();
        for (var i = 0; i < bgra.Length; i += 4)
        {
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
            bgra[i + 3] = 255;
        }
        return new((int)width, (int)height, rotation, bgra);
    }

    /// <summary>
    /// <paramref name="x"/> and <paramref name="y"/> are fractions of the picture shown, which is
    /// turned with the device; the emulator wants pixels of the upright screen.
    /// </summary>
    public static (int X, int Y) Pixel(double x, double y, int rotation, int width, int height)
    {
        x = double.IsFinite(x) ? Math.Clamp(x, 0, 1) : 0;
        y = double.IsFinite(y) ? Math.Clamp(y, 0, 1) : 0;
        var (u, v) = (rotation & 3) switch
        {
            1 => (1 - y, x),
            2 => (1 - x, 1 - y),
            3 => (y, 1 - x),
            _ => (x, y),
        };
        return ((int)Math.Round(u * (width - 1), MidpointRounding.AwayFromZero), (int)Math.Round(v * (height - 1), MidpointRounding.AwayFromZero));
    }
}

/// <summary>The few protobuf wire rules the emulator's messages need.</summary>
public sealed class ProtoWriter
{
    private readonly MemoryStream _data = new();

    public byte[] ToArray() => _data.ToArray();

    private void Varint(ulong value)
    {
        for (; value >= 0x80; value >>= 7) _data.WriteByte((byte)(value | 0x80));
        _data.WriteByte((byte)value);
    }

    public void Int(int field, long value)
    {
        if (value == 0) return;
        Varint((ulong)field << 3);
        Varint(unchecked((ulong)value));
    }

    public void Bytes(int field, ReadOnlySpan<byte> value)
    {
        Varint((ulong)field << 3 | 2);
        Varint((ulong)value.Length);
        _data.Write(value);
    }

    public void String(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    public void Message(int field, Action<ProtoWriter> build)
    {
        var inner = new ProtoWriter();
        build(inner);
        Bytes(field, inner.ToArray());
    }

    /// <summary>A repeated float, packed.</summary>
    public void Floats(int field, ReadOnlySpan<float> values)
    {
        var raw = new byte[values.Length * 4];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4), values[i]);
        Bytes(field, raw);
    }
}

public struct ProtoReader(ReadOnlyMemory<byte> data)
{
    private int _index = 0;

    private bool Varint(out ulong value)
    {
        value = 0;
        var span = data.Span;
        for (var shift = 0; _index < span.Length && shift < 64; shift += 7)
        {
            var b = span[_index++];
            value |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) return true;
        }
        return false;
    }

    /// <summary>The next field; false at the end or on malformed data.</summary>
    public bool Next(out int field, out ulong number, out ReadOnlyMemory<byte> bytes)
    {
        field = 0;
        number = 0;
        bytes = default;
        if (_index >= data.Length || !Varint(out var key)) return false;
        field = (int)(key >> 3);
        ulong length;
        switch (key & 7)
        {
            case 0: return Varint(out number);
            case 1: length = 8; break;
            case 5: length = 4; break;
            case 2:
                if (!Varint(out length)) return false;
                break;
            default: return false;
        }
        if (length > (ulong)(data.Length - _index)) return false;
        bytes = data.Slice(_index, (int)length);
        _index += (int)length;
        return true;
    }
}
