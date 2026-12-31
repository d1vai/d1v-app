#if os(iOS)
import SwiftUI

/// The message field, the model and permission chips, and send or stop.
struct RemoteComposer: View {
    let session: RemoteComputerSession
    let sessionId: LocalSessionID
    /// Bumped to put the cursor in the message field.
    var focusRequest = 0
    /// A message left: bring the end into view.
    let didSend: () -> Void

    let openSide: (String) -> Void
    @FocusState private var focused: Bool
    @State private var catalog: LocalModelsListResult?
    @State private var commands: [LocalCustomCommand] = []
    @State private var showsModels = false
    @State private var retryModels = 0
    @State private var loadingModels = true
    private struct Request: Equatable { let cwd: String?; let connected: Bool; let retry: Int }
    @State private var showsPermissions = false
    @State private var voice = RemoteVoiceDraft()
    @Environment(\.scenePhase) private var scenePhase
    @State private var sending = false
    @State private var sends = 0
    @Environment(\.dynamicTypeSize) private var typeSize

    private var store: LocalAgentStore { session.store }
    private var info: LocalSessionInfo? { store.session(sessionId) }
    private var choice: LocalModelChoice? { info.map { LocalModelChoice(provider: $0.provider, model: $0.model, effort: $0.effort) } }
    private var running: Bool { store.isWorking(sessionId) }

    private var draft: Binding<String> {
        Binding(get: { session.drafts[sessionId] }, set: { session.drafts[sessionId] = $0 })
    }

