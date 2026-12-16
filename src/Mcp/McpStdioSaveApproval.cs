using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using LauncherVI.Ai;
using LauncherVI.Engine;

namespace LauncherVI.Mcp;

/// <summary>Local consent for stdio only. The headless MCP process never initializes XAML.</summary>
internal static class McpStdioSaveApproval
{
    private const int Allow = 1, Cancel = 2, Details = 100;
    private const uint WmInitDialog = 0x110, WmCommand = 0x111, WmClose = 0x10;

    internal static ValueTask<bool> ConfirmAsync(McpSaveApprovalRequest request, CancellationToken cancellation)
    {
        bool Permitted() => !cancellation.IsCancellationRequested &&
            LauncherAiSettingsStore.Load().FileAccessMode != McpFileAccessMode.ReadOnly &&
            !McpToolHelpers.DetectRunningGameProcesses(LauncherSettingsStore.Load(false)).Running;

        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || !Permitted())
            return ValueTask.FromResult(false);

        var text = new LauncherText(CultureInfo.CurrentUICulture, LauncherRuntime.Settings.Ui.Language);
        string T(string key, string fallback) => text.Get(key) is { Length: > 0 } value && value != key ? value : fallback;
        string title = "Launcher VI · MCP · " + request.Title(T);
        string body = request.Detail(T).ReplaceLineEndings("\r\n");
        // Never offer an approval on truncated or ambiguously ordered display text.
        if (body.Length > 60000 || body.Any(c => c == '\0' || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            return ValueTask.FromResult(false);

        var template = Template(title, T("aiFileOnce", "仅允许本次"), T("cancel", "取消"));
        CancellationTokenRegistration registration = default;
        nint Handle(nint window, uint message, nuint parameter, nint control)
        {
            switch (message)
            {
                case WmInitDialog:
                    if (!SetDlgItemTextW(window, Details, body) ||
                        GetWindowTextLengthW(GetDlgItem(window, Details)) != body.Length)
                    {
                        EndDialog(window, Cancel);
                        return 1;
                    }
                    registration = cancellation.Register(() => PostMessageW(window, WmClose, 0, 0));
                    return 1;
                case WmClose:
                    EndDialog(window, Cancel);
                    return 1;
                case WmCommand:
                    int id = (int)(parameter & 0xffff);
                    if (id == Cancel || (id == Allow && control != 0 && control == GetDlgItem(window, Allow)))
                    {
                        EndDialog(window, id);
                        return 1;
                    }
                    break;
            }
            return 0;
        }

        try
        {
            // A failed dialog, Escape, title-bar close, or a changed permission is a denial.
            nint choice = DialogBoxIndirectParamW(GetModuleHandleW(null), template, 0, Handle, 0);
            return ValueTask.FromResult(choice == Allow && Permitted());
        }
        finally { registration.Dispose(); }
    }

    // DLGTEMPLATE uses UTF-16 strings and DWORD-aligned controls. The first tab stop
    // and default button are both Cancel. The read-only edit wraps and scrolls long paths.
    private static byte[] Template(string title, string approve, string cancel)
    {
        const uint popup = 0x80000000, caption = 0x00c00000, systemMenu = 0x80000;
        const uint center = 0x800, setFont = 0x40, modalFrame = 0x80;
        const uint child = 0x40000000, visible = 0x10000000, tabStop = 0x10000, verticalScroll = 0x200000;
        const uint multiline = 4, readOnly = 0x800, autoVerticalScroll = 0x40, defaultButton = 1;
        const ushort button = 0x80, edit = 0x81;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.Unicode);
        void Word(int value) => writer.Write(checked((ushort)value));
        void Label(string value) { writer.Write(Encoding.Unicode.GetBytes(value)); Word(0); }
        void Item(int id, ushort type, uint style, int x, int y, int width, int height, string label)
        {
            while (stream.Position % 4 != 0) writer.Write((byte)0);
            writer.Write(child | visible | tabStop | style);
            writer.Write(0u);
            Word(x); Word(y); Word(width); Word(height); Word(id);
            Word(0xffff); Word(type); Label(label); Word(0);
        }

        writer.Write(popup | caption | systemMenu | center | setFont | modalFrame);
        writer.Write(0u);
        Word(3); Word(0); Word(0); Word(335); Word(209);
        Word(0); Word(0); Label(title); Word(9); Label("Segoe UI");
        Item(Cancel, button, defaultButton, 251, 180, 74, 19, cancel);
        Item(Allow, button, 0, 151, 180, 94, 19, approve);
        Item(Details, edit, multiline | readOnly | verticalScroll | autoVerticalScroll, 10, 10, 315, 160, "");
        return stream.ToArray();
    }

    private delegate nint DialogProc(nint hwnd, uint message, nuint parameter, nint control);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DialogBoxIndirectParamW(nint module, byte[] template, nint owner, DialogProc proc, nint param);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SetDlgItemTextW(nint dialog, int id, string value);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowTextLengthW(nint control);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EndDialog(nint dialog, nint result);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint window, uint message, nuint parameter, nint data);
}
