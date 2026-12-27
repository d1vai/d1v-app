using System.Runtime.InteropServices;
using System.Speech.Recognition;
using D1V.Core.Voice;
using Microsoft.Win32;

namespace D1V.Platform.Voice;

/// <summary>
/// Speech recognition with the Windows desktop recognizers (System.Speech, SAPI). They run in this
/// process on this PC: no audio leaves it and the "online speech recognition" privacy switch is not
/// involved. (WinRT's SpeechRecognizer is not used: its dictation is a web service.)
///
/// The microphone is opened when listening starts and released as soon as it ends; nothing is
/// recorded or written to disk. Each language listens with its own recognizer at the same time, and
/// for commands a grammar of the command phrases and app names listens beside free dictation.
/// </summary>
public sealed class WindowsSpeech : IVoiceSpeech, IDisposable
{
    private sealed class Engine(SpeechRecognitionEngine recognizer)
    {
        public SpeechRecognitionEngine Recognizer { get; } = recognizer;
        public Grammar? Commands;
        public int Hints;
        public bool Busy;
        /// <summary>No longer reused: disposed once it has let go of the microphone.</summary>
        public bool Abandoned;
    }

    private readonly Dictionary<string, Engine> _engines = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    private static IReadOnlyList<RecognizerInfo> Installed()
    {
        try { return SpeechRecognitionEngine.InstalledRecognizers(); }
        catch (Exception e) when (e is COMException or PlatformNotSupportedException or InvalidOperationException) { return []; }
    }

    private static RecognizerInfo? Recognizer(string language) =>
        Installed().FirstOrDefault(r => r.Culture.Name.Equals(language, StringComparison.OrdinalIgnoreCase));

