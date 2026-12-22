using Themify.Core.Services;

namespace Themify.Desktop.Runtime;

/// <summary>
/// One desktop utility (widgets, launcher, clipboard, ...). Implementations are discovered by reflection
/// (public, non-abstract, parameterless ctor) so workstreams never edit a shared registration list.
/// All methods are called on the UI thread.
/// </summary>
public interface IDesktopUtility
{
    string Id { get; }                       // one of ComponentIds.RuntimeUtilities
    string DisplayName { get; }
    UtilityStatus Status { get; }
    string? StatusReason { get; }            // why Unavailable/Failed
    void Start(UtilitySettings settings);
    void Apply(UtilitySettings settings);    // hot-apply changed config
    void Stop();
    void Activate();                         // "openUtility" from tray/app/hotkey
}

public enum UtilityStatus { Stopped, Running, Unavailable, Failed }
