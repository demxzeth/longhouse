using Longhouse.Interop;

namespace Longhouse.Butter;

/// <summary>
/// Severity level for in-game overlay toast notifications.
/// </summary>
public enum OverlayToastSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>
/// Service for displaying transient toast notifications and persistent top banners in the Longhouse overlay.
/// </summary>
public interface IOverlayNotificationService
{
    /// <summary>Displays a transient toast notification in the overlay.</summary>
    void ShowToast(string text, OverlayToastSeverity severity = OverlayToastSeverity.Info, float durationSeconds = 8f);

    /// <summary>Displays or updates a keyed toast notification in place (no duplicates).</summary>
    void ShowOrUpdateToast(string key, string text, OverlayToastSeverity severity = OverlayToastSeverity.Info, float durationSeconds = 8f);

    /// <summary>Removes any active toast matching <paramref name="key"/>.</summary>
    void DismissToast(string key);

    /// <summary>Shows an interactive multi-page modal wizard overlay.</summary>
    void ShowModalWizard(
        string id,
        string title,
        IReadOnlyList<string> pages,
        string primaryButtonLabel,
        string closeButtonLabel,
        Action<bool>? onClosed = null);

    /// <summary>Closes the currently open modal wizard, if any.</summary>
    void CloseModal();

    /// <summary>Shows or hides the overlay banner with the given text.</summary>
    void SetBanner(string text, bool visible);

    /// <summary>Hides and clears the overlay banner.</summary>
    void ClearBanner();
}

/// <summary>
/// Default <see cref="IOverlayNotificationService"/> backed by <see cref="NativeHostBridge"/>.
/// Safely no-ops when the native runtime is not initialized.
/// </summary>
public sealed class NativeOverlayNotificationService : IOverlayNotificationService
{
    public void ShowToast(string text, OverlayToastSeverity severity = OverlayToastSeverity.Info, float durationSeconds = 8f)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        NativeHostBridge.ShowOverlayToast(text, (int)severity, durationSeconds);
    }

    public void ShowOrUpdateToast(string key, string text, OverlayToastSeverity severity = OverlayToastSeverity.Info, float durationSeconds = 8f)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        NativeHostBridge.UpsertOverlayToast(key ?? string.Empty, text, (int)severity, durationSeconds);
    }

    public void DismissToast(string key)
    {
        if (!NativeHostBridge.IsInitialized || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        NativeHostBridge.DismissOverlayToast(key);
    }

    public void ShowModalWizard(
        string id,
        string title,
        IReadOnlyList<string> pages,
        string primaryButtonLabel,
        string closeButtonLabel,
        Action<bool>? onClosed = null)
    {
        if (!NativeHostBridge.IsInitialized || pages == null || pages.Count == 0)
        {
            return;
        }

        NativeHostBridge.ShowOverlayModal(id, title, pages, primaryButtonLabel, closeButtonLabel, onClosed);
    }

    public void CloseModal()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return;
        }

        NativeHostBridge.CloseOverlayModal();
    }

    public void SetBanner(string text, bool visible)
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return;
        }

        NativeHostBridge.SetOverlayBanner(text ?? string.Empty, visible);
    }

    public void ClearBanner()
    {
        if (!NativeHostBridge.IsInitialized)
        {
            return;
        }

        NativeHostBridge.SetOverlayBanner(string.Empty, visible: false);
    }
}
