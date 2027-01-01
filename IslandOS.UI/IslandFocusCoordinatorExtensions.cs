namespace IslandOS.UI
{
    /// <summary>
    /// WinUI 3 FocusState bridge for <see cref="IslandFocusCoordinator"/>.
    /// Kept in IslandOS.UI so IslandOS.AppCore stays pure net8.0 without WinUI dependencies.
    /// </summary>
    internal static class IslandFocusCoordinatorExtensions
    {
        public static Microsoft.UI.Xaml.FocusState ResolveFocusState(
            this IslandFocusCoordinator coordinator,
            bool? isKeyboardOverride = null)
        {
            return coordinator.ResolveFocusKind(isKeyboardOverride) == IslandFocusKind.Keyboard
                ? Microsoft.UI.Xaml.FocusState.Keyboard
                : Microsoft.UI.Xaml.FocusState.Programmatic;
        }
    }
}
