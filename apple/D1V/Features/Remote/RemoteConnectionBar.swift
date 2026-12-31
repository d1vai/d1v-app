#if os(iOS)
import SwiftUI

/// Under the title while the computer is not connected.
struct RemoteConnectionBar: View {
    let session: RemoteComputerSession
    @Environment(AppEnvironment.self) private var environment
    @Environment(\.dynamicTypeSize) private var typeSize

    var body: some View {
        if let model = RemoteConnectionBarModel(session.state), !model.isWorking {
            let layout = typeSize.isAccessibilitySize
                ? AnyLayout(VStackLayout(alignment: .leading, spacing: DS.Spacing.s))
                : AnyLayout(HStackLayout(spacing: DS.Spacing.s))
            layout {
                HStack(spacing: DS.Spacing.s) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundStyle(.orange)
                        .accessibilityHidden(true)
                    Text(verbatim: model.message)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                if model.canRetry {
                    Button("Retry") { session.retry() }
                        .fontWeight(.semibold)
                        .buttonStyle(.borderless)
                }
            }
            .font(.subheadline)
            .padding(.horizontal, DS.Spacing.l)
            .padding(.vertical, DS.Spacing.m)
            .background(.bar)
            .overlay(alignment: .bottom) { Divider() }
            .accessibilityElement(children: .contain)
            // Coming back from the plans reads the list again, which ends the pause.
            .task {
                if session.state == .paused { await environment.remoteComputers.refresh() }
            }
        }
    }
}

enum RemoteToolbarStatus {
    case connecting(String)
    case reconnecting(String)
    case loading

    var label: String {
        switch self {
        case let .connecting(message), let .reconnecting(message): return message
        case .loading: return String(localized: "Loading…")
        }
    }

    var tint: Color {
        if case .reconnecting = self { return .orange }
        return .accentColor
    }

    func strength(at index: Int, time: Double) -> Double {
        let distance = Double(abs(index - 2))
        let delay: Double
        switch self {
        case .connecting: delay = (2 - distance) * 0.17
        case .reconnecting: delay = distance * 0.17
        case .loading: delay = Double(index) * 0.14
        }
        let wave = 0.5 + 0.5 * cos(2 * Double.pi * (time - delay))
        return wave * wave
    }

    var amplitude: Double {
        if case .loading = self { return 5 }
        return 2.6
    }
}

struct RemoteToolbarLoading: View {
    let status: RemoteToolbarStatus
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        HStack(spacing: 6) {
            Image("BrandLogo").resizable().scaledToFit().frame(width: 19, height: 19).accessibilityHidden(true)
            TimelineView(.animation(minimumInterval: 1.0 / 30, paused: reduceMotion)) { context in
                let time = context.date.timeIntervalSinceReferenceDate.truncatingRemainder(dividingBy: 1.6) / 1.6
                Canvas { graphics, size in
                    for index in 0..<5 {
                        let strength = status.strength(at: index, time: reduceMotion ? 0.25 : time)
                        let half = 1.2 + strength * status.amplitude
                        let x = size.width * (Double(index) + 0.5) / 5
                        var path = Path()
                        path.move(to: CGPoint(x: x, y: size.height / 2 - half))
                        path.addLine(to: CGPoint(x: x, y: size.height / 2 + half))
                        graphics.stroke(path, with: .color(status.tint.opacity(0.32 + 0.68 * strength)),
                                        style: StrokeStyle(lineWidth: 2.4, lineCap: .round))
                    }
                }
            }.frame(width: 22, height: 18).accessibilityHidden(true)
            Text(verbatim: status.label).font(.caption.weight(.semibold)).lineLimit(1)
        }
        .padding(.horizontal, 9).padding(.vertical, 6)
        .frame(maxWidth: 156)
        .foregroundStyle(Color.primary)
        .background(status.tint.opacity(0.10), in: Capsule())
    }
}

extension RemoteComputerSession {
    var toolbarStatus: RemoteToolbarStatus? {
        guard let model = RemoteConnectionBarModel(state), model.isWorking else { return nil }
        if case .reconnecting = state { return .reconnecting(String(localized: "Reconnecting…")) }
        return .connecting(model.message)
    }
}
#endif
