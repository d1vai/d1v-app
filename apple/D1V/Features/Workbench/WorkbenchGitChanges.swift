#if os(macOS)
import Foundation

/// Changes on disk can come from a shell command, an editor, or another session.
struct WorkbenchGitChange: Identifiable, Hashable, Sendable {
    let path: String
    let status: String

    var id: Self { self }
    var isNew: Bool { status == "??" || status.contains("A") }
    var symbol: String { status.last == "D" ? "doc.badge.minus" : isNew ? "doc.badge.plus" : "doc.text" }

    static func read(cwd: String) -> [Self] {
        let directory = URL(fileURLWithPath: cwd, isDirectory: true)
        let git = "/usr/bin/git"
        guard let prefixOutput = WorkbenchCommand.output(git, ["rev-parse", "--show-prefix"], cwd: directory, limit: 8192),
              let prefix = String(data: prefixOutput.dropLast(), encoding: .utf8),
              let status = WorkbenchCommand.output(
                git, ["--no-optional-locks", "-c", "core.fsmonitor=false", "status", "--porcelain=v1",
                      "-z", "--untracked-files=all", "--no-renames", "--ignore-submodules=dirty", "--", "."],
                cwd: directory, limit: 4 * 1024 * 1024
              ) else { return [] }

        return status.split(separator: 0).compactMap { entry in
            guard entry.count > 3, let path = String(data: entry.dropFirst(3), encoding: .utf8),
                  path.hasPrefix(prefix) else { return nil }
            // Porcelain paths are repository-relative. Keep the session's spelling of
            // its own directory (e.g. /var rather than /private/var).
            let url = directory.appendingPathComponent(String(path.dropFirst(prefix.count))).standardizedFileURL
            return Self(path: url.path, status: String(decoding: entry.prefix(2), as: UTF8.self))
        }
    }
}

/// Run a local system tool with literal arguments and cap how much data can enter the UI.
enum WorkbenchCommand {
    static func output(_ executable: String, _ arguments: [String], cwd: URL? = nil, limit: Int) -> Data? {
        let command = Process()
        let pipe = Pipe()
        command.executableURL = URL(fileURLWithPath: executable)
        command.arguments = arguments
        command.currentDirectoryURL = cwd
        command.standardOutput = pipe
        command.standardInput = FileHandle.nullDevice
        command.standardError = FileHandle.nullDevice
        let reader = pipe.fileHandleForReading
        defer { try? reader.close() }
        do {
            try command.run()
            var data = Data()
            while let chunk = try reader.read(upToCount: min(64 * 1024, limit - data.count + 1)), !chunk.isEmpty {
                data.append(chunk)
                if data.count > limit {
                    if command.isRunning { command.terminate() }
                    command.waitUntilExit()
                    return nil
                }
            }
            command.waitUntilExit()
            return command.terminationStatus == 0 ? data : nil
        } catch {
            if command.isRunning { command.terminate() }
            return nil
        }
    }
}
#endif
