#if os(macOS)
import SwiftUI

/// Codex may put a question, its choices and a later progress update in one assistant event.
/// Only an isolated flat list after a question is actionable. Preserve all other Markdown.
struct CodexPrompt {
    let before: String
    let choices: [String]
    let after: String

    init?(_ text: String) {
        guard text.contains("?") || text.contains("？"),
              !text.contains("```"), !text.contains("~~~") else { return nil }
        let lines = text.components(separatedBy: "\n")
        for i in lines.indices {
            let line = lines[i].trimmingCharacters(in: .whitespaces)
            guard line.last == "?" || line.last == "？", !lines[i].hasPrefix(" "),
                  !line.hasPrefix(">"), !line.hasPrefix("- ") else { continue }
            var j = i + 1
            if j < lines.count && lines[j].isEmpty { j += 1 }
            var options: [String] = []
            while j < lines.count, !lines[j].isEmpty {
                let row = lines[j]
                let prefix = ["- ", "* ", "• ", "\(options.count + 1). "].first { row.hasPrefix($0) }
                guard let prefix else { break }
                let option = row.dropFirst(prefix.count).trimmingCharacters(in: .whitespaces)
                guard (1...100).contains(option.count), !options.contains(option),
                      !option.contains(where: { "[]<>`*".contains($0) || $0.isNewline }),
                      !option.hasPrefix("/"), !option.contains("://") else { break }
                options.append(option)
                j += 1
            }
            guard (2...6).contains(options.count), j == lines.count || lines[j].isEmpty else { continue }
            before = lines[...i].joined(separator: "\n")
            choices = options
            after = lines[j...].joined(separator: "\n").trimmingCharacters(in: .newlines)
            return
        }
        return nil
    }

    static func browserNote(_ text: String) -> (title: String, body: String)? {
        let prefix = "::browser-complete{title="
        guard text.hasPrefix(prefix) else { return nil }
        let line = text.prefix { !$0.isNewline }
        guard line.last == "}",
              let title = try? JSONDecoder().decode(String.self, from: Data(line.dropFirst(prefix.count).dropLast().utf8)),
              !title.isEmpty else { return nil }
        return (title, String(text.dropFirst(line.count).drop(while: { $0.isNewline })))
    }

    static func isCurrent(_ seq: UInt64, turn: String, items: [LocalTranscriptItem], running: String?) -> Bool {
        guard running == nil || running == turn else { return false }
        for item in items.reversed() where !item.isFromSubagent {
            if item.seq == seq { return true }
            switch item.kind {
            case .message(.user, _), .message(.remoteUser, _), .approval: return false
            case .turnFinished(let id, let outcome, _, _):
                if id != turn || outcome != .completed { return false }
            case .assistant(let id, let text):
                if id != turn || running == nil || CodexPrompt(text) != nil { return false }
            default: break
            }
        }
        return false
    }
}

struct CodexBrowserNote: View {
    let title: String

    var body: some View {
        Label { Text(verbatim: title) } icon: { Image(systemName: "globe") }
            .font(WorkbenchTheme.Fonts.step)
            .foregroundStyle(WorkbenchTheme.secondaryText)
    }
}

struct CodexReplyView: View {
    let store: LocalAgentStore
    let sessionId: LocalSessionID
    let seq: UInt64
    let turn: LocalTurnID
    let text: String
    @State private var selection: String?
    @State private var sending = false

    private var active: Bool {
        guard let session = store.session(sessionId), session.state == .running || session.state == .idle else { return false }
        return CodexPrompt.isCurrent(seq, turn: turn, items: store.transcriptItems(for: sessionId),
                                     running: store.runningTurnId(for: sessionId))
    }

    var body: some View {
        let note = CodexPrompt.browserNote(text)
        let markdown = note?.body ?? text
        VStack(alignment: .leading, spacing: 10) {
            if let note {
                CodexBrowserNote(title: note.title)
            }
            if let prompt = CodexPrompt(markdown), active {
                MarkdownView(text: prompt.before).textSelection(.enabled)
                VStack(alignment: .leading, spacing: 5) {
                    ForEach(prompt.choices, id: \.self) { option in
                        Button {
                            selection = selection == option ? nil : option
                        } label: {
                            HStack(spacing: 8) {
                                Image(systemName: selection == option ? "checkmark.circle.fill" : "circle")
                                    .foregroundStyle(selection == option ? Color.accentColor : Color.secondary)
                                Text(verbatim: option).multilineTextAlignment(.leading).fixedSize(horizontal: false, vertical: true)
                            }
                            .padding(8)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .background(selection == option ? Color.accentColor.opacity(0.1) : WorkbenchTheme.fill,
                                        in: RoundedRectangle(cornerRadius: 7))
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .accessibilityAddTraits(selection == option ? .isSelected : [])
                    }
                    Button("Send reply") { submit() }
                        .buttonStyle(WorkbenchOutlineButtonStyle())
                        .disabled(selection == nil)
                }
                .frame(maxWidth: 500, alignment: .leading)
                .disabled(sending)
                if !prompt.after.isEmpty { MarkdownView(text: prompt.after).textSelection(.enabled) }
            } else if !markdown.isEmpty {
                MarkdownView(text: markdown).textSelection(.enabled)
            }
        }
    }

    private func submit() {
        guard let selection, !sending, active else { return }
        sending = true
        Task {
            do {
                try await store.sendMessage(selection, to: sessionId,
                                            delivery: store.runningTurnId(for: sessionId) == turn ? .steer : .queue)
            } catch {
                sending = false
                store.report(error)
            }
        }
    }
}
#endif
