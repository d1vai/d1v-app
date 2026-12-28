#if os(macOS)
import SwiftUI

/// d1vd discovers accounts by directory name. The path must stay fixed through login
/// because Claude Code also uses it to identify its Keychain entry.
struct LocalAgentAccount {
    let provider: ProviderLogin
    let name: String
    let directory: URL

    init?(_ provider: ProviderLogin, name: String, root: URL = LocalDaemonPaths.root()) {
        guard provider == .codex || provider == .claude,
              name.lowercased() != "default",
              name.wholeMatch(of: /[A-Za-z0-9][A-Za-z0-9._-]{0,63}/) != nil else { return nil }
        self.provider = provider
        self.name = name
        directory = root.appendingPathComponent("accounts").appendingPathComponent(provider.rawValue)
            .appendingPathComponent(name)
    }

    private var pending: URL { directory.appendingPathComponent(".d1v-pending") }
    var unfinished: Bool { FileManager.default.fileExists(atPath: pending.path) }

    func prepare() throws {
        let files = FileManager.default
        let attributes: [FileAttributeKey: Any] = [.posixPermissions: 0o700]
        try files.createDirectory(at: directory.deletingLastPathComponent(), withIntermediateDirectories: true, attributes: attributes)
        // A cancelled login can be resumed under the same name.
        if unfinished, try directory.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true { return }
        try files.createDirectory(at: directory, withIntermediateDirectories: false, attributes: attributes)
        try Data().write(to: pending, options: .withoutOverwriting)
    }

    func complete() throws {
        try FileManager.default.removeItem(at: pending)
    }

    // The daemon can cache a usage row from before another account was added.
    static func choices(for agent: AgentUsage, root: URL = LocalDaemonPaths.root()) -> [String] {
        guard let provider = ProviderLogin(rawValue: agent.id), provider == .codex || provider == .claude else {
            return agent.accounts
        }
        let folder = root.appendingPathComponent("accounts").appendingPathComponent(agent.id)
        guard let entries = try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: [.isDirectoryKey, .isSymbolicLinkKey]) else {
            return agent.accounts
        }
        let names = entries.compactMap { url -> String? in
            let name = url.lastPathComponent
            guard let info = try? url.resourceValues(forKeys: [.isDirectoryKey, .isSymbolicLinkKey]),
                  info.isDirectory == true, info.isSymbolicLink != true,
                  let profile = Self(provider, name: name, root: root) else { return nil }
            return profile.unfinished ? nil : name
        }
        return ["default"] + Set(names + agent.accounts.filter {
            $0 != "default" && Self(provider, name: $0, root: root) == nil
        }).sorted()
    }
}

struct AddAgentAccountSheet: View {
    let store: LocalAgentStore
    @Environment(\.dismiss) private var dismiss
    @State private var provider = ProviderLogin.codex
    @State private var name = ""
    @State private var error: String?
    private var account: LocalAgentAccount? {
        LocalAgentAccount(provider, name: name.trimmingCharacters(in: .whitespacesAndNewlines))
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 17) {
            Label("Add Account", systemImage: "person.crop.circle.badge.plus")
                .font(.title3.weight(.semibold))
                .symbolRenderingMode(.hierarchical)
            VStack(alignment: .leading, spacing: 7) {
                Text("Provider").font(.subheadline.weight(.medium))
                Picker("Provider", selection: $provider) {
                    Text(verbatim: "Codex").tag(ProviderLogin.codex)
                    Text(verbatim: "Claude Code").tag(ProviderLogin.claude)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
            }
            VStack(alignment: .leading, spacing: 6) {
                Text("Account name").font(.subheadline.weight(.medium))
                TextField("Account name", text: $name, prompt: Text("e.g. work"))
                    .labelsHidden()
                if !name.isEmpty && account == nil {
                    Text("Use 1–64 English letters, digits, dots, underscores or hyphens. Start with a letter or digit. “default” is reserved.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }
            GroupBox {
                VStack(alignment: .leading, spacing: 8) {
                    Label("We recommend up to two accounts per provider, including your system default.", systemImage: "info.circle")
                    Label("Continue to open the provider’s sign-in page in your browser. D1V will select this account after you sign in.", systemImage: "safari")
                }
                .font(.subheadline)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(5)
            }
            if let error { Text(verbatim: error).foregroundStyle(.red) }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Continue in Browser") {
                    guard let account else { return }
                    do {
                        try account.prepare()
                        AgentUsageCenter.shared.add(account, store: store)
                        dismiss()
                    } catch CocoaError.fileWriteFileExists {
                        error = String(localized: "This account name is already in use.")
                    } catch { self.error = error.localizedDescription }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(account == nil || !store.connection.isConnected || AgentUsageCenter.shared.login != nil)
            }
        }
        .onChange(of: name) { error = nil }
        .onChange(of: provider) { error = nil }
        .padding(24).frame(width: 420)
    }
}
#endif
