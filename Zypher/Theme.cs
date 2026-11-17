using System;
using System.Collections.Generic;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // The app's color themes.
    //
    // Every color the app uses has a name (a "key"): Bg, Surface, Text, Accent...
    // A theme is just a table: key -> color. Apply() copies the chosen table into the app's resources.
    //
    // XAML pages use the keys with {DynamicResource Accent} instead of a fixed "#B4643A".
    // "Dynamic" means: when the resource changes, every control that uses it updates by itself,
    // so switching the theme recolors the open screens right away.
    // Some properties (Border.Stroke, shapes' Fill/Stroke) take a Brush instead of a Color,
    // so each key also exists as "<key>Brush" (e.g. LineBrush).
    //
    // Code that draws by hand (the chat background, the drawing toolbar) asks for the color while drawing: Theme.Accent.
    public static class Theme
    {
        public class Option
        {
            public string Id { get; init; } = "";
            public string Name { get; init; } = "";
            public string Description { get; init; } = "";
        }

        public static readonly Option[] All =
        {
            new Option { Id = "paper",    Name = "Paper",    Description = "Warm cream and clay (light)" },
            new Option { Id = "espresso", Name = "Espresso", Description = "Dark roast and clay (dark)" },
            new Option { Id = "neon",     Name = "Neon",     Description = "Night with pink and cyan glow" },
            new Option { Id = "moss",     Name = "Moss",     Description = "Soft greens (light)" },
            new Option { Id = "mono",     Name = "Mono",     Description = "Black and white, nothing else" },
        };

        // Order of the colors in every row below.
        private static readonly string[] Keys =
        {
            "Bg", "Surface", "Field", "Line", "Text", "Muted", "Faint",
            "Accent", "OnAccent", "Accent2", "Mine", "MineText", "Theirs", "Avatar", "Ok", "Danger"
        };

        private static readonly Dictionary<string, string[]> Palettes = new()
        {
            //              Bg         Surface    Field      Line       Text       Muted      Faint
            //              Accent     OnAccent   Accent2    Mine       MineText   Theirs     Avatar     Ok         Danger
            ["paper"] = new[] { "#F6F1E9", "#FFFDF8", "#EFE8DD", "#DDD3C4", "#2A2520", "#6F665B", "#9A9084",
                                "#B4643A", "#FFFDF8", "#5E8A5C", "#E9D5C2", "#2A2520", "#FFFDF8", "#C9B8A3", "#5E8A5C", "#B5473A" },
            ["espresso"] = new[] { "#1C1A17", "#26231F", "#2E2A25", "#3A352F", "#ECE6DC", "#A69C8E", "#7A7166",
                                "#D08C60", "#1C1A17", "#8DB38B", "#4A3A2E", "#F3EADF", "#2E2A25", "#5A4E42", "#8DB38B", "#E07A6B" },
            ["neon"] = new[]  { "#0B0A12", "#13111D", "#1A1727", "#2B2640", "#F4F1FF", "#A79FC4", "#6F6890",
                                "#FF3EA5", "#0B0A12", "#2DE2E6", "#3A1036", "#FFE3F3", "#1A1727", "#2B2640", "#2DE2E6", "#FF5C5C" },
            ["moss"] = new[]  { "#EEF2EA", "#FBFCF8", "#E2E9DC", "#CCD8C3", "#1E2A1F", "#5B6B5C", "#8A998A",
                                "#3F7D4E", "#FBFCF8", "#B4643A", "#D3E4CF", "#1E2A1F", "#FBFCF8", "#B7C9B0", "#3F7D4E", "#B5473A" },
            ["mono"] = new[]  { "#FFFFFF", "#FFFFFF", "#F2F2F2", "#D9D9D9", "#111111", "#555555", "#8C8C8C",
                                "#111111", "#FFFFFF", "#8C8C8C", "#111111", "#FFFFFF", "#F2F2F2", "#DDDDDD", "#111111", "#B00020" },
        };

        // A few soft tints per theme for the round pictures of people who have no photo.
        private static readonly Dictionary<string, string[]> AvatarTints = new()
        {
            ["paper"] = new[] { "#C9B8A3", "#D9C2A8", "#B9C4AE", "#CDB7AE" },
            ["espresso"] = new[] { "#5A4E42", "#4E4A3C", "#5B463C", "#46443E" },
            ["neon"] = new[] { "#2B2640", "#3A1036", "#103A3B", "#2A2A4A" },
            ["moss"] = new[] { "#B7C9B0", "#C9D6B4", "#A9C3B6", "#D2CDB4" },
            ["mono"] = new[] { "#DDDDDD", "#CCCCCC", "#E6E6E6", "#BBBBBB" },
        };

        private const string PreferenceKey = "zypher_theme";

        public static string Current { get; private set; } = "paper";

        // Raised after a new theme is applied, for screens that must redraw something by hand.
        public static event Action? Changed;

        // Called once when the app starts: uses the theme saved on this device (Paper the first time).
        public static void Load()
        {
            string saved = "paper";
            try { saved = Preferences.Default.Get(PreferenceKey, "paper"); } catch { }
            Apply(saved, save: false);
        }

        public static void Apply(string id, bool save = true)
        {
            if (!Palettes.ContainsKey(id)) id = "paper";
            Current = id;

            Application app = Application.Current!;
            // Native parts we don't color ourselves (pop-up dialogs, text cursors) follow light or dark too.
            app.UserAppTheme = id == "espresso" || id == "neon" ? AppTheme.Dark : AppTheme.Light;

            ResourceDictionary resources = app.Resources;
            string[] colors = Palettes[id];
            for (int i = 0; i < Keys.Length; i++)
            {
                Color color = Color.FromArgb(colors[i]);
                resources[Keys[i]] = color;
                resources[Keys[i] + "Brush"] = new SolidColorBrush(color);
            }

            if (save)
            {
                try { Preferences.Default.Set(PreferenceKey, id); } catch { }
            }
            Changed?.Invoke();
        }

        // The colors of any theme, for drawing the small previews in the picker.
        public static Color Preview(string id, string key) =>
            Color.FromArgb(Palettes[id][Array.IndexOf(Keys, key)]);

        public static Color AvatarTint(int index)
        {
            string[] tints = AvatarTints[Current];
            return Color.FromArgb(tints[Math.Abs(index) % tints.Length]);
        }

        public static bool IsNeon => Current == "neon";

        private static Color Get(string key)
        {
            Application? app = Application.Current;
            if (app != null && app.Resources.TryGetValue(key, out object? value) && value is Color color)
                return color;
            return Colors.Gray;
        }

        public static Color Bg => Get("Bg");
        public static Color Surface => Get("Surface");
        public static Color Field => Get("Field");
        public static Color Line => Get("Line");
        public static Color Text => Get("Text");
        public static Color Muted => Get("Muted");
        public static Color Faint => Get("Faint");
        public static Color Accent => Get("Accent");
        public static Color OnAccent => Get("OnAccent");
        public static Color Accent2 => Get("Accent2");
        public static Color Mine => Get("Mine");
        public static Color MineText => Get("MineText");
        public static Color Theirs => Get("Theirs");
        public static Color Avatar => Get("Avatar");
        public static Color Ok => Get("Ok");
        public static Color Danger => Get("Danger");
    }
}
