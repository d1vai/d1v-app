#if os(iOS)
import AVFoundation
import Speech
import SwiftUI

/// Only fills the current draft. Sending still goes through RemoteComposer.
@MainActor @Observable
final class RemoteVoiceDraft {
    private(set) var listening = false
    var failed = false
    private let engine = AVAudioEngine()
    private var request: SFSpeechAudioBufferRecognitionRequest?
    private var task: SFSpeechRecognitionTask?
    private var expiry: Task<Void, Never>?
    private var generation = 0
    private var sessionActive = false

    func toggle(_ draft: Binding<String>) {
        if listening { stop(); return }
        generation += 1
        let ticket = generation
        listening = true
        let prefix = draft.wrappedValue
        Task {
            let speech = await withCheckedContinuation { resume in
                SFSpeechRecognizer.requestAuthorization { resume.resume(returning: $0) }
            }
            guard generation == ticket else { return }
            let mic = await AVAudioApplication.requestRecordPermission()
            guard generation == ticket else { return }
            guard speech == .authorized, mic, let recognizer = SFSpeechRecognizer(locale: .current), recognizer.isAvailable else {
                failed = true
                stop()
                return
            }
            do {
                let session = AVAudioSession.sharedInstance()
                try session.setCategory(.record, mode: .measurement)
                try session.setActive(true)
                sessionActive = true
                let input = engine.inputNode
                let format = input.outputFormat(forBus: 0)
                guard format.sampleRate > 0, format.channelCount > 0 else { throw CancellationError() }
                let audio = SFSpeechAudioBufferRecognitionRequest()
                audio.requiresOnDeviceRecognition = recognizer.supportsOnDeviceRecognition
                audio.contextualStrings = ["浏览器", "发帖", "云电脑", "模拟器", "Chrome", "D1V"]
                request = audio
                Self.install(input, format, audio)
                try engine.start()
                task = recognizer.recognitionTask(with: audio) { [weak self] result, error in
                    let final = result?.isFinal == true || error != nil
                    let text = result?.bestTranscription.formattedString
                    Task { @MainActor in
                        guard let self, self.generation == ticket else { return }
                        if let text { draft.wrappedValue = prefix + (prefix.isEmpty ? "" : " ") + text }
                        if final { self.stop() }
                    }
                }
                expiry = Task {
                    try? await Task.sleep(for: .seconds(55))
                    if generation == ticket { stop() }
                }
            } catch { failed = true; stop() }
        }
    }

    nonisolated private static func install(_ input: AVAudioInputNode, _ format: AVAudioFormat, _ request: SFSpeechAudioBufferRecognitionRequest) {
        input.installTap(onBus: 0, bufferSize: 1024, format: format) { audio, _ in request.append(audio) }
    }

    func stop() {
        generation += 1
        listening = false
        expiry?.cancel()
        expiry = nil
        if let request {
            engine.stop()
            engine.inputNode.removeTap(onBus: 0)
            request.endAudio()
            self.request = nil
        }
        task?.cancel()
        task = nil
        if sessionActive {
            try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation)
            sessionActive = false
        }
    }
}
#endif