    public VoiceAvailability Check(IReadOnlyList<string> languages)
    {
        var installed = Installed().Select(r => r.Culture.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usable = languages.Where(installed.Contains).ToList();
        var missing = languages.Where(l => !installed.Contains(l)).ToList();
        var problem = usable.Count == 0 ? VoiceProblem.NoRecognizer
            : MicrophoneDenied() ? VoiceProblem.MicrophoneDenied
            : waveInGetNumDevs() == 0 ? VoiceProblem.NoMicrophone
            : VoiceProblem.None;
        return new VoiceAvailability(usable, missing, problem);
    }

    /// <summary>Windows Settings › Privacy › Microphone: the switches for the device, the user and desktop apps.</summary>
    public static bool MicrophoneDenied()
    {
        const string store = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        static bool Denied(RegistryKey root, string path)
        {
            try
            {
                using var key = root.OpenSubKey(path);
                return key?.GetValue("Value") is string value && value.Equals("Deny", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
        }
        return Denied(Registry.LocalMachine, store) || Denied(Registry.CurrentUser, store) || Denied(Registry.CurrentUser, store + @"\NonPackaged");
    }

    /// <summary>Loads the recognizers ahead of the first press, without opening the microphone.</summary>
    public Task PrepareAsync(IReadOnlyList<string> languages) => Task.Run(() =>
    {
        foreach (var language in languages)
        {
            try { lock (_gate) Get(language); }
            catch (Exception e) when (e is COMException or InvalidOperationException or ArgumentException) { }
        }
    });

    private Engine? Get(string language)
    {
        if (_engines.TryGetValue(language, out var engine) && !engine.Busy) return engine;
        if (Recognizer(language) is not { } info) return null;
        var recognizer = new SpeechRecognitionEngine(info);
        recognizer.LoadGrammar(new DictationGrammar { Name = "dictation" });
        var made = new Engine(recognizer);
        // A recognizer still closing its last sentence is left to finish; it disposes itself then.
        if (engine is not null) engine.Abandoned = true;
        _engines[language] = made;
        return made;
    }

    private static void SetCommands(Engine engine, string language, IReadOnlyList<string> hints)
    {
        var chinese = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var phrases = hints.Where(h => h.Length > 0 && (chinese || h.All(char.IsAscii))).Where(h => !chinese || h.Any(c => c > 0x2E80)).ToArray();
        if (engine.Commands is not null && engine.Hints == phrases.Length) return;
        if (engine.Commands is not null) engine.Recognizer.UnloadGrammar(engine.Commands);
        engine.Commands = null;
        engine.Hints = phrases.Length;
        if (phrases.Length == 0) return;
        try
        {
            var builder = new GrammarBuilder(new Choices(phrases)) { Culture = engine.Recognizer.RecognizerInfo.Culture };
            var grammar = new Grammar(builder) { Name = "commands" };
            engine.Recognizer.LoadGrammar(grammar);
            engine.Commands = grammar;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or COMException or FormatException)
        {
            // An app name the recognizer cannot pronounce: dictation alone still hears commands.
        }
    }

    public IVoiceListening Listen(VoiceListenRequest request)
    {
        var listening = new Listening(SynchronizationContext.Current);
        try
        {
            lock (_gate)
            {
                foreach (var language in request.Languages)
                {
                    if (Get(language) is not { } engine) continue;
                    if (request.Dictation)
                    {
                        if (engine.Commands is not null) engine.Commands.Enabled = false;
                    }
                    else
                    {
                        SetCommands(engine, language, request.Hints);
                        if (engine.Commands is not null) engine.Commands.Enabled = true;
                    }
                    engine.Busy = true;
                    listening.Add(language, engine);
                }
            }
            if (listening.Count == 0) throw new VoiceSpeechException(VoiceProblem.NoRecognizer);
            listening.Start();
            return listening;
        }
        catch (Exception e) when (e is not VoiceSpeechException)
        {
            listening.Dispose();
            throw new VoiceSpeechException(MicrophoneDenied() || e is UnauthorizedAccessException ? VoiceProblem.MicrophoneDenied
                : waveInGetNumDevs() == 0 ? VoiceProblem.NoMicrophone : VoiceProblem.Failed, e.Message);
        }
        catch
        {
            listening.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var engine in _engines.Values)
            {
                engine.Abandoned = true;
                if (!engine.Busy) engine.Recognizer.Dispose();
            }
            _engines.Clear();
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    private sealed class Listening(SynchronizationContext? context) : IVoiceListening
    {
        private sealed class Stream(string language, Engine engine)
        {
            public string Language { get; } = language;
            public Engine Engine { get; } = engine;
            public string Kept = "";
            public string Partial = "";
            public double Confidence;
            public int Sentences;
            public bool Started;
            public readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Action? Detach;

            public VoiceHeard Heard => new(Language, VoiceTranscript.Join(Kept, Partial), Sentences == 0 ? 0 : Confidence / Sentences);
        }

        private readonly List<Stream> _streams = [];
        private readonly object _gate = new();
        private bool _disposed;

        public event Action<IReadOnlyList<VoiceHeard>>? Heard;
        public event Action<double>? Level;

        public int Count => _streams.Count;

        public IReadOnlyList<VoiceHeard> Current
        {
            get { lock (_gate) return _streams.Select(s => s.Heard).Where(h => h.Text.Length > 0).ToList(); }
        }

        public bool HasEnded => _streams.All(s => s.Completed.Task.IsCompleted);

        public void Add(string language, Engine engine) => _streams.Add(new Stream(language, engine));

        private void Post(Action action)
        {
            if (context is null) action();
            else context.Post(_ => { if (!_disposed) action(); }, null);
        }

        public void Start()
        {
            foreach (var stream in _streams)
            {
                var recognizer = stream.Engine.Recognizer;
                void Hypothesized(object? _, SpeechHypothesizedEventArgs e)
                {
                    lock (_gate) stream.Partial = e.Result.Text;
                    Post(() => Heard?.Invoke(Current));
                }
                void Recognized(object? _, SpeechRecognizedEventArgs e)
                {
                    lock (_gate)
                    {
                        stream.Kept = VoiceTranscript.Join(stream.Kept, e.Result.Text);
                        stream.Partial = "";
                        stream.Confidence += e.Result.Confidence;
                        stream.Sentences++;
                    }
                    Post(() => Heard?.Invoke(Current));
                }
                void Rejected(object? _, SpeechRecognitionRejectedEventArgs e)
                {
                    // Noise, or words it could not make out: not part of what was said.
                    lock (_gate) stream.Partial = "";
                }
                void Updated(object? _, AudioLevelUpdatedEventArgs e) => Post(() => Level?.Invoke(e.AudioLevel / 100.0));
                void Completed(object? _, RecognizeCompletedEventArgs e) => Release(stream);
                recognizer.SpeechHypothesized += Hypothesized;
                recognizer.SpeechRecognized += Recognized;
                recognizer.SpeechRecognitionRejected += Rejected;
                recognizer.RecognizeCompleted += Completed;
                if (stream == _streams[0]) recognizer.AudioLevelUpdated += Updated;
                stream.Detach = () =>
                {
                    recognizer.SpeechHypothesized -= Hypothesized;
                    recognizer.SpeechRecognized -= Recognized;
                    recognizer.SpeechRecognitionRejected -= Rejected;
                    recognizer.RecognizeCompleted -= Completed;
                    recognizer.AudioLevelUpdated -= Updated;
                };
                recognizer.SetInputToDefaultAudioDevice();
                recognizer.RecognizeAsync(RecognizeMode.Multiple);
                stream.Started = true;
            }
        }

        /// <summary>Lets go of the microphone and hands the recognizer back.</summary>
        private static void Release(Stream stream)
        {
            stream.Detach?.Invoke();
            stream.Detach = null;
            try { stream.Engine.Recognizer.SetInputToNull(); }
            catch (Exception e) when (e is InvalidOperationException or COMException) { }
            stream.Engine.Busy = false;
            stream.Completed.TrySetResult();
            // Not from inside the recognizer's own event.
            if (stream.Engine.Abandoned) _ = Task.Run(stream.Engine.Recognizer.Dispose);
        }

        public async Task<IReadOnlyList<VoiceHeard>> FinishAsync()
        {
            foreach (var stream in _streams.Where(s => s.Started && !s.Completed.Task.IsCompleted)) stream.Engine.Recognizer.RecognizeAsyncStop();
            var all = Task.WhenAll(_streams.Select(s => s.Completed.Task));
            if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(3))) != all)
                foreach (var stream in _streams.Where(s => !s.Completed.Task.IsCompleted)) stream.Engine.Recognizer.RecognizeAsyncCancel();
            return Current;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var stream in _streams)
            {
                if (stream.Completed.Task.IsCompleted) continue;
                // Never started (the microphone failed to open): released here; else when cancelled.
                if (!stream.Started) Release(stream);
                else stream.Engine.Recognizer.RecognizeAsyncCancel();
            }
        }
    }
}
