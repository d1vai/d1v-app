#if os(iOS)
import SwiftUI

/// Under the title while the computer is not connected.
struct RemoteConnectionBar: View {
    let session: RemoteComputerSession
    @Environment(AppEnvironment.self) private var environment
    @Environment(\.dynamicTypeSize) private var typeSize

    @State private var showProgress = false

    var body: some View {
        let working = RemoteConnectionBarModel(session.state)?.isWorking == true
        bar
            .frame(height: working && !showProgress ? 0 : nil)
            .clipped()
            .accessibilityHidden(working && !showProgress)
            .allowsHitTesting(!working || showProgress)
            .task(id: working) {
                showProgress = false
                guard working else { return }
                do { try await Task.sleep(for: .milliseconds(1500)) } catch { return }
                showProgress = true
            }
    }

    @ViewBuilder private var bar: some View {
        if let model = RemoteConnectionBarModel(session.state) {
            let layout = typeSize.isAccessibilitySize
                ? AnyLayout(VStackLayout(alignment: .leading, spacing: DS.Spacing.s))
                : AnyLayout(HStackLayout(spacing: DS.Spacing.s))
            layout {
                HStack(spacing: DS.Spacing.s) {
                    if model.isWorking {
                        ProgressView().controlSize(.small)
                    } else {
                        Image(systemName: "exclamationmark.triangle.fill")
                            .foregroundStyle(.orange)
                            .accessibilityHidden(true)
                    }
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
#endif
