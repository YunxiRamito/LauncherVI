namespace LauncherVI.Plugins;

/// <summary>
/// Native launcher dialogs for plugins (contract v10), styled with the active launcher palette,
/// Win10/Win11 corner style, high-contrast fallback, and theme sounds.
/// Resolve via <c>host.Services.TryGet&lt;IPluginDialogService&gt;()</c>.
/// All methods are safe to call from background threads; UI work is marshalled by the host.
/// </summary>
public interface IPluginDialogService
{
    /// <summary>
    /// Shows a native confirmation dialog. Returns <c>true</c> if confirmed, <c>false</c> if
    /// cancelled or unavailable.
    /// </summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText,
        bool destructive = false);

    /// <summary>
    /// Shows a native key-capture dialog supporting F1–F12, A–Z, 0–9, NumPad and punctuation keys.
    /// Returns the chosen key name (for example <c>"F3"</c>, <c>"K"</c>, <c>"NumPad1"</c>), or
    /// <c>null</c> when cancelled.
    /// </summary>
    Task<string?> PickHotkeyAsync(string title, string currentKey, string? defaultKey = "F3",
        string? hint = null);

    /// <summary>
    /// Opens a live QR code dialog (for example scanning a login QR code) and returns a handle
    /// that updates the QR payload/image and status line while open.
    /// Returns <c>null</c> if the window is not ready or cannot show a modal dialog.
    /// </summary>
    Task<IPluginQrDialog?> ShowQrDialogAsync(string title, string subtitle,
        string? initialStatus = null, CancellationToken cancellation = default);
}

/// <summary>Live handle to an open QR dialog created by <see cref="IPluginDialogService.ShowQrDialogAsync"/> (contract v10).</summary>
public interface IPluginQrDialog : IAsyncDisposable
{
    /// <summary>Displays a PNG (or BMP/JPEG) QR image supplied as raw bytes.</summary>
    void SetQrImage(byte[] pngBytes);

    /// <summary>Encodes <paramref name="payload"/> natively into a crisp QR code and displays it.</summary>
    void SetQrText(string payload);

    /// <summary>Displays an already encoded QR matrix of '0' and '1' rows including a four-module
    /// white margin. Returns false if malformed, cancelled, or the UI queue is unavailable.</summary>
    bool SetQrRows(IReadOnlyList<string> qrRows);

    /// <summary>Updates the status text below the QR code.</summary>
    void SetStatus(string status, bool isError = false);

    /// <summary>Closes the dialog programmatically.</summary>
    void Close();

    /// <summary>Signalled when the player cancels or closes the dialog.</summary>
    CancellationToken Cancelled { get; }
}
