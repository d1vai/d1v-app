using System.Runtime.InteropServices;

namespace D1V.Core.Voice;

/// <summary>
/// The two text transforms the router needs from ICU: the sound of Chinese characters (pinyin
/// without tones) and Traditional to Simplified. Windows ships ICU as icu.dll; on macOS (the
/// tests) it is libicucore. Without it the text is returned as it is, so only the forgiveness
/// for homophones and Traditional characters is lost.
/// </summary>
public static unsafe class VoiceText
{
    private static readonly object Gate = new();
    private static delegate* unmanaged<char*, int, int, char*, int, void*, int*, nint> _open;
    private static delegate* unmanaged<nint, char*, int*, int, int, int*, int*, void> _transform;
    private static readonly Dictionary<string, nint> Transforms = [];
    private static bool _loaded;

    /// <summary>Whether ICU was found.</summary>
    public static bool IsAvailable { get { lock (Gate) { Load(); return _open != null; } } }

    /// <summary>Pinyin without tones for Chinese, the same letters (lowercased, no punctuation) for Latin.</summary>
    public static string Sound(string name) => name.All(char.IsAscii) ? name : Normal(Apply("Han-Latin; Latin-ASCII", name));

    public static string ToSimplified(string text) => Apply("Hant-Hans", text);

    /// <summary>Lowercased, no spaces or punctuation.</summary>
    public static string Normal(string name) => new(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        foreach (var library in new[] { "icu.dll", "/usr/lib/libicucore.dylib" })
        {
            if (!NativeLibrary.TryLoad(library, out var handle)) continue;
            if (NativeLibrary.TryGetExport(handle, "utrans_openU", out var open) && NativeLibrary.TryGetExport(handle, "utrans_transUChars", out var transform))
            {
                _open = (delegate* unmanaged<char*, int, int, char*, int, void*, int*, nint>)open;
                _transform = (delegate* unmanaged<nint, char*, int*, int, int, int*, int*, void>)transform;
                return;
            }
        }
    }

    private static string Apply(string id, string text)
    {
        if (text.Length == 0) return text;
        // An ICU transliterator is not safe to share between threads.
        lock (Gate)
        {
            Load();
            if (_open == null) return text;
            if (!Transforms.TryGetValue(id, out var transform))
            {
                var status = 0;
                fixed (char* chars = id) transform = _open(chars, id.Length, 0, null, 0, null, &status);
                if (status > 0) transform = 0;
                Transforms[id] = transform;
            }
            if (transform == 0) return text;
            var buffer = new char[text.Length * 8 + 16];
            text.CopyTo(0, buffer, 0, text.Length);
            int length = text.Length, limit = text.Length, error = 0;
            fixed (char* chars = buffer) _transform(transform, chars, &length, buffer.Length, 0, &limit, &error);
            return error > 0 ? text : new string(buffer, 0, length);
        }
    }
}
