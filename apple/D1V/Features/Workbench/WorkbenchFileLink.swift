#if os(macOS)
import Foundation

enum WorkbenchFileLink {
    /// Foundation keeps relative Markdown links relative. Resolve them against this
    /// session's working directory, never against the app's process directory.
    static func resolve(_ link: URL, cwd: String) -> URL? {
        let path = link.path(percentEncoded: false)
        guard !path.isEmpty, !path.contains("\0") else { return nil }
        let root = URL(fileURLWithPath: cwd, isDirectory: true)
        switch link.scheme?.lowercased() {
        case nil where link.host == nil:
            return URL(fileURLWithPath: path, relativeTo: root).standardizedFileURL
        case "file" where link.host == nil || link.host?.isEmpty == true || link.host == "localhost":
            guard path.hasPrefix("/") else { return nil }
            return URL(fileURLWithPath: path).standardizedFileURL
        default:
            return nil
        }
    }
}
#endif
