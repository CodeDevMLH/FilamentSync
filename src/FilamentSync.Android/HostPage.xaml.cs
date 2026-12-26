using Microsoft.AspNetCore.Components.WebView;

namespace BambuMan
{
    /// <summary>
    /// The single native page: hosts the Blazor UI. Only the QR scanner is still native, pushed modally over this page.
    /// </summary>
    public partial class HostPage
    {
        public HostPage()
        {
            InitializeComponent();
            BlazorWebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
        }

        private static void OnBlazorWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs e)
        {
#if ANDROID
            // Disable Android 12+ elastic WebView stretch so the topbar and bottom navigation bar never bend/stretch on overscroll.
            e.WebView.OverScrollMode = Android.Views.OverScrollMode.Never;

            // Re-register our back handler AFTER BlazorWebView initializes so it takes priority over
            // WebView's own browser-history back handler (LIFO order in OnBackPressedDispatcher).
            if (Platform.CurrentActivity is MainActivity mainActivity)
                mainActivity.EnsureBackCallbackOnTop();
#endif
        }
    }
}
