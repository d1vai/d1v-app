#if os(macOS)
import AppKit
import OSLog

/// Require both a stable hypothesis and acoustic quiet. Never dispatch a partial
/// while the speaker is still adding a qualifier ("打开…然后…").
struct VoiceEndpoint {
    var changed = ContinuousClock.now
    var phrase = ""
    var delay: Duration = .milliseconds(380)

    mutating func update(_ words: String, context: VoiceContext, confirming: Bool, now: ContinuousClock.Instant) {
        guard words != phrase else { return }
        phrase = words
        changed = now
        if ["然后", "接着", "但是", "帮我", "打开", "点击", " and", " then"].contains(where: words.hasSuffix) {
            delay = .milliseconds(720)
        } else if confirming && VoiceCommandRouter.answer(words) != nil {
            delay = .milliseconds(180)
        } else if case .local(let steps) = VoiceCommandRouter.route(words, context: context) {
            switch steps.first {
            case .stopAgent: delay = .milliseconds(85)
            case .type, .openURL, .click: delay = .milliseconds(350)
            default: delay = .milliseconds(210)
            }
        } else { delay = .milliseconds(400) }
    }

    func ready(at now: ContinuousClock.Instant, lastSound: ContinuousClock.Instant?) -> Bool {
        guard !phrase.isEmpty, now - changed >= delay else { return false }
        // A loud fan must not keep a stable sentence open indefinitely.
        guard let lastSound else { return true }
        return now - lastSound >= min(delay, .milliseconds(165)) || now - changed >= .seconds(1.5)
    }
}

/// A short-lived sample of the front window. Never retain field values, selected
/// text or screenshots. Only disclose metadata to a session with an app grant.
@MainActor
final class VoiceScene {
    struct Sample {
        let pid: pid_t
        let point: CGPoint
        let window: CGRect
        let hovered: AXUIElement?
        let role: String?
        let selection: Int
        let focusedRole: String?
        let time = ContinuousClock.now

        var hint: String {
            var parts = ["window size \(Int(window.width))×\(Int(window.height)) pt"]
            if window.contains(point) {
                parts.append("pointer (\(Int(point.x - window.minX)),\(Int(point.y - window.minY))) pt from window top left")
                if let role { parts.append("under pointer: \(role)") }
            }
            if let focusedRole { parts.append("focus: \(focusedRole)") }
            if selection > 0 { parts.append("selection length: \(selection)") }
            return parts.joined(separator: ", ")
        }
    }

    private var sample: Sample?
    private var read: Task<Void, Never>?
    private var visual: Task<Void, Never>?
    private var signature: (pid_t, Int, ContinuousClock.Instant)?
    private var previous: (pid_t, String, ContinuousClock.Instant)?
    private let log = Logger(subsystem: "ai.d1v.d1vaiapp", category: "voice")
    private var ring: NSPanel?
    private var fade: Task<Void, Never>?

    func clear() {
        read?.cancel()
        read = nil
        visual?.cancel()
        visual = nil
        signature = nil
        sample = nil
        previous = nil
        fade?.cancel()
        ring?.orderOut(nil)
    }

    func current(pid: pid_t) -> Sample? {
        guard let sample, sample.pid == pid, ContinuousClock.now - sample.time < .seconds(1),
              let point = CGEvent(source: nil)?.location, abs(point.x - sample.point.x) < 4,
              abs(point.y - sample.point.y) < 4 else { return nil }
        return sample
    }

    func prepare(visualCheck: Bool) {
        guard AXIsProcessTrusted(), let app = NSWorkspace.shared.frontmostApplication,
              ComputerAppPolicy.of(bundleId: app.bundleIdentifier) == .allowed,
              let point = CGEvent(source: nil)?.location else { return }
        let pid = app.processIdentifier
        if read == nil, current(pid: pid) == nil {
            read = Task {
                let fresh = await Task.detached(priority: .userInitiated) { Self.inspect(pid, point) }.value
                guard !Task.isCancelled else { return }
                sample = fresh
                read = nil
            }
        }
        if let signature, ContinuousClock.now - signature.2 > .seconds(2) { self.signature = nil }
        guard visualCheck, visual == nil, signature == nil || signature?.0 != pid,
              SystemIntegrationSettings.bool(SystemIntegrationSettings.computerUse),
              ComputerUseDriver.hasScreenRecording else { return }
        let target = ComputerUseDriver.AppTarget(pid: pid, name: app.localizedName ?? "", bundleId: app.bundleIdentifier)
        visual = Task {
            defer { if !Task.isCancelled { visual = nil } }
            if let read { await read.value }
            guard !Task.isCancelled, current(pid: pid) != nil, app.isActive,
                  let digest = await Self.digest(target), !Task.isCancelled else { return }
            signature = (pid, digest, .now)
        }
    }

