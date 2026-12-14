using Core.Logging;
using Core.Models;
using Core.Services.Twitch;
using System.Windows;

namespace UI.Views
{
    /// <summary>
    /// Shows Twitch's authorization page for the Android app client in the account's browser profile and picks the
    /// access token out of the redirect.
    /// </summary>
    public partial class TwitchAppAuthWindow : Window
    {
        private readonly string _url;

        /// <summary>Opens the authorization page.</summary>
        /// <param name="url">The authorization address to load.</param>
        /// <param name="account">The account to authorize; its browser profile is already signed in.</param>
        public TwitchAppAuthWindow(string url, AccountModel account)
        {
            _url = url;
            InitializeComponent();
            Title = $"Allow drops access for {account.DisplayName}";
            Web.CreationProperties = UI.Diagnostics.NetworkMeters.CreateProperties(account.UserDataFolder);
            Loaded += OnLoaded;
            Closed += (_, _) => Web.Dispose();
        }

        /// <summary>The token Twitch returned, or <see langword="null"/> when the window was closed first.</summary>
        public string? AccessToken { get; private set; }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Loaded -= OnLoaded;

            try
            {
                await Web.EnsureCoreWebView2Async();

                // The token is in the address fragment; the redirect is stopped there so the page never receives it.
                Web.CoreWebView2.NavigationStarting += (_, args) => args.Cancel = TryCapture(args.Uri);
                Web.CoreWebView2.SourceChanged += (_, _) => TryCapture(Web.CoreWebView2.Source);
                Web.CoreWebView2.Navigate(_url);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("TwitchAppAuth", $"Could not open the authorization page: {ex.Message}");
                Close();
            }
        }

        private bool TryCapture(string url)
        {
            if (AccessToken != null || TwitchAppAuth.ReadRedirectToken(url) is not { } token)
                return false;

            AccessToken = token;
            // Closing from inside a WebView2 event is not allowed, so it is queued.
            Dispatcher.BeginInvoke(Close);
            return true;
        }
    }
}