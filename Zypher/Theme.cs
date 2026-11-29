using System;
using System.Collections.Generic;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Storage;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // One theme in the list on the profile page.
    public class ThemeOption
    {
        public string Id { get; }
        public string Name { get; }
        public string Description { get; }

        public ThemeOption(string id, string name, string description)
        {
            Id = id;
            Name = name;
            Description = description;
        }
    }

    // The app's color themes.
    //
    // Every color the app uses has a name (a "key"): Bg, Surface, Text, Accent...
    // A theme is a table: key -> color. Apply() copies the chosen table into the app's resources.
    //
    // XAML pages use the keys with {DynamicResource Accent} instead of a fixed color like "#B4643A".
    // "Dynamic" means: when the resource changes, every control that uses it updates by itself,
    // so switching the theme recolors the open screens right away.
    // Some properties (Border.Stroke, shapes) take a Brush instead of a Color,
    // so each key also exists as "<key>Brush" (for example LineBrush).
    //
    // Code that draws by hand (the chat background, the icons) asks for the color while drawing: Theme.Accent.
    public static class Theme
    {
        public static ThemeOption[] All =
        {
            new ThemeOption("paper", "Paper", "Warm cream and clay (light)"),
            new ThemeOption("espresso", "Espresso", "Dark roast and clay (dark)"),
            new ThemeOption("neon", "Neon", "Night with pink and cyan glow"),
            new ThemeOption("moss", "Moss", "Soft greens (light)"),
            new ThemeOption("mono", "Mono", "Black and white, nothing else")
        };

        // The order of the colors in every row below.
        private static string[] Keys =
        {
            "Bg", "Surface", "Field", "Line", "Text", "Muted", "Faint",
            "Accent", "OnAccent", "Accent2", "Mine", "MineText", "Theirs", "Avatar", "Ok", "Danger"
        };

        private static Dictionary<string, string[]> Palettes = MakePalettes();
        private static Dictionary<string, string[]> AvatarTints = MakeAvatarTints();

        private static Dictionary<string, string[]> MakePalettes()
        {
            Dictionary<string, string[]> p = new Dictionary<string, string[]>();
            //                          Bg         Surface    Field      Line       Text       Muted      Faint
            //                          Accent     OnAccent   Accent2    Mine       MineText   Theirs     Avatar     Ok         Danger
            p["paper"] = new string[] { "#F6F1E9", "#FFFDF8", "#EFE8DD", "#DDD3C4", "#2A2520", "#6F665B", "#9A9084",
                                        "#B4643A", "#FFFDF8", "#5E8A5C", "#E9D5C2", "#2A2520", "#FFFDF8", "#C9B8A3", "#5E8A5C", "#B5473A" };
            p["espresso"] = new string[] { "#1C1A17", "#26231F", "#2E2A25", "#3A352F", "#ECE6DC", "#A69C8E", "#7A7166",
                                        "#D08C60", "#1C1A17", "#8DB38B", "#4A3A2E", "#F3EADF", "#2E2A25", "#5A4E42", "#8DB38B", "#E07A6B" };
            p["neon"] = new string[] { "#0B0A12", "#13111D", "#1A1727", "#2B2640", "#F4F1FF", "#A79FC4", "#6F6890",
                                        "#FF3EA5", "#0B0A12", "#2DE2E6", "#3A1036", "#FFE3F3", "#1A1727", "#2B2640", "#2DE2E6", "#FF5C5C" };
            p["moss"] = new string[] { "#EEF2EA", "#FBFCF8", "#E2E9DC", "#CCD8C3", "#1E2A1F", "#5B6B5C", "#8A998A",
                                        "#3F7D4E", "#FBFCF8", "#B4643A", "#D3E4CF", "#1E2A1F", "#FBFCF8", "#B7C9B0", "#3F7D4E", "#B5473A" };
            p["mono"] = new string[] { "#FFFFFF", "#FFFFFF", "#F2F2F2", "#D9D9D9", "#111111", "#555555", "#8C8C8C",
                                        "#111111", "#FFFFFF", "#8C8C8C", "#111111", "#FFFFFF", "#F2F2F2", "#DDDDDD", "#111111", "#B00020" };
            return p;
        }

        // A few soft colors per theme for the round pictures of people who have no photo.
        private static Dictionary<string, string[]> MakeAvatarTints()
        {
            Dictionary<string, string[]> t = new Dictionary<string, string[]>();
            t["paper"] = new string[] { "#C9B8A3", "#D9C2A8", "#B9C4AE", "#CDB7AE" };
            t["espresso"] = new string[] { "#5A4E42", "#4E4A3C", "#5B463C", "#46443E" };
            t["neon"] = new string[] { "#2B2640", "#3A1036", "#103A3B", "#2A2A4A" };
            t["moss"] = new string[] { "#B7C9B0", "#C9D6B4", "#A9C3B6", "#D2CDB4" };
            t["mono"] = new string[] { "#DDDDDD", "#CCCCCC", "#E6E6E6", "#BBBBBB" };
            return t;
        }

        private const string PreferenceKey = "zypher_theme";

        public static string Current { get; private set; } = "paper";

        // Raised after a new theme is applied, for screens that must redraw something by hand.
        public static event Action Changed;

        // Called once when the app starts: uses the theme saved on this device (Paper the first time).
        public static void Load()
        {
            string saved = "paper";
            try
            {
                saved = Preferences.Default.Get(PreferenceKey, "paper");
            }
            catch
            {
            }
            Apply(saved, false);
        }

        public static void Apply(string id)
        {
            Apply(id, true);
        }

        public static void Apply(string id, bool save)
        {
            if (!Palettes.ContainsKey(id))
                id = "paper";
            Current = id;

            Application app = Application.Current;

            // The parts we don't color ourselves (system pop-ups, the text cursor) follow light or dark too.
            if (id == "espresso" || id == "neon")
                app.UserAppTheme = AppTheme.Dark;
            else
                app.UserAppTheme = AppTheme.Light;

            // Copy the theme's colors into the app's resources.
            string[] colors = Palettes[id];
            for (int i = 0; i < Keys.Length; i++)
            {
                Color color = Color.FromArgb(colors[i]);
                app.Resources[Keys[i]] = color;
                app.Resources[Keys[i] + "Brush"] = new SolidColorBrush(color);
            }

            if (save)
            {
                try
                {
                    Preferences.Default.Set(PreferenceKey, id);
                }
                catch
                {
                }
            }

            if (Changed != null)
                Changed();
        }

        // The colors of any theme, for drawing the small previews in the picker.
        public static Color Preview(string id, string key)
        {
            int index = Array.IndexOf(Keys, key);
            return Color.FromArgb(Palettes[id][index]);
        }

        public static Color AvatarTint(int index)
        {
            string[] tints = AvatarTints[Current];
            return Color.FromArgb(tints[Math.Abs(index) % tints.Length]);
        }

        public static bool IsNeon
        {
            get { return Current == "neon"; }
        }

        // The current color of a key (gray if something went wrong).
        private static Color Get(string key)
        {
            Application app = Application.Current;
            if (app != null && app.Resources.ContainsKey(key))
            {
                Color color = app.Resources[key] as Color;
                if (color != null)
                    return color;
            }
            return Colors.Gray;
        }

        public static Color Bg { get { return Get("Bg"); } }
        public static Color Surface { get { return Get("Surface"); } }
        public static Color Field { get { return Get("Field"); } }
        public static Color Line { get { return Get("Line"); } }
        public static Color Text { get { return Get("Text"); } }
        public static Color Muted { get { return Get("Muted"); } }
        public static Color Faint { get { return Get("Faint"); } }
        public static Color Accent { get { return Get("Accent"); } }
        public static Color OnAccent { get { return Get("OnAccent"); } }
        public static Color Accent2 { get { return Get("Accent2"); } }
        public static Color Mine { get { return Get("Mine"); } }
        public static Color MineText { get { return Get("MineText"); } }
        public static Color Theirs { get { return Get("Theirs"); } }
        public static Color Avatar { get { return Get("Avatar"); } }
        public static Color Ok { get { return Get("Ok"); } }
        public static Color Danger { get { return Get("Danger"); } }
    }
}