    // MacControl uses ScreenCaptureKit. Two small, on-demand frames only for
    // clicks, never a background video stream. A change is evidence, not proof.
    private static func digest(_ target: ComputerUseDriver.AppTarget) async -> Int? {
        let shot = try? await ComputerUseProvider.driver.capture(target, window: nil, quality: 0.5, maxSide: 240)
        return shot?.jpeg.hashValue
    }

    func clicked(pid: pid_t, name: String) {
        previous = (pid, String(name.prefix(48)), .now)
        read?.cancel()
        read = nil
        sample = nil
        visual?.cancel()
        visual = nil
        defer { signature = nil }
        guard let before = signature, before.0 == pid, ContinuousClock.now - before.2 < .seconds(2),
              let app = NSRunningApplication(processIdentifier: pid) else { return }
        let target = ComputerUseDriver.AppTarget(pid: pid, name: app.localizedName ?? "", bundleId: app.bundleIdentifier)
        visual = Task {
            defer { if !Task.isCancelled { visual = nil } }
            try? await Task.sleep(for: .milliseconds(170))
            guard !Task.isCancelled, app.isActive, SystemIntegrationSettings.bool(SystemIntegrationSettings.computerUse),
                  let point = CGEvent(source: nil)?.location else { return }
            let check = await Task.detached { Self.inspect(pid, point) }.value
            guard check != nil, !Task.isCancelled, app.isActive, let after = await Self.digest(target), !Task.isCancelled else { return }
            log.info("voice: window changed after click: \(before.1 != after)")
            if before.1 == after { previous = nil }
        }
    }

    func context(for session: LocalSessionID) async -> String {
        guard SystemIntegrationSettings.bool(SystemIntegrationSettings.computerUse),
              let app = NSWorkspace.shared.frontmostApplication,
              ComputerAppPolicy.of(bundleId: app.bundleIdentifier) == .allowed else { return "" }
        let pid = app.processIdentifier
        let target = ComputerUseDriver.AppTarget(pid: pid, name: app.localizedName ?? "", bundleId: app.bundleIdentifier)
        guard await ComputerUseProvider.grants.allows(session, target), app.isActive else { return "" }
        var info = current(pid: pid)?.hint ?? ""
        if let previous, previous.0 == pid, ContinuousClock.now - previous.2 < .seconds(20) {
            info += " Last local click: " + previous.1
        }
        return info.isEmpty ? "" : "\n" + ComputerUseRules.wrap(app: target.name, text: info)
    }

    nonisolated static func inspect(_ pid: pid_t, _ point: CGPoint) -> Sample? {
        let app = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(app, 0.1)
        var value: CFTypeRef?
        var selection = 0
        var focusedRole: String?
        if AXUIElementCopyAttributeValue(app, kAXFocusedUIElementAttribute as CFString, &value) == .success,
           let focus = value, CFGetTypeID(focus) == AXUIElementGetTypeID() {
            let element = focus as! AXUIElement
            guard VoiceActionExecutor.string(element, kAXSubroleAttribute) != "AXSecureTextField" else { return nil }
            focusedRole = VoiceActionExecutor.string(element, kAXRoleAttribute)
            var range = CFRange()
            if AXUIElementCopyAttributeValue(element, kAXSelectedTextRangeAttribute as CFString, &value) == .success,
               let v = value, CFGetTypeID(v) == AXValueGetTypeID(), AXValueGetValue(v as! AXValue, .cfRange, &range) {
                selection = range.length
            }
        }
        guard let window = VoiceActionExecutor.focusedWindowFrame(pid: pid) else { return nil }
        var hovered: AXUIElement?
        AXUIElementCopyElementAtPosition(app, Float(point.x), Float(point.y), &hovered)
        let role = hovered.flatMap { VoiceActionExecutor.string($0, kAXRoleAttribute) }
        return Sample(pid: pid, point: point, window: window, hovered: hovered, role: role, selection: selection, focusedRole: focusedRole)
    }

    func indicate(_ frame: CGRect) {
        guard let top = NSScreen.screens.first?.frame.maxY, !frame.isEmpty else { return }
        let panel = ring ?? NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        ring = panel
        panel.hidesOnDeactivate = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.ignoresMouseEvents = true
        panel.hasShadow = false
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        panel.setFrame(CGRect(x: frame.midX - 17, y: top - frame.midY - 17, width: 34, height: 34), display: true)
        panel.contentView?.wantsLayer = true
        panel.contentView?.layer?.cornerRadius = 17
        panel.contentView?.layer?.borderWidth = 3
        panel.contentView?.layer?.borderColor = NSColor.controlAccentColor.cgColor
        panel.contentView?.layer?.backgroundColor = NSColor.controlAccentColor.withAlphaComponent(0.15).cgColor
        panel.orderFrontRegardless()
        fade?.cancel()
        fade = Task {
            try? await Task.sleep(for: .milliseconds(420))
            if !Task.isCancelled { panel.orderOut(nil) }
        }
    }
}
#endif
