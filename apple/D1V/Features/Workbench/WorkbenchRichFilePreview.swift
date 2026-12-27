#if os(macOS)
import AppKit
import QuickLookUI
import SwiftUI

struct WorkbenchQuickLook: NSViewRepresentable {
    let url: URL

    // Use Quick Look for formats macOS commonly previews in Finder, preserving the
    // text/code view for source files and the existing fallback for unknown formats.
    nonisolated static let extensions: Set<String> = [
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "pages", "numbers", "key",
        "rtf", "rtfd", "odt", "ods", "odp", "svg", "mov", "mp4", "m4v", "mp3", "m4a", "wav", "aiff",
    ]

    func makeNSView(context: Context) -> QLPreviewView {
        let view = QLPreviewView(frame: .zero, style: .normal)!
        view.shouldCloseWithWindow = true
        return view
    }

    func updateNSView(_ view: QLPreviewView, context: Context) {
        if (view.previewItem as? URL) != url { view.previewItem = url as NSURL }
    }

    static func dismantleNSView(_ view: QLPreviewView, coordinator: Void) {
        view.close()
    }
}

enum XMindOutline {
    struct Row: Equatable {
        let title: String
        let depth: Int
        var isSheet = false
    }

    private static let byteLimit = 2 * 1024 * 1024
    private static let rowLimit = 2_000
    private static let depthLimit = 40

    static func read(_ url: URL) -> [Row] {
        var rows: [Row] = []
        if let data = entry("content.json", in: url),
           let sheets = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] {
            for sheet in sheets.prefix(rowLimit) {
                guard rows.count < rowLimit else { break }
                guard let root = sheet["rootTopic"] as? [String: Any] else { continue }
                if let title = sheet["title"] as? String, !title.isEmpty {
                    rows.append(Row(title: title, depth: 0, isSheet: true))
                }
                append(root, at: 0, to: &rows)
            }
        }
        if rows.isEmpty, let data = entry("content.xml", in: url),
           let document = try? XMLDocument(data: data, options: [.nodeLoadExternalEntitiesNever]) {
            for sheet in document.rootElement()?.elements(forName: "sheet").prefix(rowLimit) ?? [] {
                guard rows.count < rowLimit else { break }
                guard let root = sheet.elements(forName: "topic").first else { continue }
                if let title = sheet.elements(forName: "title").first?.stringValue, !title.isEmpty {
                    rows.append(Row(title: title, depth: 0, isSheet: true))
                }
                append(root, at: 0, to: &rows)
            }
        }
        return rows
    }

    private static func entry(_ name: String, in url: URL) -> Data? {
        WorkbenchCommand.output("/usr/bin/unzip", ["-p", url.path, name], limit: byteLimit)
    }

    private static func append(_ topic: [String: Any], at depth: Int, to rows: inout [Row]) {
        guard rows.count < rowLimit, depth < depthLimit else { return }
        rows.append(Row(title: topic["title"] as? String ?? "", depth: depth))
        let children = topic["children"] as? [String: Any]
        for group in ["attached", "detached"] {
            for child in children?[group] as? [[String: Any]] ?? [] {
                guard rows.count < rowLimit else { return }
                append(child, at: depth + 1, to: &rows)
            }
        }
    }

    private static func append(_ topic: XMLElement, at depth: Int, to rows: inout [Row]) {
        guard rows.count < rowLimit, depth < depthLimit else { return }
        rows.append(Row(title: topic.elements(forName: "title").first?.stringValue ?? "", depth: depth))
        for children in topic.elements(forName: "children") {
            for group in children.elements(forName: "topics") {
                for child in group.elements(forName: "topic") {
                    guard rows.count < rowLimit else { return }
                    append(child, at: depth + 1, to: &rows)
                }
            }
        }
    }
}

struct XMindOutlineView: View {
    let rows: [XMindOutline.Row]

    var body: some View {
        ScrollView {
            LazyVStack(alignment: .leading, spacing: 7) {
                ForEach(rows.indices, id: \.self) { index in
                    let row = rows[index]
                    HStack(alignment: .firstTextBaseline, spacing: 7) {
                        Image(systemName: row.isSheet ? "list.bullet.indent" : row.depth == 0 ? "circle.fill" : "circle")
                            .font(.system(size: 8))
                            .foregroundStyle(row.isSheet ? Color.accentColor : Color.secondary)
                            .accessibilityHidden(true)
                        Text(verbatim: row.title)
                            .font(row.isSheet || row.depth == 0 ? .callout.weight(.semibold) : .callout)
                            .textSelection(.enabled)
                    }
                    .padding(.leading, CGFloat(min(row.depth, 10)) * 12)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(DS.Spacing.s)
        }
    }
}
#endif
