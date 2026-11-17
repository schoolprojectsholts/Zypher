namespace Zypher
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();
            Theme.Load();   // the colors must exist before the first page is created
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            return new Window(new NavigationPage(new LoginPage()));
        }
    }
}