#if os(iOS)
import SwiftUI

/// The sessions of one computer. In a wide window the conversation sits beside the list.
struct RemoteSessionsView: View {
    let session: RemoteComputerSession
    let platform: String

    @State private var selected: LocalSessionID?
    @State private var forked: String?
    @State private var forking = false
    @State private var search = ""
    @State private var creating = false
    @State private var showingUsage = false
    @State private var wide = false
    @Environment(\.horizontalSizeClass) private var sizeClass

    private var store: LocalAgentStore { session.store }

    var body: some View {
        GeometryReader { geometry in
            Group {
                if fits(geometry.size.width) {
                    HStack(spacing: 0) {
                        list.frame(width: min(360, geometry.size.width * 0.38))
                        Divider().ignoresSafeArea()
                        detail
                    }
                } else {
                    list
                }
            }
            .onChange(of: fits(geometry.size.width), initial: true) { _, value in wide = value }
        }
        .navigationTitle(Text(verbatim: session.name))
        .navigationBarTitleDisplayMode(.inline)
        .navigationDestination(item: Binding(get: { wide ? nil : selected }, set: { if !wide { selected = $0 } })) { id in
            RemoteConversationView(session: session, sessionId: id, embedded: false, fork: fork, openSide: { selected = $0 }, forked: forked == id)
        }
        .toolbar {
            ToolbarItemGroup(placement: .topBarTrailing) {
                if let message = session.toolbarConnectionMessage {
                    RemoteToolbarLoading(message: message)
                } else if session.isConnected && !store.hasListed && store.lastError == nil {
                    RemoteToolbarLoading(message: String(localized: "Loading…"))
                } else {
                    Button { showingUsage = true } label: { Image(systemName: "chart.donut") }
                        .disabled(!session.isConnected)
                        .accessibilityLabel(Text("Model usage"))
                    Menu {
                        if let access = session.access {
                            Section(RemoteComputerText.explanation(access, platform: platform)) {
                                Label(RemoteComputerText.title(access), systemImage: "checkmark.shield")
                            }
                        }
                    } label: {
                        Image(systemName: "info.circle")
                    }
                    .accessibilityLabel(Text("Access"))
                    Button { creating = true } label: { Image(systemName: "square.and.pencil") }
                        .disabled(!session.may(.createSession))
                        .accessibilityLabel(Text("New Session"))
                        .accessibilityHint(Text(verbatim: session.reason(for: .createSession) ?? ""))
                        .keyboardShortcut("n", modifiers: [.command, .shift])
                }
            }
        }
        .sheet(isPresented: $showingUsage) { RemoteUsageView(session: session) }
        .sheet(isPresented: $creating) {
            RemoteNewSessionView(session: session) { id in
                creating = false
                selected = id
            }
        }
        .errorAlert("Something Went Wrong", message: Binding(get: { selected == nil ? store.lastError : nil },
                                                            set: { store.lastError = $0 }))
        #if DEBUG
        .task { await openDemoScreen() }
        #endif
    }

