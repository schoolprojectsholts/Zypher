using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Graphics;
using Microsoft.Maui.Layouts;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // One line that somebody draws.
    public class InkStroke
    {
        public string Hex;                              // the color, like "#E0533D"
        public float Width;                             // relative to the smaller side of the chat area
        public List<PointF> Points = new List<PointF>();   // from 0 to 1 of the chat area (the same on every screen size)
        public bool Finished;
        public double LastUpdate;                       // the clock's seconds
        public double EndedAt;
    }

    // "Draw on the chat": a see-through layer over the messages. Whatever you draw with the pen shows up on the
    // other person's screen at the same time (in a group, on everybody's screen). The ink fades away by itself.
    //
    // The lines travel as encrypted DRAW messages (DrawChannel, at the bottom of this file):
    //     INK|id|colorHex|width|end|x,y;x,y;...     (the numbers are 0-1 of the chat area)
    //     INKCLEAR
    public class InkLayer
    {
        private const double StayFor = 7.0;      // seconds a finished line stays fully visible
        private const double FadeFor = 3.0;      // seconds it then takes to fade out

        // Mid-tone inks: the other person may use a light or a dark theme, so these show on both.
        private static string[] Palette = { "#E0533D", "#2F80ED", "#F2A93B", "#27AE60", "#9B51E0", "#EB5E9C", "#7F8C8D" };

        private GraphicsView view;
        private Func<string, Task> send;   // the method that sends one ink message (ChatPage gives it)
        private List<InkStroke> strokes = new List<InkStroke>();
        private Dictionary<string, InkStroke> remote = new Dictionary<string, InkStroke>();   // the lines others are drawing now
        private List<PointF> pending = new List<PointF>();   // my points that were not sent yet
        private Stopwatch clock = Stopwatch.StartNew();
        private List<Border> swatches = new List<Border>();
        private Dictionary<Button, float> sizeButtons = new Dictionary<Button, float>();
        private Action onDone;

        private IDispatcherTimer timer;
        private InkStroke current;     // the line I am drawing now (null = none)
        private string currentId;
        private int counter;
        private long lastSend;
        private string color = Palette[0];
        private float size = 0.008f;

        private double Now()
        {
            return clock.Elapsed.TotalSeconds;
        }

        // send = the method that sends one ink message to the chat (the chat page encrypts and sends it).
        public InkLayer(GraphicsView view, Func<string, Task> send)
        {
            this.view = view;
            this.send = send;
            view.Drawable = new InkDrawable(this);
            view.StartInteraction += OnTouchStart;
            view.DragInteraction += OnTouchDrag;
            view.EndInteraction += OnTouchEnd;
            view.CancelInteraction += OnTouchCancel;
        }

        // While drawing is on, the layer catches the touches (the messages can't be scrolled). Otherwise touches pass through.
        public void SetDrawing(bool on)
        {
            view.InputTransparent = !on;
            if (!on)
                FinishStroke();
        }

        // =================== THE TOOLBAR ===================

        public View BuildToolbar(Action whenDone)
        {
            onDone = whenDone;

            FlexLayout bar = new FlexLayout();
            bar.Wrap = FlexWrap.Wrap;
            bar.JustifyContent = FlexJustify.Center;
            bar.AlignItems = FlexAlignItems.Center;
            bar.Padding = new Thickness(8, 6);

            // The colors.
            foreach (string hex in Palette)
            {
                Border swatch = new Border();
                swatch.WidthRequest = 28;
                swatch.HeightRequest = 28;
                swatch.BackgroundColor = Color.FromArgb(hex);
                swatch.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(14) };
                swatch.Stroke = Theme.Line;
                swatch.StrokeThickness = 2;
                swatch.Margin = new Thickness(4);
                swatch.ClassId = hex;   // the swatch remembers its color, for the tap

                TapGestureRecognizer tap = new TapGestureRecognizer();
                tap.Tapped += OnSwatchTapped;
                swatch.GestureRecognizers.Add(tap);

                swatches.Add(swatch);
                bar.Children.Add(swatch);
            }

            // The sizes.
            AddSize(bar, "S", 0.004f);
            AddSize(bar, "M", 0.008f);
            AddSize(bar, "L", 0.016f);

            Button clear = Pill("Clear", false, OnClearClicked);
            clear.Margin = new Thickness(4);
            bar.Children.Add(clear);

            Button done = Pill("Done", true, OnDoneClicked);
            done.Margin = new Thickness(4);
            bar.Children.Add(done);

            Refresh();
            return bar;
        }

        private void AddSize(FlexLayout bar, string text, float buttonSize)
        {
            Button button = Pill(text, false, OnSizeClicked);
            button.WidthRequest = 42;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(4);
            sizeButtons[button] = buttonSize;   // the click looks up the size of its button here
            bar.Children.Add(button);
        }

        // A round button. filled = full color (Done), otherwise only an outline.
        private static Button Pill(string text, bool filled, EventHandler onClick)
        {
            Button button = new Button();
            button.Text = text;
            button.FontAttributes = FontAttributes.Bold;
            button.FontSize = 12;
            button.BackgroundColor = Colors.Transparent;
            button.CornerRadius = 18;
            button.HeightRequest = 36;
            button.Padding = new Thickness(14, 0);

            // SetDynamicResource: the button follows the theme by itself.
            button.SetDynamicResource(Button.BorderColorProperty, "Line");
            if (filled)
            {
                button.BorderWidth = 0;
                button.SetDynamicResource(Button.TextColorProperty, "OnAccent");
                button.SetDynamicResource(VisualElement.BackgroundColorProperty, "Accent");
            }
            else
            {
                button.BorderWidth = 1;
                button.SetDynamicResource(Button.TextColorProperty, "Accent");
            }
            button.Clicked += onClick;
            return button;
        }

        private void OnSwatchTapped(object sender, TappedEventArgs e)
        {
            Border swatch = (Border)sender;
            color = swatch.ClassId;
            Refresh();
        }

        private void OnSizeClicked(object sender, EventArgs e)
        {
            Button button = (Button)sender;
            size = sizeButtons[button];
            Refresh();
        }

        private async void OnClearClicked(object sender, EventArgs e)
        {
            Clear();
            await Send("INKCLEAR");
        }

        private void OnDoneClicked(object sender, EventArgs e)
        {
            if (onDone != null)
                onDone();
        }

        // The chat page calls this after the theme changes.
        public void RefreshColors()
        {
            Refresh();
        }

        // Marks the chosen color and size.
        private void Refresh()
        {
            for (int i = 0; i < swatches.Count; i++)
            {
                if (Palette[i] == color)
                {
                    swatches[i].Stroke = Theme.Text;
                    swatches[i].StrokeThickness = 3;
                }
                else
                {
                    swatches[i].Stroke = Theme.Line;
                    swatches[i].StrokeThickness = 2;
                }
            }

            foreach (KeyValuePair<Button, float> pair in sizeButtons)
            {
                bool selected = Math.Abs(pair.Value - size) < 0.0001f;
                if (selected)
                {
                    pair.Key.BackgroundColor = Theme.Accent;
                    pair.Key.TextColor = Theme.OnAccent;
                }
                else
                {
                    pair.Key.BackgroundColor = Colors.Transparent;
                    pair.Key.TextColor = Theme.Accent;
                }
            }
        }

        private void Clear()
        {
            strokes.Clear();
            remote.Clear();
            current = null;
            pending.Clear();
            view.Invalidate();
        }

        // =================== WHAT THE OTHERS DRAW ===================

        private static bool ReadFloat(string text, out float value)
        {
            // InvariantCulture: the dot is always the decimal point, on every computer.
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        public void OnRemote(string sender, string payload)
        {
            if (payload == "INKCLEAR")
            {
                Clear();
                return;
            }

            // INK|id|color|width|end|points
            string[] f = payload.Split('|', 6);
            if (f.Length < 6)
                return;
            float width;
            if (!ReadFloat(f[3], out width))
                return;
            if (f[2].Length != 7 || f[2][0] != '#')
                return;

            // Each line is known by "who|its number". The first piece of a line starts it.
            string key = sender + "|" + f[1];
            InkStroke stroke;
            if (remote.ContainsKey(key))
            {
                stroke = remote[key];
            }
            else
            {
                stroke = new InkStroke();
                stroke.Hex = f[2];
                stroke.Width = Math.Clamp(width, 0.002f, 0.05f);
                remote[key] = stroke;
                strokes.Add(stroke);
            }

            string[] pairs = f[5].Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (string pair in pairs)
            {
                string[] xy = pair.Split(',');
                float x, y;
                if (xy.Length == 2 && ReadFloat(xy[0], out x) && ReadFloat(xy[1], out y))
                    stroke.Points.Add(new PointF(Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f)));
            }

            stroke.LastUpdate = Now();
            if (f[4] == "1")
            {
                // The last piece of the line.
                stroke.Finished = true;
                stroke.EndedAt = Now();
                remote.Remove(key);
            }

            StartTimer();
            view.Invalidate();
        }

        // =================== MY OWN DRAWING ===================

        // A touch in pixels -> a point from 0 to 1 of the chat area.
        private PointF ToBoard(PointF touch)
        {
            float w = (float)view.Width;
            float h = (float)view.Height;
            if (w <= 0 || h <= 0)
                return new PointF(0, 0);
            return new PointF(Math.Clamp(touch.X / w, 0f, 1f), Math.Clamp(touch.Y / h, 0f, 1f));
        }

        private void OnTouchStart(object sender, TouchEventArgs e)
        {
            if (e.Touches.Length == 0)
                return;

            PointF p = ToBoard(e.Touches[0]);
            current = new InkStroke();
            current.Hex = color;
            current.Width = size;
            current.LastUpdate = Now();
            current.Points.Add(p);
            strokes.Add(current);
            counter++;
            currentId = counter.ToString();

            pending.Clear();
            pending.Add(p);
            lastSend = 0;
            Flush(false);
            StartTimer();
            view.Invalidate();
        }

        private void OnTouchDrag(object sender, TouchEventArgs e)
        {
            if (current == null || e.Touches.Length == 0)
                return;

            PointF p = ToBoard(e.Touches[0]);
            current.Points.Add(p);
            current.LastUpdate = Now();
            pending.Add(p);
            view.Invalidate();

            // Send the new points at most every 40 ms (25 times a second), not on every tiny move.
            if (clock.ElapsedMilliseconds - lastSend >= 40)
                Flush(false);
        }

        private void OnTouchEnd(object sender, EventArgs e)
        {
            FinishStroke();
        }

        private void OnTouchCancel(object sender, EventArgs e)
        {
            FinishStroke();
        }

        private void FinishStroke()
        {
            if (current == null)
                return;
            Flush(true);
            current.Finished = true;
            current.EndedAt = Now();
            current = null;
        }

        // Sends the points collected since the last time. The color and the width go with every message.
        private void Flush(bool end)
        {
            if (current == null)
                return;
            if (pending.Count == 0 && !end)
                return;

            StringBuilder points = new StringBuilder();
            for (int i = 0; i < pending.Count; i++)
            {
                if (i > 0)
                    points.Append(';');
                points.Append(pending[i].X.ToString("0.000", CultureInfo.InvariantCulture));
                points.Append(',');
                points.Append(pending[i].Y.ToString("0.000", CultureInfo.InvariantCulture));
            }
            pending.Clear();
            lastSend = clock.ElapsedMilliseconds;

            string endFlag = "0";
            if (end)
                endFlag = "1";

            Task sending = Send("INK|" + currentId + "|" + current.Hex + "|" +
                                current.Width.ToString("0.0000", CultureInfo.InvariantCulture) + "|" +
                                endFlag + "|" + points.ToString());
        }

        private async Task Send(string payload)
        {
            try
            {
                await send(payload);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
        }

        // =================== FADING ===================

        // A timer that runs every 50 ms while there is ink on the screen.
        private void StartTimer()
        {
            if (timer == null)
            {
                timer = view.Dispatcher.CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(50);
                timer.Tick += OnTimerTick;
            }
            if (!timer.IsRunning)
                timer.Start();
        }

        private void OnTimerTick(object sender, EventArgs e)
        {
            double now = Now();

            // Going backwards, so removing a line doesn't skip the next one.
            for (int i = strokes.Count - 1; i >= 0; i--)
            {
                InkStroke s = strokes[i];

                // A line whose last piece never came (the other phone dropped out) counts as finished.
                if (!s.Finished && now - s.LastUpdate > 3.0)
                {
                    s.Finished = true;
                    s.EndedAt = s.LastUpdate;
                }
                if (s.Finished && now - s.EndedAt > StayFor + FadeFor)
                    strokes.RemoveAt(i);
            }

            view.Invalidate();
            if (strokes.Count == 0)
                timer.Stop();
        }

        // How visible a line is: 1 = fully, 0 = gone.
        public float AlphaOf(InkStroke s)
        {
            if (!s.Finished)
                return 1f;
            double age = Now() - s.EndedAt;
            if (age <= StayFor)
                return 1f;
            return (float)Math.Max(0, 1 - (age - StayFor) / FadeFor);
        }

        // A copy of the lines, for drawing (the list may change while it is being drawn).
        public List<InkStroke> StrokesCopy()
        {
            return new List<InkStroke>(strokes);
        }
    }

    // Draws the ink. IDrawable = "something that can draw itself": the GraphicsView calls Draw when it needs to.
    public class InkDrawable : IDrawable
    {
        private InkLayer ink;

        public InkDrawable(InkLayer ink)
        {
            this.ink = ink;
        }

        public void Draw(ICanvas canvas, RectF rect)
        {
            canvas.StrokeLineCap = LineCap.Round;
            canvas.StrokeLineJoin = LineJoin.Round;
            float unit = Math.Min(rect.Width, rect.Height);

            foreach (InkStroke s in ink.StrokesCopy())
            {
                if (s.Points.Count == 0)
                    continue;

                Color color = Color.FromArgb(s.Hex).WithAlpha(ink.AlphaOf(s));
                float width = Math.Max(2f, s.Width * unit);

                // A single point is a dot.
                if (s.Points.Count == 1)
                {
                    canvas.FillColor = color;
                    canvas.FillCircle(s.Points[0].X * rect.Width, s.Points[0].Y * rect.Height, width / 2f);
                    continue;
                }

                // Otherwise a path through all the points (0-1 -> pixels).
                PathF path = new PathF();
                path.MoveTo(s.Points[0].X * rect.Width, s.Points[0].Y * rect.Height);
                for (int i = 1; i < s.Points.Count; i++)
                    path.LineTo(s.Points[i].X * rect.Width, s.Points[i].Y * rect.Height);

                canvas.StrokeColor = color;
                canvas.StrokeSize = width;
                canvas.DrawPath(path);
            }
        }
    }

    // Sends one drawing message to the other people in the chat:   DRAW|chat|ENC1:...
    // Encrypted with the chat key like every other message, so the server only passes on scrambled text,
    // and nothing is saved.
    public static class DrawChannel
    {
        public static async Task<bool> SendAsync(int conversationId, string payload)
        {
            try
            {
                // First the quick way (the key is already here); otherwise the normal way.
                string secret = ChatCrypto.EncryptTextCached(conversationId, payload);
                if (secret == null)
                    secret = await ChatCrypto.EncryptTextAsync(conversationId, payload);
                if (secret == null)
                    return false;

                await UserSession.Connection.SendLineAsync("DRAW|" + conversationId + "|" + secret);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
                return false;
            }
        }
    }
}
