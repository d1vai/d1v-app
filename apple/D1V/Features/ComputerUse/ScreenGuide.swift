#if os(macOS)
import AppKit

@MainActor
final class ScreenGuide {
    static let shared = ScreenGuide()
    private var sessions = Set<LocalSessionID>()
    private(set) var active: LocalSessionID?
    private var generation = 0
    private var panels: [NSPanel] = []
    private var monitors: [Any] = []
    private var hit = false
    private var target = CGRect.zero
    private var pictures: [LocalSessionID: (pid: pid_t, picture: VisualGuide.Picture)] = [:]

    // Only pictures returned to this session qualify. Card thumbnails and OCR
    // refreshes must never change the pixel space of a later guideRect.
    func remember(_ picture: VisualGuide.Picture?, for id: LocalSessionID, pid: pid_t) {
        pictures[id] = picture.map { (pid, $0) }
        guard let captured = picture?.captured else { return }
        Task { [weak self] in
            try? await Task.sleep(until: captured + .seconds(60), clock: .continuous)
            if self?.pictures[id]?.picture.captured == captured { self?.pictures[id] = nil }
        }
    }

    func reference(for id: LocalSessionID, pid: pid_t) -> VisualGuide.Picture? {
        guard let entry = pictures[id], entry.pid == pid,
              ContinuousClock.now < entry.picture.captured + .seconds(60) else { return nil }
        return entry.picture
    }

    func reset() {
        pictures.removeAll()
        sessions.removeAll()
        clear()
    }

    nonisolated static func requested(_ text: String) -> Bool {
        let lower = text.lowercased()
        return ["教我", "只引导", "带我操作", "圈出来", "圈出", "标出来", "指给我", "在哪点", "引导我", "guide me", "show me where", "walk me through"].contains(where: lower.contains)
    }

    func begin(_ id: LocalSessionID, _ text: String) {
        if active == id { clear() }
        if Self.requested(text) { sessions.insert(id) }
    }

    func blocked(_ id: LocalSessionID) -> Bool { sessions.contains(id) }

    func end(_ id: LocalSessionID) {
        pictures[id] = nil
        sessions.remove(id)
        if active == id { clear() }
    }

    func clear() {
        generation += 1
        monitors.forEach(NSEvent.removeMonitor)
        monitors.removeAll()
        panels.forEach { $0.orderOut(nil) }
        panels.removeAll()
        active = nil
        target = .zero
        hit = false
    }

    nonisolated static func place(_ size: CGSize, near box: CGRect, in screen: CGRect) -> CGRect {
        let x = box.midX - size.width / 2, y = box.midY - size.height / 2
        for point in [CGPoint(x: box.maxX + 14, y: y), CGPoint(x: box.minX - size.width - 14, y: y),
                      CGPoint(x: x, y: box.minY - size.height - 14), CGPoint(x: x, y: box.maxY + 14)] {
            let frame = CGRect(x: min(max(screen.minX, point.x), screen.maxX - size.width),
                               y: min(max(screen.minY, point.y), screen.maxY - size.height),
                               width: size.width, height: size.height)
            if !frame.intersects(box.insetBy(dx: -6, dy: -6)) { return frame.integral }
        }
        return .zero
    }

