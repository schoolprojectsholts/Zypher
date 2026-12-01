namespace Zypher
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();
            Theme.Load();   // the colors must exist before the first page is created

            // When the app meets a server certificate it doesn't trust yet, this asks the user (see ChatClient.cs).
            UserSession.Connection.AskToTrustCertificate = AskToTrustCertificateAsync;
        }

        // Shows the server's fingerprint and asks whether to trust it. Runs on the UI thread (screens live there).
        private static Task<bool> AskToTrustCertificateAsync(string fingerprint, bool changed)
        {
            return MainThread.InvokeOnMainThreadAsync(() => ShowTrustQuestionAsync(fingerprint, changed));
        }

        private static async Task<bool> ShowTrustQuestionAsync(string fingerprint, bool changed)
        {
            if (Current == null || Current.Windows.Count == 0 || Current.Windows[0].Page == null)
                return false;
            Page page = Current.Windows[0].Page;

            string grouped = ChatClient.GroupFingerprint(fingerprint);
            if (changed)
            {
                return await page.DisplayAlert("⚠ The server's certificate changed",
                    "This is NOT the certificate this app trusted before. Somebody may be pretending to be the server.\n\n" +
                    "Trust the new one only if you created a new server.pfx yourself, and the fingerprint below is " +
                    "exactly the one printed in the server's console:\n\n" + grouped,
                    "Trust the new certificate", "Cancel");
            }

            return await page.DisplayAlert("New server",
                "This is the first time the app connects to this server. Compare this fingerprint with the one " +
                "printed in the server's console ([TLS] Certificate fingerprint). Trust it only if they are the same:\n\n" + grouped,
                "Trust", "Cancel");
        }

        protected override Window CreateWindow(IActivationState activationState)
        {
            // The first page is the login page, inside a NavigationPage (so pages can be opened on top of it).
            return new Window(new NavigationPage(new LoginPage()));
        }
    }
}