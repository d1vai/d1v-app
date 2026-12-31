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
struct RemoteToolbarLoading: View {
    let message: String
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        HStack(spacing: 6) {
            TimelineView(.animation(minimumInterval: 1.0 / 30, paused: reduceMotion)) { context in
                let phase = context.date.timeIntervalSinceReferenceDate.truncatingRemainder(dividingBy: 1.25) / 1.25
                ZStack {
                    Circle().stroke(Color.accentColor.opacity(0.16), lineWidth: 1.5)
                    Circle()
                        .trim(from: 0, to: 0.28)
                        .stroke(Color.accentColor, style: StrokeStyle(lineWidth: 1.5, lineCap: .round))
                        .rotationEffect(.degrees(reduceMotion ? -90 : phase * 360 - 90))
                    Image("BrandLogo").resizable().scaledToFit().frame(width: 14, height: 14)
                }
            }.frame(width: 25, height: 25).accessibilityHidden(true)
            Text(verbatim: message).font(.caption.weight(.semibold)).lineLimit(1)
        }
        .padding(.horizontal, 8).padding(.vertical, 3)
        .foregroundStyle(Color.accentColor)
        .background(Color.accentColor.opacity(0.10), in: Capsule())
    }
}

extension RemoteComputerSession {
    var toolbarConnectionMessage: String? {
        guard let model = RemoteConnectionBarModel(state), model.isWorking else { return nil }
        return model.message
    }
}
#endif
