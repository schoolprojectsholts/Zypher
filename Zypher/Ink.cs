using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Dispatching;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // "Draw on the chat": a see-through layer over the messages. Whatever you draw with the pen shows up on the
    // other person's screen at the same time (in a group, on everybody's screen). Ink slowly fades away by itself.
    //
    // The strokes travel as encrypted GAME messages, like everything else:
    //     INK|id|colorHex|width|end|x,y;x,y;...     (numbers are 0-1 of the chat area)
    //     INKCLEAR
    public class InkLayer
    {
        private const double StayFor = 7.0;      // seconds a finished stroke stays fully visible
        private const double FadeFor = 3.0;      // seconds it then takes to fade out

        private class Stroke
        {
            public string Hex;
            public float Width;                  // relative to the smaller side of the chat area
            public List<PointF> Points = new List<PointF>();
            public bool Finished;
            public double LastUpdate;            // clock seconds
            public double EndedAt;
        }

        private static readonly string[] Palette =
        {
            // Mid-tone inks: the other person may use a light or a dark theme, so these show on both.
            "#E0533D", "#2F80ED", "#F2A93B", "#27AE60", "#9B51E0", "#EB5E9C", "#7F8C8D"
        };

        private readonly GraphicsView _view;
        private readonly Func<string, Task> _send;
        private readonly List<Stroke> _strokes = new List<Stroke>();
        private readonly Dictionary<string, Stroke> _remote = new Dictionary<string, Stroke>();
        private readonly List<PointF> _pending = new List<PointF>();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<Border> _swatches = new List<Border>();
        private readonly Dictionary<Button, float> _sizeButtons = new Dictionary<Button, float>();

        private IDispatcherTimer _timer;
        private Stroke _current;
        private string _currentId;
        private int _counter;
        private long _lastSend;
        private string _color = Palette[0];
        private float _size = 0.008f;

        private double Now => _clock.Elapsed.TotalSeconds;

        // send: sends one ink message to the chat (the page encrypts and relays it).
        public InkLayer(GraphicsView view, Func<string, Task> send)
        {
            _view = view;
            _send = send;
            _view.Drawable = new InkDrawable(this);
            _view.StartInteraction += OnTouchStart;
            _view.DragInteraction += OnTouchDrag;
            _view.EndInteraction += (s, e) => FinishStroke();
            _view.CancelInteraction += (s, e) => FinishStroke();
        }

        // While drawing is on, the layer catches touches (the messages can't be scrolled). Otherwise touches pass through.
        public void SetDrawing(bool on)
        {
            _view.InputTransparent = !on;
            if (!on) FinishStroke();
        }

        // ---------- toolbar ----------

        public View BuildToolbar(Action onDone)
        {
            var bar = new FlexLayout
            {
                Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap,
                JustifyContent = Microsoft.Maui.Layouts.FlexJustify.Center,
                AlignItems = Microsoft.Maui.Layouts.FlexAlignItems.Center,
                Padding = new Thickness(8, 6)
            };

            foreach (string hex in Palette)
            {
                string chosen = hex;
                var swatch = new Border
                {
                    WidthRequest = 28,
                    HeightRequest = 28,
                    BackgroundColor = Color.FromArgb(hex),
                    StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(14) },
                    Stroke = Theme.Line,
                    StrokeThickness = 2,
                    Margin = new Thickness(4)
                };
                swatch.GestureRecognizers.Add(new TapGestureRecognizer
                {
                    Command = new Command(() =>
                    {
                        _color = chosen;
                        Refresh();
                    })
                });
                _swatches.Add(swatch);
                bar.Children.Add(swatch);
            }

            AddSize(bar, "S", 0.004f);
            AddSize(bar, "M", 0.008f);
            AddSize(bar, "L", 0.016f);

            Button clear = Pill("Clear", false, async (s, e) =>
            {
                Clear();
                await Send("INKCLEAR");
            });
            clear.Margin = new Thickness(4);
            bar.Children.Add(clear);

            Button done = Pill("Done", true, (s, e) => onDone());
            done.Margin = new Thickness(4);
            bar.Children.Add(done);

            Refresh();
            return bar;
        }

        private void AddSize(FlexLayout bar, string text, float size)
        {
            Button button = Pill(text, false, (s, e) =>
            {
                _size = size;
                Refresh();
            });
            button.WidthRequest = 42;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(4);
            _sizeButtons[button] = size;
            bar.Children.Add(button);
        }

        private static Button Pill(string text, bool filled, EventHandler onClick)
        {
            var button = new Button
            {
                Text = text,
                FontAttributes = FontAttributes.Bold,
                FontSize = 12,
                BackgroundColor = Colors.Transparent,
                BorderWidth = filled ? 0 : 1,
                CornerRadius = 18,
                HeightRequest = 36,
                Padding = new Thickness(14, 0)
            };
            // DynamicResource: the pill follows the theme by itself.
            button.SetDynamicResource(Button.TextColorProperty, filled ? "OnAccent" : "Accent");
            button.SetDynamicResource(Button.BorderColorProperty, "Line");
            if (filled) button.SetDynamicResource(VisualElement.BackgroundColorProperty, "Accent");
            button.Clicked += onClick;
            return button;
        }

        // The chat page calls this after the theme changes.
        public void RefreshColors() => Refresh();

        private void Refresh()
        {
            for (int i = 0; i < _swatches.Count; i++)
            {
                bool selected = Palette[i] == _color;
                _swatches[i].Stroke = selected ? Theme.Text : Theme.Line;
                _swatches[i].StrokeThickness = selected ? 3 : 2;
            }

            foreach (KeyValuePair<Button, float> pair in _sizeButtons)
            {
                bool selected = Math.Abs(pair.Value - _size) < 0.0001f;
                pair.Key.BackgroundColor = selected ? Theme.Accent : Colors.Transparent;
                pair.Key.TextColor = selected ? Theme.OnAccent : Theme.Accent;
            }
        }

        private void Clear()
        {
            _strokes.Clear();
            _remote.Clear();
            _current = null;
            _pending.Clear();
            _view.Invalidate();
        }

        // ---------- what the other people draw ----------

        public void OnRemote(string sender, string payload)
        {
            if (payload == "INKCLEAR")
            {
                Clear();
                return;
            }

            // INK|id|color|width|end|points
            string[] f = payload.Split('|', 6);
            if (f.Length < 6) return;
            if (!float.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float width)) return;
            if (f[2].Length != 7 || f[2][0] != '#') return;

            string key = sender + "|" + f[1];
            if (!_remote.TryGetValue(key, out Stroke stroke))
            {
                stroke = new Stroke { Hex = f[2], Width = Math.Clamp(width, 0.002f, 0.05f) };
                _remote[key] = stroke;
                _strokes.Add(stroke);
            }

            foreach (string pair in f[5].Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] xy = pair.Split(',');
                if (xy.Length != 2) continue;
                if (float.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
                    stroke.Points.Add(new PointF(Math.Clamp(x, 0f, 1f), Math.Clamp(y, 0f, 1f)));
            }

            stroke.LastUpdate = Now;
            if (f[4] == "1")
            {
                stroke.Finished = true;
                stroke.EndedAt = Now;
                _remote.Remove(key);
            }

            StartTimer();
            _view.Invalidate();
        }

        // ---------- my own drawing ----------

        private PointF ToBoard(PointF touch)
        {
            float w = (float)_view.Width, h = (float)_view.Height;
            if (w <= 0 || h <= 0) return new PointF(0, 0);
            return new PointF(Math.Clamp(touch.X / w, 0f, 1f), Math.Clamp(touch.Y / h, 0f, 1f));
        }

        private void OnTouchStart(object sender, TouchEventArgs e)
        {
            if (e.Touches.Length == 0) return;

            PointF p = ToBoard(e.Touches[0]);
            _current = new Stroke { Hex = _color, Width = _size, LastUpdate = Now };
            _current.Points.Add(p);
            _strokes.Add(_current);
            _currentId = (++_counter).ToString();

            _pending.Clear();
            _pending.Add(p);
            _lastSend = 0;
            Flush(false);
            StartTimer();
            _view.Invalidate();
        }

        private void OnTouchDrag(object sender, TouchEventArgs e)
        {
            if (_current == null || e.Touches.Length == 0) return;

            PointF p = ToBoard(e.Touches[0]);
            _current.Points.Add(p);
            _current.LastUpdate = Now;
            _pending.Add(p);
            _view.Invalidate();

            if (_clock.ElapsedMilliseconds - _lastSend >= 40) Flush(false);
        }

        private void FinishStroke()
        {
            if (_current == null) return;
            Flush(true);
            _current.Finished = true;
            _current.EndedAt = Now;
            _current = null;
        }

        // Sends the points collected since the last time. The colour and width go with every message.
        private void Flush(bool end)
        {
            if (_current == null) return;
            if (_pending.Count == 0 && !end) return;

            var text = new StringBuilder();
            for (int i = 0; i < _pending.Count; i++)
            {
                if (i > 0) text.Append(';');
                text.Append(_pending[i].X.ToString("0.000", CultureInfo.InvariantCulture));
                text.Append(',');
                text.Append(_pending[i].Y.ToString("0.000", CultureInfo.InvariantCulture));
            }
            _pending.Clear();
            _lastSend = _clock.ElapsedMilliseconds;

            _ = Send("INK|" + _currentId + "|" + _current.Hex + "|" +
                     _current.Width.ToString("0.0000", CultureInfo.InvariantCulture) + "|" +
                     (end ? "1" : "0") + "|" + text);
        }

        private async Task Send(string payload)
        {
            try
            {
                await _send(payload);
            }
            catch (Exception ex)
            {
                Debug.WriteLine(ex);
            }
        }

        // ---------- fading ----------

        private void StartTimer()
        {
            if (_timer == null)
            {
                _timer = _view.Dispatcher.CreateTimer();
                _timer.Interval = TimeSpan.FromMilliseconds(50);
                _timer.Tick += (s, e) => Tick();
            }
            if (!_timer.IsRunning) _timer.Start();
        }

        private void Tick()
        {
            double now = Now;

            for (int i = _strokes.Count - 1; i >= 0; i--)
            {
                Stroke s = _strokes[i];
                // A stroke whose end message never came (the other phone dropped out) counts as finished.
                if (!s.Finished && now - s.LastUpdate > 3.0)
                {
                    s.Finished = true;
                    s.EndedAt = s.LastUpdate;
                }
                if (s.Finished && now - s.EndedAt > StayFor + FadeFor)
                    _strokes.RemoveAt(i);
            }

            _view.Invalidate();
            if (_strokes.Count == 0) _timer.Stop();
        }

        private float AlphaOf(Stroke s)
        {
            if (!s.Finished) return 1f;
            double age = Now - s.EndedAt;
            if (age <= StayFor) return 1f;
            return (float)Math.Max(0, 1 - (age - StayFor) / FadeFor);
        }

        // ---------- drawing ----------

        private class InkDrawable : IDrawable
        {
            private readonly InkLayer _ink;
            public InkDrawable(InkLayer ink) { _ink = ink; }

            public void Draw(ICanvas canvas, RectF rect)
            {
                canvas.StrokeLineCap = LineCap.Round;
                canvas.StrokeLineJoin = LineJoin.Round;
                float unit = Math.Min(rect.Width, rect.Height);

                foreach (Stroke s in _ink._strokes.ToArray())
                {
                    if (s.Points.Count == 0) continue;

                    Color color = Color.FromArgb(s.Hex).WithAlpha(_ink.AlphaOf(s));
                    float width = Math.Max(2f, s.Width * unit);

                    if (s.Points.Count == 1)
                    {
                        canvas.FillColor = color;
                        canvas.FillCircle(s.Points[0].X * rect.Width, s.Points[0].Y * rect.Height, width / 2f);
                        continue;
                    }

                    var path = new PathF();
                    path.MoveTo(s.Points[0].X * rect.Width, s.Points[0].Y * rect.Height);
                    for (int i = 1; i < s.Points.Count; i++)
                        path.LineTo(s.Points[i].X * rect.Width, s.Points[i].Y * rect.Height);

                    canvas.StrokeColor = color;
                    canvas.StrokeSize = width;
                    canvas.DrawPath(path);
                }
            }
        }
    }
}