    private func panel(_ color: NSColor, radius: CGFloat) -> NSPanel {
        let p = NSPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        p.level = .statusBar
        p.isOpaque = false
        p.backgroundColor = .clear
        p.ignoresMouseEvents = true
        p.hidesOnDeactivate = false
        p.hasShadow = false
        p.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .ignoresCycle]
        let view = NSView()
        view.wantsLayer = true
        view.layer?.cornerRadius = radius
        view.layer?.backgroundColor = color.cgColor
        p.contentView = view
        panels.append(p)
        return p
    }

    private func event(_ e: NSEvent) {
        if e.type == .keyDown && e.keyCode == 53 { clear() }
        else if e.type == .leftMouseDown && target.contains(NSEvent.mouseLocation) {
            hit = true
            panels.forEach { $0.orderOut(nil) }
        }
    }

    private nonisolated static func exact(_ name: String, pid: pid_t) -> VoiceControlFinder.Match? {
        guard let match = VoiceControlFinder.find(name, pid: pid),
              VoiceControlFinder.normal(match.name) == VoiceControlFinder.normal(name),
              let frame = match.frame, !frame.isEmpty, let window = VoiceActionExecutor.focusedWindowFrame(pid: pid),
              window.contains(CGPoint(x: frame.midX, y: frame.midY)) else { return nil }
        return match
    }

    func show(_ id: LocalSessionID, appTarget: ComputerUseDriver.AppTarget, label: String, caption: String,
              expected: String?, rect: CGRect?, windowTitle: String? = nil) async -> LocalProviderResult {
        let pid = appTarget.pid
        func reply(_ message: String, success: Bool = false) -> LocalProviderResult {
            LocalProviderResult(ok: success, output: message)
        }
        guard active == nil else { return reply("Another guide is visible. Wait for the user.") }
        sessions.insert(id)
        active = id
        let token = generation
        defer { if token == generation { clear() } }
        guard let app = NSRunningApplication(processIdentifier: pid) else { return reply("Target closed.") }
        let mask: NSEvent.EventTypeMask = [.leftMouseDown, .keyDown]
        if let m = NSEvent.addGlobalMonitorForEvents(matching: mask, handler: { [weak self] e in
            DispatchQueue.main.async { if self?.generation == token { self?.event(e) } }
        }) { monitors.append(m) }
        if let m = NSEvent.addLocalMonitorForEvents(matching: .keyDown, handler: { [weak self] e in
            DispatchQueue.main.async { if self?.generation == token { self?.event(e) } }
            return e
        }) { monitors.append(m) }
        if !app.isActive, let screen = NSScreen.main?.visibleFrame {
            let prompt = panel(.black.withAlphaComponent(0.86), radius: 16)
            let name = app.localizedName ?? ""
            let field = NSTextField(labelWithString: String(localized: "Switch to \(name)") + "   ·   Esc")
            field.textColor = .white
            field.font = .systemFont(ofSize: 14, weight: .medium)
            field.sizeToFit()
            let width = field.frame.width + 32
            prompt.setFrame(CGRect(x: screen.midX - width/2, y: screen.maxY - 72, width: width, height: 40), display: true)
            field.setFrameOrigin(CGPoint(x: 16, y: (40 - field.frame.height)/2))
            prompt.contentView?.addSubview(field)
            prompt.orderFrontRegardless()
            let until = ContinuousClock.now + .seconds(20)
            while generation == token, !Task.isCancelled, !app.isActive, ContinuousClock.now < until {
                try? await Task.sleep(for: .milliseconds(150))
            }
            prompt.orderOut(nil)
        }
        guard generation == token, app.isActive, !Task.isCancelled else { return reply("Guide cancelled. Stop.") }
        if let windowTitle {
            let matches = await Task.detached {
                guard let focused = VoiceActionExecutor.focusedWindow(pid: pid) else { return false }
                return VoiceActionExecutor.string(focused, kAXTitleAttribute) == windowTitle
            }.value
            guard matches else { return reply("Window title does not match the focused window. Check focus before guiding.") }
        }
        let match = await Task.detached { rect == nil ? Self.exact(label, pid: pid) : nil }.value
        guard token == generation, !Task.isCancelled, app.isActive else { return reply("Cancelled. Stop.") }
        var visual: VisualGuide?
        if match == nil {
            guard ComputerUseDriver.hasScreenRecording else { return reply(ComputerUseDriver.screenRecordingMissing) }
            let picture = reference(for: id, pid: pid)
            if let rect, picture?.local(rect) == nil {
                return reply("Missing, stale or invalid guideRect. Take a fresh computer_screenshot of this window first.")
            }
            var anchor = VisualGuide(target: appTarget, label: label, expected: expected, rect: rect, reference: picture)
            let ready = await anchor.refresh(afterClick: false)
            guard token == generation, app.isActive, !Task.isCancelled else { return reply("Cancelled. Stop.") }
            guard ready, anchor.local != nil else {
                return reply("Not shown. No unique visual match or the window changed. Inspect a fresh screenshot before guiding.")
            }
            visual = anchor
        }
        if let expected {
            let present = await Task.detached { Self.exact(expected, pid: pid) != nil }.value
            if present || visual?.expectedVisible == true {
                return reply("Expected control already present. Inspect the window first.")
            }
        }
        guard token == generation, !Task.isCancelled, app.isActive else { return reply("Cancelled. Stop.") }
        let blue = NSColor.systemBlue
        let ring = panel(blue.withAlphaComponent(0.09), radius: 10)
        ring.contentView?.layer?.borderWidth = 2.5
        ring.contentView?.layer?.borderColor = blue.cgColor
        let tip = panel(NSColor(srgbRed: 0.07, green: 0.10, blue: 0.16, alpha: 0.95), radius: 13)
        let text = NSTextField(wrappingLabelWithString: String(caption.prefix(96)))
        text.font = .systemFont(ofSize: 15, weight: .medium)
        text.textColor = .white
        text.preferredMaxLayoutWidth = 256
        let size = text.fittingSize
        text.frame = CGRect(origin: CGPoint(x: 16,y: 11), size: size)
        tip.contentView?.addSubview(text)
        let bubble = CGSize(width: size.width + 32, height: size.height + 22)
        let deadline = ContinuousClock.now + .seconds(45)
        var nextCheck = ContinuousClock.now + .milliseconds(750)
        var last: CGRect?
        var shown = false
        while generation == token, !Task.isCancelled, app.isActive, ContinuousClock.now < deadline {
            if hit && expected == nil { return reply("User clicked the target. Take a fresh snapshot to verify the outcome before advancing.", success: true) }
            if var anchor = visual {
                let valid = await anchor.refresh(afterClick: hit)
                visual = anchor
                guard generation == token, app.isActive, !Task.isCancelled else { break }
                if hit && expected == nil { continue }
                guard valid else { break }
            }
            if let expected, shown, ContinuousClock.now >= nextCheck {
                let found = await Task.detached { Self.exact(expected, pid: pid) != nil }.value
                guard generation == token, app.isActive, !Task.isCancelled else { break }
                if found || visual?.expectedVisible == true {
                    return reply("Verified: the expected control appeared. Inspect the new state before the next guide.", success: true)
                }
                nextCheck = .now + .milliseconds(750)
            }
            let local = visual?.local, size = visual?.windowSize, pinned = visual?.focused
            let frame = await Task.detached { () -> CGRect? in
                guard let focused = VoiceActionExecutor.focusedWindow(pid: pid),
                      windowTitle.map({ VoiceActionExecutor.string(focused, kAXTitleAttribute) == $0 }) ?? true,
                      pinned.map({ CFEqual($0, focused) }) ?? true,
                      let window = VoiceActionExecutor.frame(of: focused) else { return nil }
                if let local, window.size == size { return local.offsetBy(dx: window.minX, dy: window.minY) }
                guard let match, let frame = VoiceActionExecutor.frame(of: match.element),
                      window.contains(CGPoint(x: frame.midX, y: frame.midY)) else { return nil }
                return frame
            }.value
            guard generation == token, app.isActive, !Task.isCancelled else { break }
            if hit && expected == nil { continue }
            if let frame, !frame.isEmpty, !hit {
                if frame != last {
                    let box = CGRect(x: frame.minX, y: (NSScreen.screens.first?.frame.maxY ?? 0) - frame.maxY, width: frame.width, height: frame.height)
                    guard let screen = NSScreen.screens.first(where: { $0.frame.contains(CGPoint(x: box.midX,y: box.midY)) }) else { break }
                    target = box
                    let outline = box.insetBy(dx: -5, dy: -5)
                    let pos = Self.place(bubble, near: outline, in: screen.visibleFrame.insetBy(dx: 8, dy: 8))
                    guard !pos.isEmpty else { break }
                    ring.setFrame(outline, display: true)
                    tip.setFrame(pos, display: true)
                    if !ring.isVisible { ring.orderFrontRegardless(); tip.orderFrontRegardless() }
                    shown = true
                    last = frame
                }
            } else {
                panels.forEach { $0.orderOut(nil) }
                target = .zero
                last = nil
                if !shown || expected == nil { break }
            }
            try? await Task.sleep(for: .milliseconds(150))
        }
        return reply("Guide ended without verification. Stop and wait for the user. Never act on their behalf.")
    }
}
#endif
