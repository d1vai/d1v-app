#if os(iOS)
import SwiftUI

struct RemoteUsageView: View {
    let session: RemoteComputerSession
    @Environment(\.dismiss) private var dismiss
    @State private var providers: [AgentUsage]?
    @State private var failed = false

    var body: some View {
        NavigationStack {
            Group {
                if failed {
                    ContentUnavailableView {
                        Label("Could not load model usage", systemImage: "chart.donut")
                    } actions: {
                        Button("Retry") { Task { await load() } }
                    }
                } else if let providers {
                    if providers.isEmpty {
                        ContentUnavailableView("No model usage available", systemImage: "chart.donut")
                    } else {
                        List(providers) { provider in row(provider) }
                            .refreshable { await load() }
                    }
                } else {
                    ProgressView()
                }
            }
            .navigationTitle(Text("Model usage"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) { Button("Done") { dismiss() } }
            }
        }
        .task(id: session.isConnected) { await load() }
    }

    private func row(_ provider: AgentUsage) -> some View {
        HStack(alignment: .top, spacing: 12) {
            AgentGauge(agent: provider, size: 54)
            VStack(alignment: .leading, spacing: 5) {
                Text(verbatim: provider.name).font(.headline)
                if provider.windows.isEmpty {
                    (provider.week?.text ?? provider.detail).font(.caption).foregroundStyle(.secondary)
                }
                ForEach(provider.windows.indices, id: \.self) { index in
                    let window = provider.windows[index]
                    VStack(alignment: .leading, spacing: 2) {
                        HStack {
                            window.title
                            Spacer(minLength: 4)
                            Text(verbatim: window.percent).monospacedDigit()
                        }
                        window.creditsLeft?.foregroundStyle(.secondary)
                        window.resetText?.foregroundStyle(.secondary)
                    }
                    .font(.subheadline)
                    .accessibilityElement(children: .combine)
                }
                if provider.isStale {
                    Text("Could not update. These are the last numbers.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
        }
        .padding(.vertical, 5)
    }

    private func load() async {
        guard session.isConnected else { providers = nil; failed = true; return }
        failed = false
        do {
            let result = try await session.store.client.call("usage.list", LocalEmpty(), as: AgentUsageSnapshot.self, timeout: .seconds(20))
            guard !Task.isCancelled, session.isConnected else { return }
            providers = result.providers.filter(\.isInstalled)
        } catch {
            if !Task.isCancelled { failed = true }
        }
    }
}
#endif
