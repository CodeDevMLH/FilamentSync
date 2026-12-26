using Microsoft.AspNetCore.Components;

namespace BambuMan
{
    /// <summary>
    /// Lets native code (the Android back button / back gesture) drive the Blazor router.
    /// Any non-home route jumps directly back to the Scanner home tab (<c>/</c>); pressing back on the
    /// Scanner tab itself exits/minimizes the app.
    /// </summary>
    public class AppNavigation
    {
        private NavigationManager? navigationManager;

        public void Attach(NavigationManager manager) => navigationManager = manager;

        /// <summary>True on the scan page, or before the web view has rendered anything.</summary>
        public bool IsAtHome => navigationManager == null || CurrentPath(navigationManager) == string.Empty;

        /// <summary>
        /// Jumps straight back to the Scanner home tab (<c>/</c>) from any other page.
        /// Returns false when already on the Scanner tab so Android minimizes/exits the app.
        /// </summary>
        public bool TryGoBack()
        {
            if (IsAtHome) return false;

            navigationManager!.NavigateTo("/", replace: true);
            return true;
        }

        public static string CurrentPath(NavigationManager manager) => manager.ToBaseRelativePath(manager.Uri).Split('?', '#')[0].TrimEnd('/');
    }
}
