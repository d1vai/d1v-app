#if os(macOS)
import AppKit
import SwiftUI

/// A file URL for the exact D1V app the user is running, accepted by System Settings.
struct SystemAccessAppDrag: View {
    var body: some View {
        HStack(spacing: 9) {
            Image(nsImage: NSWorkspace.shared.icon(forFile: Bundle.main.bundlePath))
                .resizable()
                .frame(width: 30, height: 30)
            Text(verbatim: "D1V").font(.callout.weight(.medium))
            Spacer()
            Image(systemName: "line.3.horizontal").foregroundStyle(.secondary)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 5)
        .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
        .contentShape(Rectangle())
        .onDrag { NSItemProvider(object: Bundle.main.bundleURL as NSURL) }
        .help("Drag D1V into the list")
        .accessibilityLabel("Drag D1V into the list")
    }
}

/// Stays visible while System Settings is active so the app can be dragged across windows.
@MainActor
final class ComputerUsePermissionGuide: NSObject, NSWindowDelegate {
    static let shared = ComputerUsePermissionGuide()
    private var panel: NSPanel?

    func show(_ permission: ComputerUsePermission) {
        let screen = NSApp.keyWindow?.screen ?? NSScreen.main
        panel?.close()
        let controller = NSHostingController(rootView: ComputerUsePermissionSteps(permission: permission) {
            [weak self] in self?.panel?.close()
        })
        controller.sizingOptions = [.preferredContentSize]
        let window = NSPanel(contentViewController: controller)
        window.styleMask = [.titled, .closable, .utilityWindow]
        window.title = String(localized: "Computer Use")
        window.level = .floating
        window.hidesOnDeactivate = false
        window.isReleasedWhenClosed = false
        window.delegate = self
        if let frame = screen?.visibleFrame {
            window.setFrameTopLeftPoint(NSPoint(x: frame.maxX - window.frame.width - 20, y: frame.maxY - 36))
        } else {
            window.center()
        }
        panel = window
        window.makeKeyAndOrderFront(nil)
        permission.request()
    }

    func windowWillClose(_ notification: Notification) {
        if let closing = notification.object as? NSWindow, closing === panel { panel = nil }
    }
}

private struct ComputerUsePermissionSteps: View {
    let permission: ComputerUsePermission
    let close: () -> Void
    @State private var granted = false

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Label {
                Text(permission == .accessibility ? "Accessibility" : "Screen Recording")
            } icon: {
                Image(systemName: granted ? "checkmark.circle.fill" : permission == .accessibility ? "accessibility" : "record.circle")
                    .foregroundStyle(granted ? Color.green : Color.accentColor)
            }
            .font(.headline)
            if granted {
                Text("Allowed").foregroundStyle(.secondary)
                Button("Done", action: close).keyboardShortcut(.defaultAction)
            } else {
                Text("If D1V is missing, drag it into the list in System Settings or add it with the + button. Then turn on its switch.")
                    .font(.callout)
                    .fixedSize(horizontal: false, vertical: true)
                SystemAccessAppDrag()
                HStack {
                    Spacer()
                    Button("Open Settings Again") { permission.request() }
                }
            }
        }
        .padding(18)
        .frame(width: 330)
        .task {
            while !Task.isCancelled {
                granted = permission.isGranted
                if granted { return }
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }
}
#endif
