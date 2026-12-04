using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // The little pictures drawn next to the options.
    public enum SheetIcon
    {
        None, Poll, Person, Group, Timer, Off, Trash, Bell, Clock, Calendar, Radio, RadioOn, Wifi, Lock
    }

    // One option in the menu. Detail is an optional small grey line under the text.
    public class SheetItem
    {
        public string Text { get; }
        public SheetIcon Icon { get; }
        public bool Danger { get; }      // red text (for "Delete")
        public string Detail { get; }

        public SheetItem(string text, SheetIcon icon)
        {
            Text = text;
            Icon = icon;
        }

        public SheetItem(string text, SheetIcon icon, bool danger, string detail)
        {
            Text = text;
            Icon = icon;
            Danger = danger;
            Detail = detail;
        }

        public SheetItem(string text, SheetIcon icon, bool danger)
        {
            Text = text;
            Icon = icon;
            Danger = danger;
        }
    }

    // Pop-ups that appear in the middle of the screen, in the colors of the chosen theme
    // (instead of the plain Windows pop-ups).
    //
    //   int pick = await Sheet.ShowAsync("Title", items);                  // the number of the chosen option, or -1
    //   string text = await Sheet.AskAsync("New poll", "What do you want to ask?", "Next", "...", 120);   // null = cancelled
    //
    // How it works: a pop-up is not a new page. It is a layer put ON TOP of the page that is open
    // (a dark see-through background + a card). Answering, or tapping outside the card,
    // removes the layer again and finishes the Task with the answer.
    //
    //   SheetCard<T> (abstract)   the dark layer, the card, fading in and out, the answer of type T
    //     |-- MenuCard            a list of options with icons      -> int (which option)
    //     |-- AskCard             a question with a text box        -> string (what was typed)
    //
    // <T> is a generic type, like in List<T>: SheetCard<int> answers with an int, SheetCard<string> with a string.
    public static class Sheet
    {
        private static bool open;   // only one pop-up at a time

        public static async Task<int> ShowAsync(string title, IList<SheetItem> items)
        {
            if (items.Count == 0)
                return -1;
            if (open)
                return -1;

            open = true;
            try
            {
                MenuCard card = new MenuCard(title, items);
                return await card.ShowAsync();
            }
            finally
            {
                open = false;
            }
        }

        public static async Task<string> AskAsync(string title, string message, string accept, string placeholder, int maxLength)
        {
            if (open)
                return null;

            open = true;
            try
            {
                AskCard card = new AskCard(title, message, accept, placeholder, maxLength);
                return await card.ShowAsync();
            }
            finally
            {
                open = false;
            }
        }
    }

    // =================== THE BASE CLASS ===================
    public abstract class SheetCard<T>
    {
        // A Task that we finish ourselves (with the answer) when the user chooses.
        // Private: the subclasses finish it only through Finish() and Cancel().
        private TaskCompletionSource<T> done = new TaskCompletionSource<T>();

        protected SheetCard(string title)
        {
            if (title == null)
                title = "";
            Title = title;
        }

        protected string Title { get; }

        // The answer when the pop-up is closed without choosing (-1 for a menu, null for a question).
        public abstract T CancelValue { get; }

        // What is on the card. Every kind of card must build its own (abstract).
        protected abstract View BuildContent();

        // When there is no page to draw on: the plain Windows pop-up that does the same job.
        protected abstract Task<T> ShowPlainAsync(Page page);

        // Called after the card has faded in. By default nothing; AskCard puts the cursor in the text box.
        protected virtual void OnShown()
        {
        }

        protected void Finish(T answer)
        {
            done.TrySetResult(answer);
        }

        protected void Cancel()
        {
            done.TrySetResult(CancelValue);
        }

        private void OnDimTapped(object sender, TappedEventArgs e)
        {
            Cancel();
        }

        // The same steps for every card.
        public async Task<T> ShowAsync()
        {
            // We can draw on the open page if its content is a Grid (then a layer can be put on top of it).
            ContentPage host = AppNav.Page as ContentPage;
            Grid layer = null;
            if (host != null)
                layer = host.Content as Grid;

            if (layer == null)
            {
                Page page = AppNav.Page;
                if (page == null && Application.Current != null && Application.Current.Windows.Count > 0)
                    page = Application.Current.Windows[0].Page;
                if (page == null)
                    return CancelValue;
                return await ShowPlainAsync(page);
            }

            // The dark background (tap it to close).
            BoxView dim = new BoxView();
            dim.Color = Colors.Black;
            dim.Opacity = 0;
            TapGestureRecognizer dimTap = new TapGestureRecognizer();
            dimTap.Tapped += OnDimTapped;
            dim.GestureRecognizers.Add(dimTap);

            // The card itself. BuildContent() runs the version of the real card (menu or question).
            ScrollView scroll = new ScrollView();
            scroll.Content = BuildContent();
            scroll.MaximumHeightRequest = Math.Max(240, host.Height - 80);

            Shadow shadow = new Shadow();
            shadow.Brush = new SolidColorBrush(Colors.Black);
            shadow.Opacity = 0.25f;
            shadow.Radius = 24;
            shadow.Offset = new Point(0, 8);

            Border card = new Border();
            card.StrokeThickness = 1;
            card.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(18) };
            card.Padding = new Thickness(8, 12, 8, 6);
            card.WidthRequest = Math.Min(360, Math.Max(260, host.Width - 32));
            card.HorizontalOptions = LayoutOptions.Center;
            card.VerticalOptions = LayoutOptions.Center;
            card.Opacity = 0;
            card.Scale = 0.96;
            card.Shadow = shadow;
            card.Content = scroll;
            card.SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
            card.SetDynamicResource(Border.StrokeProperty, "LineBrush");

            // Put the layer on top of the page (ZIndex 1000 = above everything).
            Grid overlay = new Grid();
            overlay.ZIndex = 1000;
            overlay.Children.Add(dim);
            overlay.Children.Add(card);
            Grid.SetRowSpan(overlay, Math.Max(1, layer.RowDefinitions.Count));
            Grid.SetColumnSpan(overlay, Math.Max(1, layer.ColumnDefinitions.Count));
            layer.Children.Add(overlay);

            // Fade in (the three animations run together).
            Task dimIn = dim.FadeTo(0.35, 140);
            Task cardIn = card.FadeTo(1, 140);
            await card.ScaleTo(1, 140, Easing.CubicOut);
            OnShown();

            try
            {
                T answer = await done.Task;   // waits here until Finish() or Cancel()
                await Task.WhenAll(dim.FadeTo(0, 100), card.FadeTo(0, 100));   // fade out
                return answer;
            }
            finally
            {
                layer.Children.Remove(overlay);
            }
        }

        // The bold title at the top of a card. protected: for the subclasses only.
        protected static Label TitleLabel(string title)
        {
            Label label = new Label();
            label.Text = title;
            label.FontSize = 15;
            label.FontAttributes = FontAttributes.Bold;
            label.LineBreakMode = LineBreakMode.TailTruncation;
            label.Margin = new Thickness(12, 4, 12, 8);
            label.SetDynamicResource(Label.TextColorProperty, "Text");
            return label;
        }
    }

    // =================== A QUESTION WITH A TEXT BOX ===================
    public class AskCard : SheetCard<string>
    {
        private string message;
        private string accept;
        private string placeholder;
        private int maxLength;
        private Entry box;

        public AskCard(string title, string message, string accept, string placeholder, int maxLength) : base(title)
        {
            if (message == null)
                message = "";
            if (string.IsNullOrEmpty(accept))
                accept = "OK";
            this.message = message;
            this.accept = accept;
            this.placeholder = placeholder;
            this.maxLength = Math.Clamp(maxLength, 1, 1000);
        }

        public override string CancelValue
        {
            get { return null; }
        }

        protected override Task<string> ShowPlainAsync(Page page)
        {
            return page.DisplayPromptAsync(Title, message, accept, "Cancel", placeholder, maxLength);
        }

        protected override void OnShown()
        {
            if (box != null)
                box.Focus();
        }

        private string TypedText()
        {
            if (box.Text == null)
                return "";
            return box.Text;
        }

        private void OnOkClicked(object sender, EventArgs e)
        {
            Finish(TypedText());
        }

        private void OnCancelClicked(object sender, EventArgs e)
        {
            Cancel();
        }

        protected override View BuildContent()
        {
            VerticalStackLayout body = new VerticalStackLayout();
            body.Spacing = 10;
            body.Padding = new Thickness(6, 0, 6, 4);
            body.Children.Add(TitleLabel(Title));

            Label text = new Label();
            text.Text = message;
            text.FontSize = 14;
            text.Margin = new Thickness(12, -6, 12, 0);
            text.SetDynamicResource(Label.TextColorProperty, "Muted");
            body.Children.Add(text);

            // The text box (Enter = OK).
            box = new Entry();
            box.Placeholder = placeholder;
            box.MaxLength = maxLength;
            box.FontSize = 15;
            box.BackgroundColor = Colors.Transparent;
            box.SetDynamicResource(Entry.TextColorProperty, "Text");
            box.SetDynamicResource(Entry.PlaceholderColorProperty, "Faint");
            box.Completed += OnOkClicked;

            Border frame = new Border();
            frame.StrokeThickness = 1;
            frame.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) };
            frame.Padding = new Thickness(12, 0);
            frame.Margin = new Thickness(6, 0);
            frame.Content = box;
            frame.SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");
            frame.SetDynamicResource(Border.StrokeProperty, "LineBrush");
            body.Children.Add(frame);

            // The two buttons.
            Button cancel = new Button();
            cancel.Text = "Cancel";
            cancel.BackgroundColor = Colors.Transparent;
            cancel.CornerRadius = 12;
            cancel.HeightRequest = 40;
            cancel.SetDynamicResource(Button.TextColorProperty, "Muted");
            cancel.Clicked += OnCancelClicked;

            Button ok = new Button();
            ok.Text = accept;
            ok.CornerRadius = 12;
            ok.HeightRequest = 40;
            ok.Padding = new Thickness(18, 0);
            ok.SetDynamicResource(VisualElement.BackgroundColorProperty, "Accent");
            ok.SetDynamicResource(Button.TextColorProperty, "OnAccent");
            ok.Clicked += OnOkClicked;

            HorizontalStackLayout buttons = new HorizontalStackLayout();
            buttons.Spacing = 8;
            buttons.HorizontalOptions = LayoutOptions.End;
            buttons.Margin = new Thickness(6, 4, 6, 0);
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            body.Children.Add(buttons);
            return body;
        }
    }

    // =================== A LIST OF OPTIONS ===================
    public class MenuCard : SheetCard<int>
    {
        private List<SheetItem> items;

        public MenuCard(string title, IList<SheetItem> items) : base(title)
        {
            if (items == null || items.Count == 0)
                throw new ArgumentException("A menu needs at least one option");
            this.items = new List<SheetItem>(items);   // a copy, so the caller can't change the menu while it is open
        }

        public override int CancelValue
        {
            get { return -1; }
        }

        protected override async Task<int> ShowPlainAsync(Page page)
        {
            string[] texts = new string[items.Count];
            for (int i = 0; i < items.Count; i++)
                texts[i] = items[i].Text;

            string chosen = await page.DisplayActionSheet(Title, "Cancel", null, texts);
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Text == chosen)
                    return i;
            }
            return -1;
        }

        protected override View BuildContent()
        {
            VerticalStackLayout list = new VerticalStackLayout();
            list.Spacing = 2;
            if (!string.IsNullOrWhiteSpace(Title))
                list.Children.Add(TitleLabel(Title));

            for (int i = 0; i < items.Count; i++)
                list.Children.Add(BuildRow(items[i], i));

            // A thin line, then "Cancel".
            BoxView line = new BoxView();
            line.HeightRequest = 1;
            line.Margin = new Thickness(8, 6);
            line.SetDynamicResource(BoxView.ColorProperty, "Line");
            list.Children.Add(line);

            Label cancel = new Label();
            cancel.Text = "Cancel";
            cancel.FontSize = 14;
            cancel.HorizontalTextAlignment = TextAlignment.Center;
            cancel.Padding = new Thickness(0, 8, 0, 6);
            cancel.SetDynamicResource(Label.TextColorProperty, "Muted");
            TapGestureRecognizer cancelTap = new TapGestureRecognizer();
            cancelTap.Tapped += OnCancelTapped;
            cancel.GestureRecognizers.Add(cancelTap);
            list.Children.Add(cancel);
            return list;
        }

        // One option:  [icon in a soft circle]  Text
        //                                        small detail
        private View BuildRow(SheetItem item, int index)
        {
            GraphicsView icon = new GraphicsView();
            icon.Drawable = new IconDrawable(item.Icon, item.Danger);
            icon.WidthRequest = 22;
            icon.HeightRequest = 22;
            icon.HorizontalOptions = LayoutOptions.Center;
            icon.VerticalOptions = LayoutOptions.Center;
            icon.InputTransparent = true;

            Border chip = new Border();
            chip.WidthRequest = 34;
            chip.HeightRequest = 34;
            chip.StrokeThickness = 0;
            chip.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(17) };
            chip.VerticalOptions = LayoutOptions.Center;
            chip.Content = icon;
            chip.SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");

            Label text = new Label();
            text.Text = item.Text;
            text.FontSize = 15;
            text.LineBreakMode = LineBreakMode.TailTruncation;
            if (item.Danger)
                text.SetDynamicResource(Label.TextColorProperty, "Danger");
            else
                text.SetDynamicResource(Label.TextColorProperty, "Text");

            VerticalStackLayout texts = new VerticalStackLayout();
            texts.Spacing = 1;
            texts.VerticalOptions = LayoutOptions.Center;
            texts.Children.Add(text);
            if (!string.IsNullOrEmpty(item.Detail))
            {
                Label detail = new Label();
                detail.Text = item.Detail;
                detail.FontSize = 12;
                detail.SetDynamicResource(Label.TextColorProperty, "Muted");
                texts.Children.Add(detail);
            }

            Grid row = new Grid();
            row.ColumnSpacing = 12;
            row.Padding = new Thickness(10, 7);
            row.BackgroundColor = Colors.Transparent;
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            row.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            row.Add(chip, 0, 0);
            row.Add(texts, 1, 0);

            // A Border around the row, so the hover color has rounded corners.
            Border holder = new Border();
            holder.StrokeThickness = 0;
            holder.StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) };
            holder.BackgroundColor = Colors.Transparent;
            holder.Content = row;
            holder.ClassId = index.ToString();   // the row remembers its number, for the click

            // Mouse over: the row gets the soft field color and the circle gets lighter, so it stands out.
            PointerGestureRecognizer hover = new PointerGestureRecognizer();
            hover.PointerEntered += OnRowPointerEntered;
            hover.PointerExited += OnRowPointerExited;
            holder.GestureRecognizers.Add(hover);

            TapGestureRecognizer tap = new TapGestureRecognizer();
            tap.Tapped += OnRowTapped;
            holder.GestureRecognizers.Add(tap);

            return holder;
        }

        // The circle with the icon inside a row (the first thing in the row's Grid).
        private static Border ChipOf(Border holder)
        {
            Grid row = (Grid)holder.Content;
            return (Border)row.Children[0];
        }

        private void OnRowPointerEntered(object sender, PointerEventArgs e)
        {
            Border holder = (Border)sender;
            holder.SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");
            ChipOf(holder).SetDynamicResource(VisualElement.BackgroundColorProperty, "Surface");
        }

        private void OnRowPointerExited(object sender, PointerEventArgs e)
        {
            Border holder = (Border)sender;
            holder.RemoveDynamicResource(VisualElement.BackgroundColorProperty);
            holder.BackgroundColor = Colors.Transparent;
            ChipOf(holder).SetDynamicResource(VisualElement.BackgroundColorProperty, "Field");
        }

        private void OnRowTapped(object sender, TappedEventArgs e)
        {
            Border holder = (Border)sender;
            Finish(int.Parse(holder.ClassId));   // the answer = the number of the row
        }

        private void OnCancelTapped(object sender, TappedEventArgs e)
        {
            Cancel();
        }
    }

    // Draws the small icons with lines, on a 24 x 24 grid (scaled to the real size).
    public class IconDrawable : IDrawable
    {
        private SheetIcon icon;
        private bool danger;

        public IconDrawable(SheetIcon icon, bool danger)
        {
            this.icon = icon;
            this.danger = danger;
        }

        public void Draw(ICanvas canvas, RectF rect)
        {
            float s = Math.Min(rect.Width, rect.Height) / 24f;
            canvas.SaveState();
            canvas.Translate(rect.X + (rect.Width - 24 * s) / 2, rect.Y + (rect.Height - 24 * s) / 2);
            canvas.Scale(s, s);

            Color ink = Theme.Accent;
            if (danger)
                ink = Theme.Danger;
            canvas.StrokeColor = ink;
            canvas.FillColor = ink;
            canvas.StrokeSize = 1.9f;
            canvas.StrokeLineCap = LineCap.Round;
            canvas.StrokeLineJoin = LineJoin.Round;

            switch (icon)
            {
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
                    PathF back = new PathF();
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
                    PathF handle = new PathF();
                    handle.MoveTo(9.5f, 7f); handle.LineTo(9.5f, 4.5f); handle.LineTo(14.5f, 4.5f); handle.LineTo(14.5f, 7f);
                    canvas.DrawPath(handle);
                    PathF body = new PathF();
                    body.MoveTo(6.5f, 7f); body.LineTo(7.5f, 19.5f); body.LineTo(16.5f, 19.5f); body.LineTo(17.5f, 7f);
                    canvas.DrawPath(body);
                    canvas.DrawLine(10.3f, 10.5f, 10.5f, 16.5f);
                    canvas.DrawLine(13.7f, 10.5f, 13.5f, 16.5f);
                    break;

                case SheetIcon.Bell:
                    PathF bell = new PathF();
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

                case SheetIcon.Wifi:
                    PathF outer = new PathF();
                    outer.MoveTo(4f, 10.5f);
                    outer.QuadTo(12f, 2.5f, 20f, 10.5f);
                    canvas.DrawPath(outer);
                    PathF inner = new PathF();
                    inner.MoveTo(7.8f, 14.2f);
                    inner.QuadTo(12f, 9.8f, 16.2f, 14.2f);
                    canvas.DrawPath(inner);
                    canvas.FillCircle(12f, 18.5f, 1.6f);
                    break;

                case SheetIcon.Lock:
                    canvas.DrawRoundedRectangle(5.5f, 11f, 13f, 9.5f, 2f);
                    PathF shackle = new PathF();
                    shackle.MoveTo(8.5f, 11f);
                    shackle.LineTo(8.5f, 8f);
                    shackle.CurveTo(8.5f, 5.6f, 10f, 4f, 12f, 4f);
                    shackle.CurveTo(14f, 4f, 15.5f, 5.6f, 15.5f, 8f);
                    shackle.LineTo(15.5f, 11f);
                    canvas.DrawPath(shackle);
                    canvas.FillCircle(12f, 15.7f, 1.4f);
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
            PathF p = new PathF();
            p.MoveTo(left, bottom);
            p.CurveTo(left, top + 2f, mid - 3.5f, top, mid, top);
            p.CurveTo(mid + 3.5f, top, right, top + 2f, right, bottom);
            return p;
        }
    }
}
