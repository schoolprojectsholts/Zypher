namespace Zypher
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();
            Theme.Load();   // the colors must exist before the first page is created
        }

        protected override Window CreateWindow(IActivationState activationState)
        {
            // The first page is the login page, inside a NavigationPage (so pages can be opened on top of it).
            return new Window(new NavigationPage(new LoginPage()));
        }
    }
}