namespace SeekClaw.Runtime.ComputerUse.Abstractions;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Single-responsibility contract for window enumeration and focus management.
/// </summary>
public interface IWindowManager
{
    // Null from a supporting driver means no foreground target could be identified now.
    bool SupportsForegroundIdentity => false;
    Task<string?> GetActiveWindowIdentityAsync(CancellationToken ct) => Task.FromResult<string?>(null);
    Task<string?> GetActiveWindowTitleAsync(CancellationToken ct);
    Task<IReadOnlyList<WindowInfo>> ListWindowsAsync(CancellationToken ct);
    Task<bool> FocusWindowAsync(string titleOrId, CancellationToken ct);
}
