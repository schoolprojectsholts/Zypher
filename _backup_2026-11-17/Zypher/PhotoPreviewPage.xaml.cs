using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using SkiaSharp;

namespace Zypher
{
    // What the user decided in the preview: the (maybe edited) photo and whether it is a view-once photo.
    public class PhotoChoice
    {
        public byte[] Jpeg;
        public bool ViewOnce;
    }

    // Shows the chosen photo before it is sent. The user can rotate it, make it black and white,
    // tick "View once", and then press SEND or CANCEL. Nothing is sent before SEND.
    public partial class PhotoPreviewPage : ContentPage
    {
        private readonly byte[] _original;
        private byte[] _current;
        private int _turns;          // quarter turns clockwise (0-3)
        private bool _blackWhite;
        private bool _finished;
        private readonly TaskCompletionSource<PhotoChoice> _result = new();

        // Opens the page and waits until the user chooses. Returns null if they cancel.
        public static async Task<PhotoChoice> ShowAsync(INavigation navigation, byte[] jpeg)
        {
            var page = new PhotoPreviewPage(jpeg);
            await navigation.PushAsync(page);
            return await page._result.Task;
        }

        public PhotoPreviewPage(byte[] jpeg)
        {
            InitializeComponent();
            _original = jpeg;
            _current = jpeg;
            ShowCurrent();
        }

        private void ShowCurrent()
        {
            byte[] bytes = _current;
            PreviewImage.Source = ImageSource.FromStream(() => new MemoryStream(bytes));
            BwButton.TextColor = _blackWhite ? Microsoft.Maui.Graphics.Color.FromArgb("#0A1020") : Microsoft.Maui.Graphics.Color.FromArgb("#6C9BFF");
            BwButton.BackgroundColor = _blackWhite ? Microsoft.Maui.Graphics.Color.FromArgb("#6C9BFF") : Microsoft.Maui.Graphics.Colors.Transparent;
        }

        // Builds the edited picture from the original every time, so the quality doesn't get worse with each click.
        private void Render()
        {
            _current = (_turns == 0 && !_blackWhite) ? _original : PhotoEdit.Render(_original, _turns, _blackWhite);
            ShowCurrent();
        }

        private void OnRotateLeftClicked(object sender, EventArgs e)
        {
            _turns = (_turns + 3) % 4;
            Render();
        }

        private void OnRotateRightClicked(object sender, EventArgs e)
        {
            _turns = (_turns + 1) % 4;
            Render();
        }

        private void OnBlackWhiteClicked(object sender, EventArgs e)
        {
            _blackWhite = !_blackWhite;
            Render();
        }

        private void OnResetClicked(object sender, EventArgs e)
        {
            _turns = 0;
            _blackWhite = false;
            Render();
        }

        private async void OnSendClicked(object sender, EventArgs e)
        {
            await FinishAsync(new PhotoChoice { Jpeg = _current, ViewOnce = OnceSwitch.IsToggled });
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            await FinishAsync(null);
        }

        private async Task FinishAsync(PhotoChoice choice)
        {
            if (_finished) return;
            _finished = true;
            _result.TrySetResult(choice);
            await Navigation.PopAsync();
        }

        // The back button (or swipe back) counts as Cancel.
        protected override void OnDisappearing()
        {
            base.OnDisappearing();
            if (!_finished)
            {
                _finished = true;
                _result.TrySetResult(null);
            }
        }
    }

    // Small picture edits with SkiaSharp (already used by the app to shrink photos).
    internal static class PhotoEdit
    {
        public static byte[] Render(byte[] jpeg, int quarterTurns, bool blackWhite)
        {
            using SKBitmap source = SKBitmap.Decode(jpeg);
            if (source == null) return jpeg;

            bool sideways = quarterTurns % 2 == 1;
            int width = sideways ? source.Height : source.Width;
            int height = sideways ? source.Width : source.Height;

            using SKSurface surface = SKSurface.Create(new SKImageInfo(width, height));
            SKCanvas canvas = surface.Canvas;
            canvas.Clear(SKColors.Black);

            // Turn the picture around its middle.
            canvas.Translate(width / 2f, height / 2f);
            canvas.RotateDegrees(90 * quarterTurns);
            canvas.Translate(-source.Width / 2f, -source.Height / 2f);

            using var paint = new SKPaint();
            if (blackWhite)
            {
                paint.ColorFilter = SKColorFilter.CreateColorMatrix(new float[]
                {
                    0.30f, 0.59f, 0.11f, 0, 0,
                    0.30f, 0.59f, 0.11f, 0, 0,
                    0.30f, 0.59f, 0.11f, 0, 0,
                    0,     0,     0,     1, 0
                });
            }
            canvas.DrawBitmap(source, 0, 0, paint);

            using SKImage image = surface.Snapshot();
            using SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 85);
            return data.ToArray();
        }
    }
}
