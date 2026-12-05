using SBModManager.Models;

namespace SBModManager.Services;

/// <summary>
/// Single composition point for services. Services resolve the application state through this
/// container instead of touching <see cref="AppState.Instance"/> directly, so tests can swap
/// in a fake state without changing production code or interfering with concurrent UI threads.
/// </summary>
public static class AppServices
{
    private static IAppState _state = AppState.Instance;
    private static readonly AsyncLocal<IAppState?> ScopedState = new();

    public static IAppState State
    {
        get => ScopedState.Value ?? _state;
        set => _state = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Restore production defaults (used by tests that override the state).</summary>
    public static void Reset()
    {
        ScopedState.Value = null;
        _state = AppState.Instance;
    }

    /// <summary>
    /// Run an action against a temporary state scoped to the current async/execution flow,
    /// leaving concurrent UI/background threads untouched.
    /// </summary>
    public static T WithState<T>(IAppState state, Func<T> action)
    {
        var previous = ScopedState.Value;
        ScopedState.Value = state ?? throw new ArgumentNullException(nameof(state));
        try
        {
            return action();
        }
        finally
        {
            ScopedState.Value = previous;
        }
    }
}
