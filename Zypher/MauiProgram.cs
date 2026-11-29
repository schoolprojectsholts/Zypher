using Microsoft.Extensions.Logging;

namespace Zypher
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            // The standard start of every MAUI app (made by Visual Studio).
            MauiAppBuilder builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                    fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                });

#if DEBUG
    		builder.Logging.AddDebug();
#endif

            return builder.Build();
        }
    }
}
