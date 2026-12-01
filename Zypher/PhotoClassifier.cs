using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace Zypher
{
    // The numbers of the trained model (made by ZypherTrainer, saved in document-classifier.json).
    public class DocumentModelData
    {
        public float[] FeatureMean { get; set; }
        public float[] FeatureStd { get; set; }
        public float[] Weights { get; set; }
        public float Bias { get; set; }
        public float Threshold { get; set; }
    }

    // AI on the device: "is this photo a picture of a document?"
    //
    // Two models, both inside the app (nothing is sent anywhere - the photo is checked BEFORE it is
    // encrypted, so the end-to-end encryption stays as it is):
    //   1. MobileNetV2 (mobilenetv2-12.onnx): a ready-made image model. It turns the photo into
    //      1000 numbers that describe what is in it. Run with ONNX Runtime.
    //   2. Our own model (document-classifier.json): logistic regression that ZypherTrainer trained
    //      on our pictures. It turns the 1000 numbers into a score from 0 to 1.
    // The steps here are exactly the same as in ZypherTrainer (ImageFeatures + DocumentModel),
    // otherwise the numbers would not match what the model learned.
    //
    // If anything fails (a missing file, a broken picture), the score is -1 and the app just goes on
    // as if there were no AI - sending a photo must never depend on it.
    public static class PhotoClassifier
    {
        private const int Size = 224;
        private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
        private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };

        private static InferenceSession session;
        private static string inputName;
        private static DocumentModelData model;
        private static bool loadFailed;

        // Only one thread loads the models (it happens once, the first time a photo is checked).
        private static SemaphoreSlim loadLock = new SemaphoreSlim(1, 1);

        // score >= Threshold -> "document"
        public static float Threshold
        {
            get
            {
                if (model == null)
                    return 0.5f;
                return model.Threshold;
            }
        }

        // The score (0..1) that this photo is a document, or -1 if it could not be checked.
        // Runs in the background (Task.Run), so the screen doesn't freeze.
        public static async Task<float> ScoreAsync(byte[] jpeg)
        {
            bool ready = await LoadAsync();
            if (!ready)
                return -1;
            return await Task.Run(() => Score(jpeg));
        }

        // Loads both files from the app package (Resources\Raw) the first time.
        private static async Task<bool> LoadAsync()
        {
            await loadLock.WaitAsync();
            try
            {
                if (session != null)
                    return true;
                if (loadFailed)
                    return false;

                byte[] onnx;
                using (Stream file = await FileSystem.OpenAppPackageFileAsync("mobilenetv2-12.onnx"))
                using (MemoryStream copy = new MemoryStream())
                {
                    await file.CopyToAsync(copy);
                    onnx = copy.ToArray();
                }

                string json;
                using (Stream file = await FileSystem.OpenAppPackageFileAsync("document-classifier.json"))
                using (StreamReader reader = new StreamReader(file))
                {
                    json = await reader.ReadToEndAsync();
                }

                model = JsonSerializer.Deserialize<DocumentModelData>(json);
                session = new InferenceSession(onnx);
                foreach (string name in session.InputMetadata.Keys)
                {
                    inputName = name;
                    break;
                }
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AI] Could not load the models: " + ex.Message);
                loadFailed = true;   // don't try again every time
                return false;
            }
            finally
            {
                loadLock.Release();
            }
        }

        private static float Score(byte[] jpeg)
        {
            try
            {
                float[] features = Features(jpeg);
                if (features == null || features.Length != model.Weights.Length)
                    return -1;

                // Logistic regression: z = sum(weight * standardized number) + bias, score = sigmoid(z).
                double z = model.Bias;
                for (int j = 0; j < features.Length; j++)
                {
                    float scaled = (features[j] - model.FeatureMean[j]) / model.FeatureStd[j];
                    z += model.Weights[j] * scaled;
                }
                return (float)(1.0 / (1.0 + Math.Exp(-z)));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[AI] Could not check the photo: " + ex.Message);
                return -1;
            }
        }

        // The 1000 numbers of MobileNetV2 for this photo (the same steps as ZypherTrainer.ImageFeatures).
        private static float[] Features(byte[] jpeg)
        {
            using (SKBitmap picture = SKBitmap.Decode(jpeg))
            {
                if (picture == null)
                    return null;

                SKBitmap small = picture.Resize(new SKImageInfo(Size, Size),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (small == null)
                    return null;

                using (small)
                {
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

                    List<NamedOnnxValue> inputs = new List<NamedOnnxValue>();
                    inputs.Add(NamedOnnxValue.CreateFromTensor(inputName, input));
                    using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results = session.Run(inputs))
                    {
                        foreach (DisposableNamedOnnxValue result in results)
                            return result.AsTensor<float>().ToArray();
                    }
                }
            }
            return null;
        }
    }
}
