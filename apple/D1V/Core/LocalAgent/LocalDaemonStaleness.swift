#if os(macOS)
import Darwin
import Foundation

/// The daemon outlives the app. One left running from before this copy of D1V was installed
/// (the app was replaced by hand, not by its own updater) keeps serving without whatever the
/// new version added, Cloud Computer's switch among it.
enum LocalDaemonStaleness {
    /// Whether the daemon `pid` should give way to the bundled one. `lacksFeatures`: it did not
    /// know a method this app needs, whoever started it.
    static func isStale(pid: pid_t, lacksFeatures: Bool,
                        helper: URL = Bundle.main.bundleURL.appendingPathComponent(DaemonLoginItem.helperPath)) -> Bool {
        // Without a bundled daemon there is nothing better to start.
        guard pid > 1, FileManager.default.isExecutableFile(atPath: helper.path), let started = startTime(of: pid) else { return false }
        if lacksFeatures { return true }
        var buffer = [CChar](repeating: 0, count: 4 * Int(MAXPATHLEN))
        // No path: its executable is gone, so it is not the bundled one.
        guard proc_pidpath(pid, &buffer, UInt32(buffer.count)) > 0 else { return true }
        // A daemon of the d1v CLI is the user's own and stays.
        guard String(cString: buffer).hasSuffix("/" + DaemonLoginItem.helperPath) else { return false }
        // The change time is when the file arrived on this Mac, whatever its build date.
        var info = stat()
        guard stat(helper.path, &info) == 0 else { return false }
        return started < TimeInterval(info.st_ctimespec.tv_sec) + TimeInterval(info.st_ctimespec.tv_nsec) / 1e9
    }

    private static func startTime(of pid: pid_t) -> TimeInterval? {
        var info = proc_bsdinfo()
        let size = Int32(MemoryLayout<proc_bsdinfo>.size)
        guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size else { return nil }
        return TimeInterval(info.pbi_start_tvsec) + TimeInterval(info.pbi_start_tvusec) / 1e6
    }
}
#endif
