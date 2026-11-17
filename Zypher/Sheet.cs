using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // The little pictures drawn next to the options.
    public enum SheetIcon
    {
        None, Search, Poll, Person, Group, Timer, Off, Trash, Bell, Clock, Calendar, Radio, RadioOn
    }

    // One option in the menu. Detail is an optional small grey line under the text.
    public class SheetItem
    {
        public string Text { get; }
        public SheetIcon Icon { get; }
        public bool Danger { get; }
        public string Detail { get; }

        public SheetItem(string text, SheetIcon icon, bool danger = false, string detail = null)
        {
            Text = text; Icon = icon; Danger = danger; Detail = detail;
        }
    }

    // A menu that pops up in the middle of the screen, in the colors of the chosen theme
    // (instead of the plain Windows action sheet).
    //
    //   int pick = await Sheet.ShowAsync("Title", items);   // the number of the chosen option, or -1
    //
    // How it works: the menu is not a new page. It is a layer that is put ON TOP of the page that is open
    // (a dark see-through background + a card with the options). Picking an option, or tapping
    // outside the card, removes the layer again and finishes the Task with the answer.
    public static class Sheet
    {
        private static bool _open;

        public static async Task<int> ShowAsync(string title, IList<SheetItem> items)
        {
            if (_open || items.Count == 0) return -1;

            // The page to draw on. If there is no page we can use, fall back to the normal action sheet.
            if (AppNav.Page is not ContentPage host || host.Content is not Grid layer)
            {
                Page page = AppNav.Page ?? Application.Current?.Windows.FirstOrDefault()?.Page;
                if (page == null) return -1;
                string text = await page.DisplayActionSheet(title, "Cancel", null, items.Select(i => i.Text).ToArray());
                return items.ToList().FindIndex(i => i.Text == text);
            }

            _open = true;
            var done = new TaskCompletionSource<int>();

            // ---- the dark background (tap it to close) ----
            var dim = new BoxView { Color = Colors.Black, Opacity = 0 };
            var dimTap = new TapGestureRecognizer();
            dimTap.Tapped += (s, e) => done.TrySetResult(-1);
            dim.GestureRecognizers.Add(dimTap);

            // ---- the card ----
            var list = new VerticalStackLayout { Spacing = 2 };

            var titleLabel = new Label
            {
                Text = title,
                FontSize = 15,
                FontAttributes = FontAttributes.Bold,
                LineBreakMode = LineBreakMode.TailTruncation,
                Margin = new Thickness(12, 4, 12, 8)
            };
            titleLabel.SetDynamicResource(Label.TextColorProperty, "Text");
            if (!string.IsNullOrWhiteSpace(title)) list.Children.Add(titleLabel);

            for (int i = 0; i < items.Count; i++)
            {
                int index = i;
                list.Children.Add(BuildRow(items[i], () => done.TrySetResult(index)));
            }

            // A thin line, then "Cancel".
            var line = new BoxView { HeightRequest = 1, Margin = new Thickness(8, 6) };
            line.SetDynamicResource(BoxView.ColorProperty, "Line");
            list.Children.Add(line);

            var cancel = new Label
            {
                Text = "Cancel",
                FontSize = 14,
                HorizontalTextAlignment = TextAlignment.Center,
                Padding = new Thickness(0, 8, 0, 6)
            };
            cancel.SetDynamicResource(Label.TextColorProperty, "Muted");
            var cancelTap = new TapGestureRecognizer();
            cancelTap.Tapped += (s, e) => done.TrySetResult(-1);
            cancel.GestureRecognizers.Add(cancelTap);
            list.Children.Add(cancel);

            var card = new Border
            {
                StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(18) },
                Padding = new Thickness(8, 12, 8, 6),
                WidthRequest = Math.Min(340, Math.Max(260, host.Width - 32)),
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Opacity = 0,
                Scale = 0.96,
                Shadow = new Shadow { Brush = new SolidColorBrush(Colors.Black), Opacity = 0.25f, Radius = 24, Offset = new Point(0, 8) },
                Content = new ScrollView
                {
                    Content = list,
                    MaximumHeightRequest = Math.Max(240, host.Height - 80)
                }
            };
            card.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            card.SetDynamicResource(Border.StrokeProperty, "LineBrush");

            // ---- put the layer on top of the page ----
            var overlay = new Grid { ZIndex = 1000 };
            overlay.Children.Add(dim);
            overlay.Children.Add(card);
            Grid.SetRowSpan(overlay, Math.Max(1, layer.RowDefinitions.Count));
            Grid.SetColumnSpan(overlay, Math.Max(1, layer.ColumnDefinitions.Count));
            layer.Children.Add(overlay);

            // Fade in.
            _ = dim.FadeTo(0.35, 140);
            _ = card.FadeTo(1, 140);
            _ = card.ScaleTo(1, 140, Easing.CubicOut);

            int result;
            try
            {
                result = await done.Task;

                // Fade out, then remove the layer.
                await Task.WhenAll(dim.FadeTo(0, 100), card.FadeTo(0, 100));
            }
            finally
            {
                layer.Children.Remove(overlay);
                _open = false;
            }
            return result;
        }

        // One option: [icon in a soft circle]  Text
        //                                       small detail
        private static View BuildRow(SheetItem item, Action picked)
        {
            var chip = new Border
            {
                WidthRequest = 34,
                HeightRequest = 34,
                StrokeThickness = 0,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(17) },
                VerticalOptions = LayoutOptions.Center,
                Content = new GraphicsView
                {
                    Drawable = new IconDrawable(item.Icon, item.Danger),
                    WidthRequest = 22,
                    HeightRequest = 22,
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                    InputTransparent = true
                }
            };
            chip.SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");

            var text = new Label { Text = item.Text, FontSize = 15, LineBreakMode = LineBreakMode.TailTruncation };
            text.SetDynamicResource(Label.TextColorProperty, item.Danger ? "Danger" : "Text");

            var texts = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center, Children = { text } };
            if (!string.IsNullOrEmpty(item.Detail))
            {
                var detail = new Label { Text = item.Detail, FontSize = 12 };
                detail.SetDynamicResource(Label.TextColorProperty, "Muted");
                texts.Children.Add(detail);
            }

            var row = new Grid
            {
                ColumnSpacing = 12,
                Padding = new Thickness(10, 7),
                BackgroundColor = Colors.Transparent
            };
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            row.Add(chip, 0, 0);
            row.Add(texts, 1, 0);

            // Rounded corners for the hover color.
            var holder = new Border
            {
                StrokeThickness = 0,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = new CornerRadius(12) },
                BackgroundColor = Colors.Transparent,
                Content = row
            };

            // Mouse over: the row gets the soft field color and the circle turns white-ish, so it stands out.
            var hover = new PointerGestureRecognizer();
            hover.PointerEntered += (s, e) =>
            {
                holder.SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");
                chip.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            };
            hover.PointerExited += (s, e) =>
            {
                holder.RemoveDynamicResource(VisualElement.BackgroundColorProperty);
                holder.BackgroundColor = Colors.Transparent;
                chip.SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");
            };
            holder.GestureRecognizers.Add(hover);

            var tap = new TapGestureRecognizer();
            tap.Tapped += (s, e) => picked();
            holder.GestureRecognizers.Add(tap);

            return holder;
        }

        // Draws the small icons with lines, on a 24 x 24 grid (scaled to the real size).
        private class IconDrawable : IDrawable
        {
            private readonly SheetIcon _icon;
            private readonly bool _danger;

            public IconDrawable(SheetIcon icon, bool danger)
            {
                _icon = icon;
                _danger = danger;
            }

            public void Draw(ICanvas canvas, RectF rect)
            {
                float s = Math.Min(rect.Width, rect.Height) / 24f;
                canvas.SaveState();
                canvas.Translate(rect.X + (rect.Width - 24 * s) / 2, rect.Y + (rect.Height - 24 * s) / 2);
                canvas.Scale(s, s);

                Color ink = _danger ? Theme.Danger : Theme.Accent;
                canvas.StrokeColor = ink;
                canvas.FillColor = ink;
                canvas.StrokeSize = 1.9f;
                canvas.StrokeLineCap = LineCap.Round;
                canvas.StrokeLineJoin = LineJoin.Round;

                switch (_icon)
                {
                    case SheetIcon.Search:
                        canvas.DrawCircle(10.5f, 10.5f, 6f);
                        canvas.DrawLine(15f, 15f, 20f, 20f);
                        break;

                    case SheetIcon.Poll:
                        canvas.FillRoundedRectangle(4.5f, 12f, 3.6f, 8f, 1.4f);
                        canvas.FillRoundedRectangle(10.2f, 5f, 3.6f, 15f, 1.4f);
                        canvas.FillRoundedRectangle(15.9f, 9f, 3.6f, 11f, 1.4f);
                        break;

                    case SheetIcon.Person:
                        canvas.DrawCircle(12f, 8f, 3.6f);
                        canvas.DrawPath(Shoulders(5f, 20f, 19f, 13.5f));
                        break;

                    case SheetIcon.Group:
                        canvas.DrawCircle(9f, 8.5f, 3.1f);
                        canvas.DrawPath(Shoulders(3f, 19.5f, 15f, 13.5f));
                        canvas.DrawCircle(16.5f, 7.5f, 2.6f);
                        var back = new PathF();
                        back.MoveTo(16.5f, 12.2f);
                        back.CurveTo(19.3f, 12.2f, 21f, 14.2f, 21f, 17.5f);
                        canvas.DrawPath(back);
                        break;

                    case SheetIcon.Timer:
                        canvas.DrawCircle(12f, 13.5f, 7f);
                        canvas.DrawLine(12f, 13.5f, 12f, 9.5f);
                        canvas.DrawLine(10f, 3.5f, 14f, 3.5f);
                        canvas.DrawLine(12f, 3.5f, 12f, 6.5f);
                        canvas.DrawLine(18f, 6.5f, 19.3f, 5.2f);
                        break;

                    case SheetIcon.Off:
                        canvas.DrawCircle(12f, 12f, 7.5f);
                        canvas.DrawLine(6.8f, 17.2f, 17.2f, 6.8f);
                        break;

                    case SheetIcon.Trash:
                        canvas.DrawLine(4.5f, 7f, 19.5f, 7f);
                        var handle = new PathF();
                        handle.MoveTo(9.5f, 7f); handle.LineTo(9.5f, 4.5f); handle.LineTo(14.5f, 4.5f); handle.LineTo(14.5f, 7f);
                        canvas.DrawPath(handle);
                        var body = new PathF();
                        body.MoveTo(6.5f, 7f); body.LineTo(7.5f, 19.5f); body.LineTo(16.5f, 19.5f); body.LineTo(17.5f, 7f);
                        canvas.DrawPath(body);
                        canvas.DrawLine(10.3f, 10.5f, 10.5f, 16.5f);
                        canvas.DrawLine(13.7f, 10.5f, 13.5f, 16.5f);
                        break;

                    case SheetIcon.Bell:
                        var bell = new PathF();
                        bell.MoveTo(5.5f, 17f);
                        bell.CurveTo(7f, 15.5f, 7.3f, 13.5f, 7.3f, 11f);
                        bell.CurveTo(7.3f, 7.8f, 9.4f, 5.5f, 12f, 5.5f);
                        bell.CurveTo(14.6f, 5.5f, 16.7f, 7.8f, 16.7f, 11f);
                        bell.CurveTo(16.7f, 13.5f, 17f, 15.5f, 18.5f, 17f);
                        bell.Close();
                        canvas.DrawPath(bell);
                        canvas.FillCircle(12f, 19.6f, 1.4f);
                        break;

                    case SheetIcon.Clock:
                        canvas.DrawCircle(12f, 12f, 8f);
                        canvas.DrawLine(12f, 12f, 12f, 7.5f);
                        canvas.DrawLine(12f, 12f, 15.2f, 14f);
                        break;

                    case SheetIcon.Calendar:
                        canvas.DrawRoundedRectangle(4.5f, 6f, 15f, 13.5f, 2.5f);
                        canvas.DrawLine(4.5f, 10.5f, 19.5f, 10.5f);
                        canvas.DrawLine(9f, 4f, 9f, 7.5f);
                        canvas.DrawLine(15f, 4f, 15f, 7.5f);
                        canvas.FillCircle(9f, 14.8f, 1.1f);
                        canvas.FillCircle(12f, 14.8f, 1.1f);
                        canvas.FillCircle(15f, 14.8f, 1.1f);
                        break;

                    case SheetIcon.Radio:
                        canvas.DrawCircle(12f, 12f, 6.5f);
                        break;

                    case SheetIcon.RadioOn:
                        canvas.DrawCircle(12f, 12f, 6.5f);
                        canvas.FillCircle(12f, 12f, 3.4f);
                        break;
                }

                canvas.RestoreState();
            }

            // The curved line of the shoulders under a head.
            private static PathF Shoulders(float left, float bottom, float right, float top)
            {
                float mid = (left + right) / 2;
                var p = new PathF();
                p.MoveTo(left, bottom);
                p.CurveTo(left, top + 2f, mid - 3.5f, top, mid, top);
                p.CurveTo(mid + 3.5f, top, right, top + 2f, right, bottom);
                return p;
            }
        }
    }
}