    @ViewBuilder
    private var detail: some View {
        if let selected, store.session(selected) != nil {
            RemoteConversationView(session: session, sessionId: selected, embedded: true, fork: fork, openSide: { self.selected = $0 }, forked: forked == selected)
                .id(selected)
        } else {
            ContentUnavailableView("Select a Session", systemImage: "bubble.left.and.text.bubble.right")
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    /// Two columns need a regular width and room for both.
    private func fits(_ width: CGFloat) -> Bool { sizeClass == .regular && width >= 680 }

    private var list: some View {
        let pending = Set(store.transcriptStates.filter { !$0.value.pendingApprovals.isEmpty }.keys)
        let sections = RemoteSessionList.sections(store.sessions, search: search, pending: pending)
        return List {
            ForEach(sections) { section in
                Section {
                    ForEach(section.sessions) { info in
                        row(info, needsAnswer: section.needsAnswer, pending: pending.contains(info.id))
                    }
                } header: {
                    header(section)
                }
            }
        }
        .listStyle(.insetGrouped)
        .scrollDismissesKeyboard(.interactively)
        .modifier(RemoteSessionSearch(text: $search, inColumn: wide))
        .refreshable {
            if session.isConnected { await store.reload() } else { session.retry() }
        }
        .overlay {
            if sections.isEmpty { emptyState }
        }
        .safeAreaInset(edge: .top, spacing: 0) { RemoteConnectionBar(session: session) }
    }

    @ViewBuilder
    private var emptyState: some View {
        if !search.isEmpty, !store.sessions.isEmpty {
            ContentUnavailableView.search(text: search)
        } else if session.isConnected, store.hasListed {
            ContentUnavailableView {
                Label("No Sessions Yet", systemImage: "bubble.left.and.text.bubble.right")
            } description: {
                Text(verbatim: RemoteComputerText.noSessionsMessage(platform: platform))
            } actions: {
                if session.may(.createSession) {
                    Button("New Session") { creating = true }.buttonStyle(.borderedProminent)
                }
            }
        } else if session.isConnected, let error = store.lastError {
            VStack(spacing: DS.Spacing.m) {
                Text(verbatim: error).foregroundStyle(.secondary)
                Button("Retry") {
                    store.lastError = nil
                    Task { await store.reload() }
                }.buttonStyle(.bordered)
            }
            .multilineTextAlignment(.center)
            .padding()
        } else if session.isConnected || session.toolbarConnectionMessage != nil {
            Color.clear
        } else {
            ContentUnavailableView {
                Label("Not Connected", systemImage: "desktopcomputer.trianglebadge.exclamationmark")
            } description: {
                Text("Sessions appear when the computer is connected again.")
            }
        }
    }

    private func header(_ section: RemoteSessionSection) -> some View {
        Group {
            if section.needsAnswer {
                Text(verbatim: section.title).foregroundStyle(.orange)
            } else {
                Text(verbatim: section.title)
            }
        }
        .font(.subheadline.weight(.semibold))
        .textCase(nil)
        .accessibilityAddTraits(.isHeader)
    }

    private func fork(_ id: LocalSessionID, _ seq: UInt64?) {
        guard !forking, session.may(.changeSettings, in: id) else { return }
        forking = true
        Task {
            defer { forking = false }
            do {
                let result = try await store.forkSession(id, throughSeq: seq, select: false)
                forked = result.id
                selected = result.id
                forking = false
                Task {
                    try? await Task.sleep(for: .seconds(2))
                    if forked == result.id { forked = nil }
                }
            } catch {
                store.lastError = String(localized: "Fork failed. Check access and update the cloud computer.") + " " + error.localizedDescription
            }
        }
    }

    private func forkButton(_ info: LocalSessionInfo) -> some View {
        Button { fork(info.id, nil) } label: {
            Label("Fork session", systemImage: "arrow.triangle.branch")
        }
        .disabled(forking || !session.may(.changeSettings, in: info.id))
    }

    private func row(_ info: LocalSessionInfo, needsAnswer: Bool, pending: Bool) -> some View {
        Button {
            selected = info.id
        } label: {
            RemoteSessionRow(info: info, status: RemoteSessionStatus(info, hasPending: pending),
                             folder: needsAnswer ? (info.folder as NSString).lastPathComponent : nil,
                             showsChevron: !wide)
        }
        .tint(.primary)
        .listRowBackground(wide && selected == info.id ? Color.accentColor.opacity(0.14) : Color.cardBackground)
        .accessibilityAddTraits(wide && selected == info.id ? .isSelected : [])
        .contextMenu { forkButton(info) }
        .swipeActions(edge: .trailing, allowsFullSwipe: false) {
            forkButton(info).tint(.blue)
            if session.may(.changeSettings, in: info.id) {
                Button {
                    if selected == info.id { selected = nil }
                    store.archiveSession(info.id)
                } label: {
                    Label("Archive", systemImage: "archivebox")
                }
                .tint(.indigo)
            }
        }
    }

    #if DEBUG
    private func openDemoScreen() async {
        guard let screen = RemoteDemoScreen.take(.sessions) else { return }
        for _ in 0..<50 where store.sessions.isEmpty { try? await Task.sleep(for: .milliseconds(100)) }
        switch screen {
        case "new": creating = true
        case "sessions", "offline": break
        case "docs": selected = "ses_docs"
        case "release": selected = "ses_release"
        case "plan": selected = "ses_emails"
        default: selected = "ses_checkout"
        }
    }
    #endif
}

/// The navigation bar's search field spans the conversation too, so beside it the list has its own.
private struct RemoteSessionSearch: ViewModifier {
    @Binding var text: String
    let inColumn: Bool

    func body(content: Content) -> some View {
        if inColumn {
            content.safeAreaInset(edge: .top, spacing: 0) {
                HStack(spacing: DS.Spacing.s) {
                    Image(systemName: "magnifyingglass").foregroundStyle(.secondary).accessibilityHidden(true)
                    TextField("Search", text: $text)
                        .autocorrectionDisabled()
                        .textInputAutocapitalization(.never)
                    if !text.isEmpty {
                        Button { text = "" } label: {
                            Image(systemName: "xmark.circle.fill").foregroundStyle(.secondary).expandedHitArea(10)
                        }
                        .buttonStyle(.plain)
                        .accessibilityLabel(Text("Clear"))
                    }
                }
                .padding(.horizontal, DS.Spacing.m)
                .frame(minHeight: 40)
                .background(Color(uiColor: .tertiarySystemFill), in: Capsule())
                .padding(.horizontal, DS.Spacing.l)
                .padding(.vertical, DS.Spacing.s)
            }
        } else {
            content.searchable(text: $text, placement: .navigationBarDrawer(displayMode: .automatic), prompt: Text("Search"))
        }
    }
}

private struct RemoteSessionRow: View {
    let info: LocalSessionInfo
    let status: RemoteSessionStatus
    let folder: String?
    let showsChevron: Bool
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.dynamicTypeSize) private var typeSize

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: DS.Spacing.m) {
            Text(verbatim: info.emoji ?? "💬")
                .font(.title3)
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 4) {
                Text(verbatim: info.title)
                    .font(.body)
                    .lineLimit(typeSize.isAccessibilitySize ? nil : 2)
                // Side by side where it fits, else one under another.
                ViewThatFits(in: .horizontal) {
                    HStack(spacing: DS.Spacing.s) { meta.lineLimit(1) }.fixedSize()
                    VStack(alignment: .leading, spacing: 2) { meta }
                }
                .font(.footnote)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if showsChevron {
                Image(systemName: "chevron.right")
                    .font(.footnote.weight(.semibold))
                    .foregroundStyle(.tertiary)
                    .accessibilityHidden(true)
            }
        }
        .padding(.vertical, 2)
        .contentShape(Rectangle())
        .accessibilityElement(children: .combine)
    }

    @ViewBuilder
    private var meta: some View {
        Label {
            Text(verbatim: status.title)
        } icon: {
            Image(systemName: status.symbol)
                .symbolEffect(.pulse, isActive: status == .running && !reduceMotion)
        }
        .labelStyle(RemoteTightLabelStyle())
        .foregroundStyle(tint)
        Text(Date(timeIntervalSince1970: TimeInterval(info.updatedAt) / 1000), format: .relative(presentation: .named))
            .foregroundStyle(.secondary)
        if let folder {
            Text(verbatim: folder).foregroundStyle(.secondary)
        }
    }

    private var tint: Color {
        switch status {
        case .running: .accentColor
        case .waiting: .orange
        case .interrupted: .red
        case .done, .fresh: .secondary
        }
    }
}

/// Icon and title close together.
struct RemoteTightLabelStyle: LabelStyle {
    func makeBody(configuration: Configuration) -> some View {
        HStack(spacing: 4) {
            configuration.icon
            configuration.title
        }
    }
}
#endif
