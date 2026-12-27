using D1V.Core.Cloud.Shells;
using D1V.Platform.Terminal;

namespace D1V.Workbench.Cloud.Areas.Terminal;

/// <summary>
/// A cloud shell as the app's terminal sees a process, so that the screen, the VT engine and the
/// terminal control are the local ones. It never reports an exit: the page shows the shell's end.
/// </summary>
internal sealed class RemotePty : IPtyProcess, IPtyFactory, IShellLocator
{
    private readonly RemoteShell _shell;

    private RemotePty(RemoteShell shell)
    {
        _shell = shell;
        shell.Output += OnOutput;
    }

    /// <summary>The screen of one shell, kept while the shell is open.</summary>
    public static TerminalSession Screen(RemoteShell shell)
    {
        var pty = new RemotePty(shell);
        var session = new TerminalSession("cloud-shell", "", pty, pty);
        session.Start();
        return session;
    }

    public event Action<ReadOnlyMemory<byte>>? Output;
    event Action<int>? IPtyProcess.Exited { add { } remove { } }

    // No local process: an id that has no children.
    public int ProcessId => -1;
    public bool HasExited => false;

    public void Write(ReadOnlySpan<byte> data) => _shell.Write(data);
    public void Resize(int columns, int rows) => _shell.Resize(columns, rows);
    public void Dispose() => _shell.Output -= OnOutput;

    private void OnOutput(ReadOnlyMemory<byte> data) => Output?.Invoke(data);

    IPtyProcess IPtyFactory.Start(PtyStartInfo info) => this;

    // "bash" makes the terminal's Clear send Ctrl+L, which the remote shell understands.
    (string Executable, IReadOnlyList<string> Arguments) IShellLocator.Locate(string? preferred) => ("bash", []);
}
