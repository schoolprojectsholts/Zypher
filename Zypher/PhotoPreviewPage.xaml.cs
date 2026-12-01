using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;
using SkiaSharp;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // What the user decided in the preview: the (maybe edited) photo, and if it is a view-once photo.
    public class PhotoChoice
    {
        public byte[] Jpeg { get; }
        public bool ViewOnce { get; }

        public PhotoChoice(byte[] jpeg, bool viewOnce)
        {
            Jpeg = jpeg;
            ViewOnce = viewOnce;
        }
    }

    // Shows the chosen photo before it is sent. The user can turn it, make it black and white,
    // tick "View once", and then press SEND or CANCEL. Nothing is sent before SEND.
    //
    // AI: while the page is open, PhotoClassifier checks in the background if the photo is a document.
    // If it is, "View once" is turned on and a short note explains why. The user still decides.
    public partial class PhotoPreviewPage : ContentPage
    {
        private byte[] original;
        private byte[] current;
        private int turns;           // quarter turns clockwise (0-3)
        private bool blackWhite;
        private bool finished;

        // For the AI check (PhotoClassifier):
        private bool userChoseOnce;    // the user touched the View once switch: the AI must not change it
        private bool settingSwitch;    // true while WE change the switch (so it doesn't count as the user)

        // A Task that we finish ourselves when the user decides (see ShowAsync).
        private TaskCompletionSource<PhotoChoice> result = new TaskCompletionSource<PhotoChoice>();

        // Opens the page and waits until the user decides. Returns null if they cancel.
        public static async Task<PhotoChoice> ShowAsync(INavigation navigation, byte[] jpeg)
        {
            PhotoPreviewPage page = new PhotoPreviewPage(jpeg);
            await navigation.PushAsync(page);
            return await page.result.Task;
        }

        public PhotoPreviewPage(byte[] jpeg)
        {
            InitializeComponent();
            original = jpeg;
            current = jpeg;
            ShowCurrent();

            Task checking = CheckForDocumentAsync();   // runs in the background
        }

        // =================== AI: IS IT A DOCUMENT? ===================

        // Checks the ORIGINAL photo once (turning it or black & white doesn't make it another document).
        private async Task CheckForDocumentAsync()
        {
            float score = await PhotoClassifier.ScoreAsync(original);
            System.Diagnostics.Debug.WriteLine("[AI] Document score: " + score.ToString("0.00"));

            // The answer came too late (the page is closed, or the user already chose): change nothing.
            // A score of -1 means the AI could not check it: the page works as if there were no AI.
            if (finished || userChoseOnce || score < 0)
                return;

            if (score >= PhotoClassifier.Threshold)
            {
                settingSwitch = true;
                OnceSwitch.IsToggled = true;
                settingSwitch = false;
                DocumentHint.IsVisible = true;
            }
        }

        private void OnOnceToggled(object sender, ToggledEventArgs e)
        {
            if (settingSwitch)
                return;   // that was the AI, not the user
            userChoseOnce = true;
            DocumentHint.IsVisible = false;
        }

        private void ShowCurrent()
        {
            PreviewImage.Source = ChatItem.PictureFromBytes(current);
            if (blackWhite)
            {
                BwButton.TextColor = Theme.OnAccent;
                BwButton.BackgroundColor = Theme.Accent;
            }
            else
            {
                BwButton.TextColor = Theme.Accent;
                BwButton.BackgroundColor = Colors.Transparent;
            }
        }

        // Builds the edited picture from the original every time, so the quality doesn't get worse with each click.
        private void Render()
        {
            if (turns == 0 && !blackWhite)
                current = original;
            else
                current = PhotoEdit.Render(original, turns, blackWhite);
            ShowCurrent();
        }

        private void OnRotateLeftClicked(object sender, EventArgs e)
        {
            turns = (turns + 3) % 4;   // 3 turns right = 1 turn left
            Render();
        }

        private void OnRotateRightClicked(object sender, EventArgs e)
        {
            turns = (turns + 1) % 4;
            Render();
        }

        private void OnBlackWhiteClicked(object sender, EventArgs e)
        {
            blackWhite = !blackWhite;
            Render();
        }

        private void OnResetClicked(object sender, EventArgs e)
        {
            turns = 0;
            blackWhite = false;
            Render();
        }

        private async void OnSendClicked(object sender, EventArgs e)
        {
            await FinishAsync(new PhotoChoice(current, OnceSwitch.IsToggled));
        }

        private async void OnCancelClicked(object sender, EventArgs e)
        {
            await FinishAsync(null);
        }

        private async Task FinishAsync(PhotoChoice choice)
        {
            if (finished)
                return;
            finished = true;
            result.TrySetResult(choice);
            await Navigation.PopAsync();
        }

        // The back button (or swiping back) counts as Cancel.
        protected override void OnDisappearing()
        {
            base.OnDisappearing();
            if (!finished)
            {
                finished = true;
                result.TrySetResult(null);
            }
        }
    }

    // Small picture edits with SkiaSharp (a library for working with pictures).
    public static class PhotoEdit
    {
        public static byte[] Render(byte[] jpeg, int quarterTurns, bool blackWhite)
        {
            using (SKBitmap source = SKBitmap.Decode(jpeg))
            {
                if (source == null)
                    return jpeg;

                // Turned sideways (90 or 270 degrees), the width and the height swap.
                int width = source.Width;
                int height = source.Height;
                if (quarterTurns % 2 == 1)
                {
                    width = source.Height;
                    height = source.Width;
                }

                using (SKSurface surface = SKSurface.Create(new SKImageInfo(width, height)))
                using (SKPaint paint = new SKPaint())
                {
                    SKCanvas canvas = surface.Canvas;
                    canvas.Clear(SKColors.Black);

                    // Turn the picture around its middle.
                    canvas.Translate(width / 2f, height / 2f);
                    canvas.RotateDegrees(90 * quarterTurns);
                    canvas.Translate(-source.Width / 2f, -source.Height / 2f);

                    if (blackWhite)
                    {
                        // Every color becomes gray: 30% of the red + 59% of the green + 11% of the blue
                        // (the eye sees green as the brightest color).
                        float[] gray =
                        {
                            0.30f, 0.59f, 0.11f, 0, 0,
                            0.30f, 0.59f, 0.11f, 0, 0,
                            0.30f, 0.59f, 0.11f, 0, 0,
                            0,     0,     0,     1, 0
                        };
                        paint.ColorFilter = SKColorFilter.CreateColorMatrix(gray);
                    }
                    canvas.DrawBitmap(source, 0, 0, paint);

                    using (SKImage image = surface.Snapshot())
                    using (SKData data = image.Encode(SKEncodedImageFormat.Jpeg, 85))
                    {
                        return data.ToArray();
                    }
                }
            }
        }
    }
}
