#if os(iOS)
import SwiftUI

struct ModelChannelChip: View {
    let channel: String?
    let title: String
    let selected: Bool
    let select: () -> Void

    var body: some View {
        Button(action: select) {
            HStack(spacing: 6) {
                channelIcon.frame(width: 16, height: 16).accessibilityHidden(true)
                Text(verbatim: title).lineLimit(1)
                if selected && channel != nil {
                    Image(systemName: "checkmark").font(.caption.bold()).accessibilityHidden(true)
                }
            }
            .font(.subheadline.weight(selected ? .semibold : .medium))
            .padding(.horizontal, 12).padding(.vertical, 8)
            .foregroundStyle(selected ? Color.accentColor : Color.secondary)
            .background(selected ? Color.accentColor.opacity(0.16) : Color.secondary.opacity(0.09), in: Capsule())
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }

    @ViewBuilder private var channelIcon: some View {
        if let channel, channel.isEmpty {
            Image("BrandLogo").resizable().scaledToFit()
        } else if let channel, channel.hasPrefix("agent:") {
            AgentIcon(id: String(channel.dropFirst("agent:".count)), fallback: "terminal")
        } else {
            Image(systemName: channel == nil ? "square.grid.2x2" : "point.3.connected.trianglepath.dotted")
        }
    }
}

/// The models of the computer, by provider, with search and reasoning effort.
struct RemoteModelSheet: View {
    let session: RemoteComputerSession
    let catalog: LocalModelsListResult?
    let choice: LocalModelChoice?
    var loading = false
    var retry: (() -> Void)? = nil
    @State private var channel: String?
    @State private var recent: [LocalModelChoice] = []
    /// Why nothing can be chosen.
    let disabledReason: String?
    let pick: (LocalModelChoice) -> Void
    @State private var query = ""
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            Group {
                if let catalog {
                    VStack(spacing: 0) {
                        if catalog.providers.count > 1 {
                            ScrollView(.horizontal) {
                                HStack(spacing: DS.Spacing.s) {
                                    chip(nil, String(localized: "All channels"))
                                    ForEach(catalog.providers, id: \.key) { provider in
                                        chip(provider.key, RemoteModels.providerName(provider))
                                    }
                                }.padding(.horizontal).padding(.vertical, 6)
                            }.scrollIndicators(.hidden)
                        }
                        list(catalog)
                    }
                    .onChange(of: catalog, initial: true) { _, next in
                        recent = session.recentModels(in: next)
                        if !next.providers.contains(where: { $0.key == channel }) { channel = nil }
                    }
                } else if loading {
                    ProgressView("Loading…").frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    ContentUnavailableView {
                        Label("Couldn't Load", systemImage: "wifi.exclamationmark")
                    } actions: {
                        if let retry { Button("Retry", action: retry).disabled(!session.isConnected) }
                    }
                }
            }
            .navigationTitle("Model")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
        }
        .presentationDetents([.large])
    }

    private func chip(_ key: String?, _ title: String) -> some View {
        ModelChannelChip(channel: key, title: title, selected: channel == key) { channel = key }
    }

    private func list(_ catalog: LocalModelsListResult) -> some View {
        let providers = RemoteModels.filtered(catalog.providers.filter { channel == nil || $0.key == channel }, query: query)
        return List {
            if let disabledReason {
                Section { Label(disabledReason, systemImage: "lock").foregroundStyle(.secondary) }
            }
            if let model = RemoteModels.model(choice, in: catalog), model.supportsEffort, query.isEmpty, channel == nil || channel == choice?.providerKey {
                Section("Effort") {
                    Picker("Effort", selection: effort) {
                        ForEach(LocalEffort.offered, id: \.self) { effort in
                            Text(verbatim: effort.title).tag(Optional(effort))
                        }
                    }
                    .pickerStyle(.segmented)
                    .disabled(disabledReason != nil)
                }
            }
            if query.isEmpty && channel == nil && !recent.isEmpty {
                Section("Recent") {
                    ForEach(recent, id: \.self) { entry in
                        if let provider = catalog.provider(entry.provider) {
                            Button {
                                pick(entry)
                                dismiss()
                            } label: {
                                HStack {
                                    Image(systemName: "clock.arrow.circlepath").foregroundStyle(.secondary)
                                    VStack(alignment: .leading, spacing: 3) {
                                        Text(verbatim: RemoteModels.title(entry, in: catalog))
                                        Text(verbatim: RemoteModels.providerName(provider)).font(.caption).foregroundStyle(.secondary)
                                    }
                                    Spacer()
                                    if entry.provider == choice?.provider && entry.model == choice?.model {
                                        Image(systemName: "checkmark").foregroundStyle(Color.accentColor)
                                    }
                                }.frame(minHeight: 44).contentShape(Rectangle())
                            }.tint(.primary).disabled(disabledReason != nil || !session.isConnected)
                        }
                    }
                }
            }
            ForEach(providers, id: \.key) { provider in
                Section {
                    ForEach(provider.models) { model in
                        row(model, of: provider)
                    }
                } header: {
                    Text(verbatim: RemoteModels.providerName(provider)).textCase(nil)
                } footer: {
                    if !provider.available { Text(verbatim: provider.reason ?? String(localized: "Unavailable")) }
                }
            }
        }
        .overlay {
            if providers.isEmpty { ContentUnavailableView.search(text: query) }
        }
        .searchable(text: $query, placement: .navigationBarDrawer(displayMode: .always), prompt: Text("Search models and providers"))
        .scrollDismissesKeyboard(.interactively)
        .autocorrectionDisabled()
        .textInputAutocapitalization(.never)
    }

    private var effort: Binding<LocalEffort?> {
        Binding(get: { choice?.effort }, set: { value in
            guard var next = choice, let value else { return }
            next.effort = value
            pick(next)
        })
    }

    private func row(_ model: LocalModelInfo, of provider: LocalModelProvider) -> some View {
        let current = choice?.provider == provider.id && choice?.model == model.id
        return Button {
            pick(LocalModelChoice(provider: provider.id, model: model.id, effort: model.supportsEffort ? choice?.effort : nil))
            if !model.supportsEffort { dismiss() } else { query = ""; channel = provider.key }
        } label: {
            HStack(spacing: DS.Spacing.s) {
                Text(verbatim: model.displayName)
                Spacer(minLength: DS.Spacing.s)
                if model.free {
                    Text("Free").font(.caption.weight(.semibold)).foregroundStyle(.green)
                }
                Image(systemName: "checkmark")
                    .fontWeight(.semibold)
                    .foregroundStyle(Color.accentColor)
                    .opacity(current ? 1 : 0)
                    .accessibilityHidden(true)
            }
            .frame(minHeight: 36)
            .contentShape(Rectangle())
        }
        .tint(.primary)
        .disabled(!provider.available || disabledReason != nil || !session.isConnected)
        .accessibilityAddTraits(current ? .isSelected : [])
    }
}

