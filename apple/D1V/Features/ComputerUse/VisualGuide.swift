#if os(macOS)
import AppKit
import Vision

/// Window-scoped visual anchors for controls absent from Accessibility. No desktop
/// capture, generated events, or network calls. MacControl supplies window images.
struct VisualGuide {
    struct Picture: Sendable {
        let jpeg: Data
        let geometry: ComputerImageGeometry
        let window: CGWindowID
        let captured = ContinuousClock.now

        init?(_ data: Data, _ geometry: ComputerImageGeometry, _ window: CGWindowID?) {
            guard let window else { return nil }
            self.jpeg = data
            self.geometry = geometry
            self.window = window
        }

        func local(_ pixels: CGRect) -> CGRect? {
            guard geometry.scale > 0, !pixels.isEmpty,
                  CGRect(origin: .zero, size: geometry.imageSize).contains(pixels) else { return nil }
            let factor = 1 / geometry.scale
            return pixels.applying(CGAffineTransform(scaleX: factor, y: factor))
        }
    }

    static func rect(_ argument: JSONValue) -> CGRect? {
        guard case .array(let values) = argument, values.count == 4 else { return nil }
        let n = values.compactMap { value -> Double? in
            guard case .number(let number) = value else { return nil }
            return number
        }
        guard n.count == 4, n.allSatisfy({ $0.isFinite && $0 >= 0 && $0 <= Double(ComputerUseRules.maxImageSide) }),
              n[2] >= 4, n[3] >= 4 else { return nil }
        return CGRect(x: n[0], y: n[1], width: n[2], height: n[3])
    }

    static func pixels(_ vision: CGRect, in size: CGSize) -> CGRect {
        CGRect(x: vision.minX * size.width, y: (1 - vision.maxY) * size.height,
               width: vision.width * size.width, height: vision.height * size.height)
    }

    struct Observation {
        let name: String
        let pixels: CGRect
    }

    static func match(_ label: String, in list: [Observation]) -> CGRect? {
        let key = VoiceControlFinder.normal(label)
        guard !key.isEmpty else { return nil }
        let matches = list.filter { VoiceControlFinder.normal($0.name) == key }
        return matches.count == 1 ? matches[0].pixels : nil
    }

    /// Run only on changed frames, off the UI thread. Discard all text except for
    /// the two requested labels before returning to the caller.
    static func recognize(_ picture: Picture, label: String, expected: String?) -> (CGRect?, Bool)? {
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        request.usesLanguageCorrection = false
        request.recognitionLanguages = ["zh-Hans", "en-US"]
        do { try VNImageRequestHandler(data: picture.jpeg, options: [:]).perform([request]) }
        catch { return nil }
        let list = (request.results ?? []).compactMap { item -> Observation? in
            guard let best = item.topCandidates(1).first, best.confidence >= 0.45 else { return nil }
            return Observation(name: best.string, pixels: pixels(item.boundingBox, in: picture.geometry.imageSize))
        }
        let seen = expected.map { name in
            let key = VoiceControlFinder.normal(name)
            return !key.isEmpty && list.contains { VoiceControlFinder.normal($0.name) == key }
        } ?? false
        return (match(label, in: list), seen)
    }

    /// Compare only the selected region, so blinking cursors elsewhere don't
    /// invalidate icon anchors. If the region changes, ask for fresh coordinates.
    static func patch(_ jpeg: Data, rect: CGRect) -> [UInt8]? {
        guard let source = CGImageSourceCreateWithData(jpeg as CFData, nil),
              let image = CGImageSourceCreateImageAtIndex(source, 0, nil)?.cropping(to: rect.integral) else { return nil }
        let side = 24
        var data = [UInt8](repeating: 0, count: side * side * 4)
        let ok = data.withUnsafeMutableBytes { buffer -> Bool in
            guard let context = CGContext(data: buffer.baseAddress, width: side, height: side, bitsPerComponent: 8,
                                          bytesPerRow: side * 4, space: CGColorSpaceCreateDeviceRGB(),
                                          bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return false }
            context.interpolationQuality = .medium
            context.draw(image, in: CGRect(x: 0, y: 0, width: side, height: side))
            return true
        }
        return ok ? data : nil
    }

    static func same(_ a: [UInt8], _ b: [UInt8]) -> Bool {
        guard !a.isEmpty, a.count == b.count else { return false }
        var changed = 0
        for i in a.indices where abs(Int(a[i]) - Int(b[i])) > 20 {
            changed += 1
            if changed > a.count / 30 { return false }
        }
        return true
    }

    let target: ComputerUseDriver.AppTarget
    let label: String
    let expected: String?
    let rect: CGRect?
    let reference: Picture?
    private(set) var local: CGRect?
    private(set) var expectedVisible = false
    private var window: CGWindowID?
    private var previousJPEG: Data?
    private var next = ContinuousClock.now
    private(set) var windowSize = CGSize.zero
    private(set) var focused: AXUIElement?

    init(target: ComputerUseDriver.AppTarget, label: String, expected: String?, rect: CGRect?, reference: Picture?) {
        self.target = target
        self.label = label
        self.expected = expected
        self.rect = rect
        self.reference = reference
    }

    @MainActor
    mutating func refresh(afterClick: Bool) async -> Bool {
        guard ContinuousClock.now >= next else { return true }
        guard ComputerUseDriver.hasScreenRecording, !Task.isCancelled,
              let shot = try? await ComputerUseProvider.driver.capture(target, window: nil),
              let picture = Picture(shot.jpeg, shot.geometry, shot.info.windowID),
              window == nil || window == picture.window, !Task.isCancelled else { return false }
        let pid = target.pid
        guard let current = await Task.detached(operation: { VoiceActionExecutor.focusedWindow(pid: pid) }).value,
              focused.map({ CFEqual($0, current) }) ?? true,
              await Task.detached(operation: { VoiceActionExecutor.frame(of: current) }).value == picture.geometry.windowFrame else { return false }
        focused = current
        window = picture.window
        next = .now + .milliseconds(750)
        if windowSize == picture.geometry.windowFrame.size, previousJPEG == picture.jpeg { return true }
        windowSize = picture.geometry.windowFrame.size
        previousJPEG = picture.jpeg
        let label = label, expected = expected, rect = rect, reference = reference
        let result = await Task.detached(priority: .userInitiated) { () -> (CGRect?, Bool)? in
            if let rect, !afterClick {
                guard let reference, reference.window == picture.window,
                      reference.geometry.windowFrame.size == picture.geometry.windowFrame.size,
                      reference.geometry.scale == picture.geometry.scale,
                      reference.local(rect) != nil,
                      let a = Self.patch(reference.jpeg, rect: rect),
                      let b = Self.patch(picture.jpeg, rect: rect), Self.same(a, b) else { return nil }
            }
            if let rect, expected == nil { return (rect, false) }
            return Self.recognize(picture, label: label, expected: expected)
        }.value
        guard let result else { return false }
        expectedVisible = result.1
        local = (rect ?? result.0).flatMap(picture.local)
        return true
    }
}
#endif
