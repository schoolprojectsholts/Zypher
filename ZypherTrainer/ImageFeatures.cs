using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace ZypherTrainer
{
    // Turns a picture into 1000 numbers that describe what is in it ("features").
    //
    // We don't teach a model to SEE from zero (that needs millions of pictures). We use MobileNetV2,
    // a small model that was already trained by others on 1.2 million pictures (ImageNet).
    // Its 1000 output numbers say how much the picture looks like each of 1000 things
    // (a book jacket, a menu, an envelope, a beach, a dog...). Our own small model then learns
    // which of those numbers mean "document". Using a trained model as a starting point like this
    // is called TRANSFER LEARNING.
    //
    // The app does exactly the same steps (PhotoClassifier), so the numbers match.
    public class ImageFeatures : IDisposable
    {
        public const int Size = 224;   // MobileNetV2 looks at 224 x 224 pixels

        // How ImageNet models expect the colors: (value - mean) / std, per color (red, green, blue).
        private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
        private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };

        private InferenceSession session;   // ONNX Runtime: runs the .onnx model file
        private string inputName;

        public ImageFeatures(string modelPath)
        {
            session = new InferenceSession(modelPath);

            // The model file says what its input is called.
            foreach (string name in session.InputMetadata.Keys)
            {
                inputName = name;
                break;
            }
        }

        // The 1000 numbers for one picture file, or null if the file is not a picture.
        public float[] FromFile(string path)
        {
            using (SKBitmap picture = LoadUpright(path))
            {
                if (picture == null)
                    return null;
                return FromBitmap(picture);
            }
        }

        public float[] FromBitmap(SKBitmap picture)
        {
            // 1. Shrink to 224 x 224 (the whole picture, squeezed if it is not square).
            SKBitmap small = picture.Resize(new SKImageInfo(Size, Size),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            if (small == null)
                return null;
            using (small)
            {
                // 2. Into a "tensor": [1 picture, 3 colors, 224 rows, 224 columns], colors as 0..1 then normalized.
                DenseTensor<float> input = new DenseTensor<float>(new int[] { 1, 3, Size, Size });
                for (int y = 0; y < Size; y++)
                {
                    for (int x = 0; x < Size; x++)
                    {
                        SKColor c = small.GetPixel(x, y);
                        input[0, 0, y, x] = (c.Red / 255f - Mean[0]) / Std[0];
                        input[0, 1, y, x] = (c.Green / 255f - Mean[1]) / Std[1];
                        input[0, 2, y, x] = (c.Blue / 255f - Mean[2]) / Std[2];
                    }
                }

                // 3. Run the model.
                List<NamedOnnxValue> inputs = new List<NamedOnnxValue>();
                inputs.Add(NamedOnnxValue.CreateFromTensor(inputName, input));
                using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs))
                {
                    foreach (DisposableNamedOnnxValue result in results)
                        return result.AsTensor<float>().ToArray();   // the first (and only) output
                }
            }
            return null;
        }

        // Opens a picture and turns it the right way up (phones save "which way is up" inside the file).
        public static SKBitmap LoadUpright(string path)
        {
            try
            {
                using (SKCodec codec = SKCodec.Create(path))
                {
                    if (codec == null)
                        return null;
                    SKEncodedOrigin origin = codec.EncodedOrigin;
                    using (SKBitmap decoded = SKBitmap.Decode(codec))
                    {
                        if (decoded == null)
                            return null;
                        if (origin == SKEncodedOrigin.BottomRight)
                            return Rotate(decoded, 180);
                        if (origin == SKEncodedOrigin.RightTop)
                            return Rotate(decoded, 90);
                        if (origin == SKEncodedOrigin.LeftBottom)
                            return Rotate(decoded, 270);
                        return decoded.Copy();
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static SKBitmap Rotate(SKBitmap source, int degrees)
        {
            bool sideways = degrees == 90 || degrees == 270;
            int w = source.Width;
            int h = source.Height;
            if (sideways)
            {
                w = source.Height;
                h = source.Width;
            }

            SKBitmap rotated = new SKBitmap(w, h);
            using (SKCanvas canvas = new SKCanvas(rotated))
            {
                canvas.Translate(w / 2f, h / 2f);
                canvas.RotateDegrees(degrees);
                canvas.Translate(-source.Width / 2f, -source.Height / 2f);
                canvas.DrawBitmap(source, 0, 0);
            }
            return rotated;
        }

        public void Dispose()
        {
            if (session != null)
                session.Dispose();
            session = null;
        }
    }
}