/// The permission modes. Those not allowed stay visible, with why. Bypass Permissions asks for
/// the device's owner every time, then for a confirmation.
struct RemotePermissionSheet: View {
    let current: LocalPermissionPreset
    let computer: String
    let options: [RemotePermissionOption]
    let pick: (LocalPermissionPreset) -> Void
    var owner: any RemoteOwnerAuthenticating = RemotePermissionSheet.defaultOwner
    @State private var confirming = false
    @State private var refused = false
    @Environment(\.dismiss) private var dismiss

    static var defaultOwner: any RemoteOwnerAuthenticating {
        #if DEBUG
        if RemoteDemoScreen.fakesOwner { return RemoteDemoOwner() }
        #endif
        return DeviceRemoteOwner()
    }

    var body: some View {
        NavigationStack {
            List {
                ForEach(options) { option in
                    row(option)
                }
            }
            .navigationTitle("Permission Mode")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("Done") { dismiss() }
                }
            }
        }
        .presentationDetents([.large])
        .alert("Bypass Permissions?", isPresented: $confirming) {
            Button("Turn On", role: .destructive) { apply(.fullAccess) }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("The agent will edit files and run any command on \(computer) without asking.")
        }
        .alert("Passcode Required", isPresented: $refused) {
            Button("OK", role: .cancel) {}
        } message: {
            Text("Set a passcode on this device to use Bypass Permissions.")
        }
        #if DEBUG
        .task {
            if RemoteDemoScreen.take(.permissions) == "bypass",
               options.contains(where: { $0.preset == .fullAccess && $0.reason == nil }) {
                await choose(.fullAccess)
            }
        }
        #endif
    }

    private func row(_ option: RemotePermissionOption) -> some View {
        let bypass = option.preset == .fullAccess
        let label = HStack(alignment: .firstTextBaseline, spacing: DS.Spacing.m) {
                Image(systemName: RemotePermissionOption.symbol(option.preset))
                    .foregroundStyle(option.reason != nil ? Color.secondary : bypass ? Color.orange : Color.accentColor)
                    .frame(minWidth: 24)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 3) {
                    Text(verbatim: RemotePermissionOption.title(option.preset))
                        .foregroundStyle(option.reason != nil ? Color.secondary : bypass ? Color.orange : Color.primary)
                    Text(verbatim: RemotePermissionOption.detail(option.preset))
                        .font(.footnote)
                        .foregroundStyle(.secondary)
                    if let reason = option.reason {
                        Label(reason, systemImage: "lock")
                            .labelStyle(RemoteTightLabelStyle())
                            .font(.footnote.weight(.medium))
                            .foregroundStyle(.secondary)
                    }
                }
                                .frame(maxWidth: .infinity, alignment: .leading)
                Image(systemName: "checkmark")
                    .fontWeight(.semibold)
                    .foregroundStyle(Color.accentColor)
                    .opacity(option.preset == current ? 1 : 0)
                    .accessibilityHidden(true)
            }
            .padding(.vertical, DS.Spacing.xs)
            .contentShape(Rectangle())
        return Group {
            if option.reason == nil {
                Button { Task { await choose(option.preset) } } label: { label }
                    .buttonStyle(.plain)
            } else {
                // Not a button: a disabled one would fade the reason too.
                label.accessibilityElement(children: .combine)
            }
        }
        .accessibilityAddTraits(option.preset == current ? .isSelected : [])
    }

    private func choose(_ preset: LocalPermissionPreset) async {
        guard preset != current else { return dismiss() }
        guard preset == .fullAccess else { return apply(preset) }
        switch await RemoteBypassGate.check(owner) {
        case .refused: refused = true
        case .confirm: confirming = true
        case .cancelled: break
        }
    }

    private func apply(_ preset: LocalPermissionPreset) {
        pick(preset)
        dismiss()
    }
}

/// The two chips of the composer.
struct RemoteChip: View {
    let symbol: String
    let title: String
    var tint: Color = .secondary
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(spacing: 5) {
                Image(systemName: symbol).imageScale(.small)
                Text(verbatim: title).lineLimit(1)
                Image(systemName: "chevron.up.chevron.down").imageScale(.small).opacity(0.5)
            }
            .font(.footnote.weight(.medium))
            .foregroundStyle(tint)
            .padding(.horizontal, 10)
            .padding(.vertical, 6)
            .background(tint.opacity(0.11), in: Capsule())
            .expandedHitArea(7)
        }
        .buttonStyle(.plain)
    }
}
#endif