    var body: some View {
        let sendReason = session.reason(for: .send, in: sessionId)
        VStack(alignment: .leading, spacing: DS.Spacing.s) {
            if sendReason == nil { suggestions }
            if let query = RemoteSlash.query(draft.wrappedValue) { commandList(query) }
            VStack(alignment: .leading, spacing: DS.Spacing.s) {
                TextField(text: draft, prompt: Text("Message"), axis: .vertical) {
                    Text("Message")
                }
                .textFieldStyle(.plain)
                .lineLimit(typeSize.isAccessibilitySize ? 1...3 : 1...6)
                .focused($focused)
                .disabled(voice.listening)
                .onDisappear { voice.stop() }
                .onChange(of: scenePhase) { _, phase in if phase != .active { voice.stop() } }
                .onChange(of: sessionId) { _, _ in voice.stop() }
                .onChange(of: sendReason) { _, reason in if reason != nil { voice.stop() } }
                if voice.failed {
                    Text("Voice input unavailable. Check microphone and speech permissions.").font(.caption)
                }
                let layout = typeSize.isAccessibilitySize
                    ? AnyLayout(VStackLayout(alignment: .leading, spacing: DS.Spacing.m))
                    : AnyLayout(HStackLayout(spacing: DS.Spacing.s))
                HStack(alignment: .bottom, spacing: DS.Spacing.s) {
                    // The Planning marker takes its own line rather than squeeze the others.
                    ViewThatFits(in: .horizontal) {
                        layout { chips; planningChip }
                        VStack(alignment: .leading, spacing: DS.Spacing.m) {
                            planningChip
                            layout { chips }
                        }
                    }
                    Spacer(minLength: 0)
                    buttons(sendReason)
                }
                // The controls stop growing before they crowd out the conversation.
                .dynamicTypeSize(...DynamicTypeSize.accessibility1)
            }
            .padding(.horizontal, 14)
            .padding(.top, 11)
            .padding(.bottom, 9)
            .background(Color(uiColor: .secondarySystemBackground), in: RoundedRectangle(cornerRadius: 22, style: .continuous))
            if let sendReason, session.isConnected {
                Label(sendReason, systemImage: "lock")
                    .labelStyle(RemoteTightLabelStyle())
                    .font(.footnote)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.horizontal, DS.Spacing.s)
            }
        }
        .frame(maxWidth: 760)
        .frame(maxWidth: .infinity)
        .padding(.horizontal, DS.Spacing.m)
        .padding(.vertical, DS.Spacing.s)
        .sensoryFeedback(.impact(weight: .light), trigger: sends)
        .onChange(of: focusRequest) { _, _ in focused = true }
        .task(id: Request(cwd: info?.cwd, connected: session.isConnected, retry: retryModels)) {
            guard session.isConnected, let cwd = info?.cwd else { loadingModels = false; return }
            loadingModels = true
            let result = try? await store.listModels(cwd: cwd)
            guard !Task.isCancelled else { return }
            catalog = result
            loadingModels = false
            if session.may(.send) { commands = (try? await store.listCommands(cwd: cwd)) ?? [] }
        }
        .sheet(isPresented: $showsModels) {
            RemoteModelSheet(session: session, catalog: catalog, choice: choice, loading: loadingModels, retry: { retryModels += 1 },
                             disabledReason: session.reason(for: .changeSettings, in: sessionId)) {
                let selection = $0
                store.setModel(selection, for: sessionId) { session.rememberModel(selection) }
            }
        }
        .sheet(isPresented: $showsPermissions) {
            RemotePermissionSheet(current: info?.preset ?? .ask, computer: session.name,
                                  options: RemotePermissionOption.all { session.reason(forUsing: $0, in: sessionId) }) {
                store.setPreset($0, for: sessionId)
            }
        }
        #if DEBUG
        .task {
            switch RemoteDemoScreen.take(.composer) {
            case "models": showsModels = true
            case "permissions", "bypass": showsPermissions = true
            case "commands": session.drafts[sessionId] = "/"
            case "keyboard": focused = true
            default: break
            }
        }
        #endif
    }

    @ViewBuilder
    private var chips: some View {
        RemoteChip(symbol: "cpu", title: RemoteModels.title(choice, in: catalog)) { showsModels = true }
            .accessibilityLabel(Text("Model"))
            .accessibilityValue(Text(verbatim: RemoteModels.title(choice, in: catalog)))
        let preset = info?.preset ?? .ask
        RemoteChip(symbol: RemotePermissionOption.symbol(preset), title: RemotePermissionOption.title(preset),
                   tint: preset == .fullAccess ? .orange : .secondary) { showsPermissions = true }
            .accessibilityLabel(Text("Permission Mode"))
            .accessibilityValue(Text(verbatim: RemotePermissionOption.title(preset)))
    }

    @ViewBuilder
    private var planningChip: some View {
        if info?.plan == true {
            RemotePlanningChip {
                Task { await session.endPlanning(in: sessionId) }
            }
            .disabled(!session.may(.changeSettings, in: sessionId) || running)
        }
    }

    private func buttons(_ sendReason: String?) -> some View {
        let empty = draft.wrappedValue.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        let canSend = !empty && sendReason == nil && !sending
        return HStack(spacing: DS.Spacing.m) {
            Button {
                voice.failed = false
                voice.toggle(draft)
            } label: {
                Image(systemName: voice.listening ? "waveform.circle.fill" : "mic")
                    .foregroundStyle(voice.listening ? Color.red : Color.secondary)
                    .frame(width: 30, height: 32)
            }
            .disabled(sendReason != nil || sending)
            .accessibilityLabel(voice.listening ? Text("Stop dictation") : Text("Voice draft"))
            if running {
                Button {
                    store.interrupt(sessionId)
                } label: {
                    Image(systemName: "stop.fill")
                        .font(.footnote.weight(.bold))
                        .foregroundStyle(Color(uiColor: .systemBackground))
                        .frame(width: 32, height: 32)
                        .background(Color.primary.opacity(0.85), in: Circle())
                        .expandedHitArea(6)
                }
                .buttonStyle(.plain)
                .disabled(!session.may(.interrupt, in: sessionId))
                .opacity(session.may(.interrupt, in: sessionId) ? 1 : 0.35)
                .keyboardShortcut(".", modifiers: .command)
                .accessibilityLabel(Text("Stop"))
            }
            if !running || !empty {
                Button(action: send) {
                    Image(systemName: "arrow.up")
                        .font(.subheadline.weight(.bold))
                        .foregroundStyle(.white)
                        .frame(width: 32, height: 32)
                        .background(canSend ? Color.accentColor : Color.secondary.opacity(0.35), in: Circle())
                        .expandedHitArea(6)
                }
                .buttonStyle(.plain)
                .disabled(!canSend)
                .keyboardShortcut(.return, modifiers: .command)
                .accessibilityLabel(Text("Send"))
                .accessibilityHint(Text(verbatim: sendReason ?? ""))
            }
        }
    }

    private func token(_ item: LocalSessionInfo) -> String {
        "@「\(item.title) · \(item.id.suffix(8))」"
    }

    @ViewBuilder private var suggestions: some View {
        let value = draft.wrappedValue
        if let at = value.lastIndex(of: "@"),
           value[..<at].last.map({ !$0.isASCII || $0.isWhitespace || $0.isPunctuation }) ?? true {
            let query = String(value[value.index(after: at)...])
            if !query.contains(where: \.isWhitespace), !query.contains("「") {
                let recent = store.sessions.filter { $0.id != sessionId && !$0.isSide && (query.isEmpty || $0.title.localizedCaseInsensitiveContains(query)) }
                    .sorted { $0.updatedAt > $1.updatedAt }.prefix(6)
                if !recent.isEmpty {
                    RemoteCappedScroll(maxHeight: 190) {
                        VStack(spacing: 0) {
                            ForEach(Array(recent)) { item in
                                Button {
                                    draft.wrappedValue = String(value[..<at]) + token(item) + " "
                                    focused = true
                                } label: {
                                    HStack {
                                        Image(systemName: "bubble.left")
                                        Text(verbatim: item.title).lineLimit(1)
                                        Spacer()
                                        Text(verbatim: String(item.id.suffix(8))).font(.caption2).foregroundStyle(.secondary)
                                    }.padding(.horizontal).frame(minHeight: 44).contentShape(Rectangle())
                                }.buttonStyle(.plain)
                            }
                        }
                    }.background(Color(uiColor: .secondarySystemBackground), in: RoundedRectangle(cornerRadius: 14))
                }
            }
        }
    }

    private func commandList(_ query: String) -> some View {
        let defaults = [LocalCustomCommand(name: "goal", description: String(localized: "Describe a goal for this chat")),
                        LocalCustomCommand(name: "btw", description: String(localized: "Ask in a side chat"))]
        let all = defaults.filter { d in !commands.contains { $0.name == d.name } } + commands
        let found = RemoteSlash.matches(all, query: query == "bwt" ? "btw" : query)
        return Group {
            if !found.isEmpty {
                let rows = VStack(alignment: .leading, spacing: 0) {
                        ForEach(found) { command in
                            Button {
                                session.drafts[sessionId] = "/\(command.name) "
                                focused = true
                            } label: {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(verbatim: "/\(command.name)").font(.body.monospaced())
                                    if !command.description.isEmpty {
                                        Text(verbatim: command.description).font(.footnote).foregroundStyle(.secondary).lineLimit(2)
                                    }
                                }
                                .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
                                .padding(.horizontal, 14)
                                .contentShape(Rectangle())
                            }
                            .buttonStyle(.plain)
                            if command.id != found.last?.id { Divider().padding(.leading, 14) }
                        }
                    }
                    .padding(.vertical, DS.Spacing.xs)
                RemoteCappedScroll(maxHeight: 220) { rows }
                .background(Color(uiColor: .secondarySystemBackground), in: RoundedRectangle(cornerRadius: DS.Radius.card, style: .continuous))
                .accessibilityElement(children: .contain)
                .accessibilityLabel(Text("Commands"))
            }
        }
    }

    private func send() {
        guard session.may(.send, in: sessionId), !sending else { return }
        voice.stop()
        sending = true
        sends += 1
        let cwd = info?.cwd ?? ""
        Task {
            defer { sending = false }
            let failure = await session.drafts.submit(sessionId) { text in
                var message = text
                if let call = RemoteSlash.call(text, commands: commands) {
                    message = try await store.expandCommand(cwd: cwd, name: call.name, arguments: call.arguments)
                } else if text.hasPrefix("/btw ") || text.hasPrefix("/bwt ") {
                    let side = try await store.askSide(String(text.dropFirst(5)), in: sessionId)
                    openSide(side.id)
                    return
                } else if text.hasPrefix("/goal ") {
                    message = String(localized: "Goal") + " — " + text.dropFirst(6)
                }
                let mentions = store.sessions.filter { $0.id != sessionId && text.contains(token($0)) }
                    .map { LocalMention.session(sessionId: $0.id, title: $0.title) }
                didSend()
                try await store.sendMessage(message, mentions: mentions, to: sessionId)
            }
            if let failure { store.lastError = failure }
        }
    }
}
#endif
