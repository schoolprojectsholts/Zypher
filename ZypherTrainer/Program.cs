using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ZypherTrainer
{
    // Trains the "is this photo a document?" model for Zypher, and checks how good it is.
    //
    // Folders (outside the Git repo - the pictures are not uploaded):
    //     C:\Users\<you>\ZypherAI\mobilenetv2-12.onnx     the ready-made image model (downloaded once)
    //     C:\Users\<you>\ZypherAI\data\document\           pictures of documents (made up - no real IDs!)
    //                                                     (files named synthetic_... were made by a computer program,
    //                                                      not photographed: they are only used for LEARNING, never
    //                                                      for the test, so the test measures real photos only)
    //     C:\Users\<you>\ZypherAI\data\photo\              regular pictures
    // Result:
    //     C:\Users\<you>\ZypherAI\document-classifier.json  our trained model (later copied into the app)
    //
    // Steps: 1. read the pictures  2. split them into three groups, for each kind separately:
    //             60% TRAIN       - the model learns from these
    //             20% VALIDATION  - used to choose the threshold (never learned from)
    //             20% TEST        - used ONLY for the final result (never learned from, never used for any choice),
    //                               so the result is honest: nothing was tuned to fit these pictures
    //        3. 1000 numbers per picture (MobileNetV2)  4. train  5. choose the threshold on validation
    //        6. the final result on test: confusion matrix, precision, recall  7. save the model
    internal class Program
    {
        private const int Epochs = 500;
        private const float LearningRate = 0.05f;
        private const float L2 = 0.01f;
        private const double TestShare = 0.2;         // 20% of each kind is kept aside for the final test
        private const double ValidationShare = 0.2;   // 20% of each kind for choosing the threshold
        private const int Seed = 42;            // the same "random" split every run, so results can be compared

        private static int Main(string[] args)
        {
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ZypherAI");
            string modelPath = Path.Combine(home, "mobilenetv2-12.onnx");
            string dataFolder = Path.Combine(home, "data");
            string outputPath = Path.Combine(home, "document-classifier.json");

            if (!File.Exists(modelPath))
            {
                Console.WriteLine("Missing the image model: " + modelPath);
                return 1;
            }

            // 1. The pictures.
            List<string> documents = PicturesIn(Path.Combine(dataFolder, "document"));
            List<string> photos = PicturesIn(Path.Combine(dataFolder, "photo"));
            Console.WriteLine("Found " + documents.Count + " documents and " + photos.Count + " photos.");
            if (documents.Count < 5 || photos.Count < 5)
            {
                Console.WriteLine("Put at least 5 pictures in each folder (50+ is much better).");
                return 1;
            }

            // 2. Split each kind 60/20/20, so both kinds are in validation and in the test.
            Random random = new Random(Seed);
            Shuffle(documents, random);
            Shuffle(photos, random);
            List<string> trainFiles = new List<string>();
            List<int> trainLabels = new List<int>();
            List<string> validationFiles = new List<string>();
            List<int> validationLabels = new List<int>();
            List<string> testFiles = new List<string>();
            List<int> testLabels = new List<int>();
            Split(documents, 1, trainFiles, trainLabels, validationFiles, validationLabels, testFiles, testLabels);
            Split(photos, 0, trainFiles, trainLabels, validationFiles, validationLabels, testFiles, testLabels);
            Console.WriteLine("Training on " + trainFiles.Count + " pictures, choosing the threshold on " +
                validationFiles.Count + ", testing on " + testFiles.Count + ".");

            using (ImageFeatures extractor = new ImageFeatures(modelPath))
            {
                // 3. The 1000 numbers of every picture.
                Console.WriteLine();
                Console.WriteLine("Reading the pictures with MobileNetV2...");
                List<float[]> trainFeatures = new List<float[]>();
                List<int> trainKept = new List<int>();
                ReadAll(extractor, trainFiles, trainLabels, trainFeatures, trainKept, null);
                List<float[]> validationFeatures = new List<float[]>();
                List<int> validationKept = new List<int>();
                ReadAll(extractor, validationFiles, validationLabels, validationFeatures, validationKept, null);
                List<float[]> testFeatures = new List<float[]>();
                List<int> testKept = new List<int>();
                List<string> testKeptFiles = new List<string>();
                ReadAll(extractor, testFiles, testLabels, testFeatures, testKept, testKeptFiles);

                // 4. Train.
                Console.WriteLine();
                Console.WriteLine("Training (logistic regression, " + Epochs + " epochs)...");
                DocumentModel model = new DocumentModel();
                model.Train(trainFeatures, trainKept, Epochs, LearningRate, L2);

                // 5. Choose the threshold on the VALIDATION pictures (not on the test).
                Console.WriteLine();
                Console.WriteLine("=== On the TRAINING pictures (it has seen these) ===");
                Report(model, trainFeatures, trainKept, 0.5f);

                Console.WriteLine();
                Console.WriteLine("Choosing the threshold on the VALIDATION pictures (score >= threshold -> \"document\"):");
                Console.WriteLine("  threshold  precision  recall  missed docs  false alarms");
                float[] thresholds = { 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f };
                float best = 0.5f;
                int[] bestM = Confusion(model, validationFeatures, validationKept, best);
                foreach (float t in thresholds)
                {
                    int[] m = Confusion(model, validationFeatures, validationKept, t);
                    Console.WriteLine("  " + t.ToString("0.0").PadRight(11) + Percent(Precision(m)).PadRight(11) +
                        Percent(Recall(m)).PadRight(8) + m[2].ToString().PadRight(13) + m[1]);
                    if (IsBetterThreshold(m, t, bestM, best))
                    {
                        best = t;
                        bestM = m;
                    }
                }

                // The rule: a missed document (a private photo sent without "view once") is worse than a false
                // alarm (the switch is on, the user turns it off), so the highest RECALL wins; if equal, the higher
                // precision; if still equal, the one closest to 0.5 (the model's natural middle).
                model.Threshold = best;
                Console.WriteLine("Chosen threshold: " + best.ToString("0.0") +
                    "  (highest recall, then highest precision, then closest to 0.5)");

                // 6. The final result, with the chosen threshold, on pictures that were never used for anything.
                Console.WriteLine();
                Console.WriteLine("=== On the TEST pictures (never seen, never used to choose - this is the real result) ===");
                Report(model, testFeatures, testKept, model.Threshold);

                Console.WriteLine();
                Console.WriteLine("Test pictures it got wrong:");
                bool any = false;
                for (int i = 0; i < testFeatures.Count; i++)
                {
                    float score = model.Score(testFeatures[i]);
                    int guess = 0;
                    if (score >= model.Threshold)
                        guess = 1;
                    if (guess != testKept[i])
                    {
                        any = true;
                        Console.WriteLine("  " + Path.GetFileName(testKeptFiles[i]) + "  (really " + KindName(testKept[i]) +
                            ", score " + score.ToString("0.00") + ")");
                    }
                }
                if (!any)
                    Console.WriteLine("  none");

                // 7. Save.
                string json = JsonSerializer.Serialize(model);
                File.WriteAllText(outputPath, json);
                Console.WriteLine();
                Console.WriteLine("Saved the model: " + outputPath);
            }
            return 0;
        }

        // =================== THE PICTURES ===================

        private static List<string> PicturesIn(string folder)
        {
            List<string> list = new List<string>();
            if (!Directory.Exists(folder))
                return list;
            foreach (string file in Directory.GetFiles(folder))
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext == ".jpg" || ext == ".jpeg" || ext == ".png" || ext == ".webp" || ext == ".bmp")
                    list.Add(file);
            }
            list.Sort();   // the same order every run (then the seeded shuffle gives the same split)
            return list;
        }

        // Fisher-Yates shuffle: walk from the end, swap every item with a random one before it (or itself).
        private static void Shuffle(List<string> list, Random random)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                string temp = list[i];
                list[i] = list[j];
                list[j] = temp;
            }
        }

        // Made by a program, not photographed (see the top of this file).
        private static bool IsSynthetic(string file)
        {
            return Path.GetFileName(file).ToLowerInvariant().StartsWith("synthetic_");
        }

        private static void Split(List<string> files, int label,
            List<string> trainFiles, List<int> trainLabels,
            List<string> validationFiles, List<int> validationLabels,
            List<string> testFiles, List<int> testLabels)
        {
            // Only REAL photos can go to validation and to the test.
            int realCount = 0;
            foreach (string f in files)
            {
                if (!IsSynthetic(f))
                    realCount++;
            }
            int testCount = (int)Math.Round(realCount * TestShare);
            if (testCount < 1 && realCount > 2)
                testCount = 1;
            int validationCount = (int)Math.Round(realCount * ValidationShare);
            if (validationCount < 1 && realCount > 2)
                validationCount = 1;

            int testsTaken = 0, validationsTaken = 0;
            for (int i = 0; i < files.Count; i++)
            {
                bool real = !IsSynthetic(files[i]);
                if (real && testsTaken < testCount)
                {
                    testsTaken++;
                    testFiles.Add(files[i]);
                    testLabels.Add(label);
                }
                else if (real && validationsTaken < validationCount)
                {
                    validationsTaken++;
                    validationFiles.Add(files[i]);
                    validationLabels.Add(label);
                }
                else
                {
                    trainFiles.Add(files[i]);
                    trainLabels.Add(label);
                }
            }
        }

        private static void ReadAll(ImageFeatures extractor, List<string> files, List<int> labels,
            List<float[]> features, List<int> keptLabels, List<string> keptFiles)
        {
            for (int i = 0; i < files.Count; i++)
            {
                float[] f = extractor.FromFile(files[i]);
                if (f == null)
                {
                    Console.WriteLine("  skipped (not a picture): " + Path.GetFileName(files[i]));
                    continue;
                }
                features.Add(f);
                keptLabels.Add(labels[i]);
                if (keptFiles != null)
                    keptFiles.Add(files[i]);
            }
            Console.WriteLine("  " + features.Count + " pictures read.");
        }

        // =================== MEASURING ===================

        // [TP, FP, FN, TN] - "positive" = document.
        //   TP: a document, and it said document        FN: a document, but it said photo (missed)
        //   FP: a photo, but it said document (false alarm)   TN: a photo, and it said photo
        private static int[] Confusion(DocumentModel model, List<float[]> features, List<int> labels, float threshold)
        {
            int[] m = new int[4];
            for (int i = 0; i < features.Count; i++)
            {
                bool saysDocument = model.Score(features[i]) >= threshold;
                bool isDocument = labels[i] == 1;
                if (isDocument && saysDocument)
                    m[0]++;
                else if (!isDocument && saysDocument)
                    m[1]++;
                else if (isDocument && !saysDocument)
                    m[2]++;
                else
                    m[3]++;
            }
            return m;
        }

        // Is threshold t (with confusion matrix m) better than the best so far? See the rule in Main.
        private static bool IsBetterThreshold(int[] m, float t, int[] bestM, float best)
        {
            double recall = Recall(m), bestRecall = Recall(bestM);
            if (recall != bestRecall)
                return recall > bestRecall;
            double precision = Precision(m), bestPrecision = Precision(bestM);
            if (precision != bestPrecision)
                return precision > bestPrecision;
            return Math.Abs(t - 0.5f) < Math.Abs(best - 0.5f);
        }

        // Of the pictures it CALLED documents, how many really were?
        private static double Precision(int[] m)
        {
            if (m[0] + m[1] == 0)
                return 0;
            return (double)m[0] / (m[0] + m[1]);
        }

        // Of the REAL documents, how many did it find?
        private static double Recall(int[] m)
        {
            if (m[0] + m[2] == 0)
                return 0;
            return (double)m[0] / (m[0] + m[2]);
        }

        private static void Report(DocumentModel model, List<float[]> features, List<int> labels, float threshold)
        {
            int[] m = Confusion(model, features, labels, threshold);
            double accuracy = (double)(m[0] + m[3]) / features.Count;

            Console.WriteLine("Confusion matrix (threshold " + threshold.ToString("0.0") + "):");
            Console.WriteLine("                     said document   said photo");
            Console.WriteLine("  really document    " + m[0].ToString().PadRight(16) + m[2]);
            Console.WriteLine("  really photo       " + m[1].ToString().PadRight(16) + m[3]);
            Console.WriteLine("Accuracy  " + Percent(accuracy) + "   (right answers out of all)");
            Console.WriteLine("Precision " + Percent(Precision(m)) + "   (of what it called a document, really documents)");
            Console.WriteLine("Recall    " + Percent(Recall(m)) + "   (of the real documents, found)");
        }

        private static string Percent(double value)
        {
            return (value * 100).ToString("0.0") + "%";
        }

        private static string KindName(int label)
        {
            if (label == 1)
                return "document";
            return "photo";
        }
    }
}
