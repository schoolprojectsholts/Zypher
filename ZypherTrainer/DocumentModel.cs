using System;
using System.Collections.Generic;

namespace ZypherTrainer
{
    // Our own small model: LOGISTIC REGRESSION.
    //
    // For one picture we have 1000 numbers x1..x1000 (from MobileNetV2). The model has one weight
    // per number (w1..w1000) and a bias b:
    //     z = w1*x1 + w2*x2 + ... + w1000*x1000 + b
    //     score = 1 / (1 + e^-z)          (the "sigmoid": squeezes any z into 0..1)
    // score near 1 = "document", near 0 = "regular photo".
    //
    // Training = finding weights that give the right answer on the training pictures.
    // We use GRADIENT DESCENT: start with all weights 0, and many times:
    //     for every picture, error = score - correctAnswer (1 for document, 0 for photo)
    //     move every weight a little in the direction that makes the error smaller.
    //
    // CLASS WEIGHTS: if there are many more documents than photos (or the other way round), the model
    // could just learn to say "document" almost always. So every picture's error is multiplied by a
    // weight: the smaller kind gets a bigger weight, and both kinds count the same in total.
    //
    // Before training, every one of the 1000 numbers is "standardized" ((x - mean) / std, using the
    // training pictures), so all numbers have a similar size and no single one takes over.
    public class DocumentModel
    {
        // Saved to the JSON file (the app reads the same file). Properties, so System.Text.Json can save them.
        public float[] FeatureMean { get; set; }
        public float[] FeatureStd { get; set; }
        public float[] Weights { get; set; }
        public float Bias { get; set; }
        public float Threshold { get; set; }   // score >= Threshold -> "document"

        // Learns the weights from the training pictures. labels: 1 = document, 0 = photo.
        public void Train(List<float[]> features, List<int> labels, int epochs, float learningRate, float l2)
        {
            int count = features.Count;
            int n = features[0].Length;

            // 1. The mean and std of every number, over the training pictures.
            FeatureMean = new float[n];
            FeatureStd = new float[n];
            for (int j = 0; j < n; j++)
            {
                double sum = 0;
                foreach (float[] f in features)
                    sum += f[j];
                double mean = sum / count;

                double squares = 0;
                foreach (float[] f in features)
                    squares += (f[j] - mean) * (f[j] - mean);
                double std = Math.Sqrt(squares / count);
                if (std < 1e-6)
                    std = 1;   // a number that never changes: don't divide by 0

                FeatureMean[j] = (float)mean;
                FeatureStd[j] = (float)std;
            }

            List<float[]> scaled = new List<float[]>();
            foreach (float[] f in features)
                scaled.Add(Standardize(f));

            // 2. The class weights: total / (2 * how many of this kind).
            int documents = 0;
            foreach (int label in labels)
            {
                if (label == 1)
                    documents++;
            }
            int photos = count - documents;
            double documentWeight = (double)count / (2 * Math.Max(documents, 1));
            double photoWeight = (double)count / (2 * Math.Max(photos, 1));
            Console.WriteLine("  class weights: document " + documentWeight.ToString("0.00") + ", photo " + photoWeight.ToString("0.00"));

            // 3. Gradient descent.
            Weights = new float[n];
            Bias = 0;
            for (int epoch = 1; epoch <= epochs; epoch++)
            {
                double[] gradient = new double[n];
                double biasGradient = 0;
                double loss = 0;

                for (int i = 0; i < count; i++)
                {
                    double score = Sigmoid(Z(scaled[i]));
                    double weight = photoWeight;
                    if (labels[i] == 1)
                        weight = documentWeight;
                    double error = (score - labels[i]) * weight;
                    for (int j = 0; j < n; j++)
                        gradient[j] += error * scaled[i][j];
                    biasGradient += error;

                    // "Log loss": how wrong we are (only printed, to watch it go down).
                    double p = Math.Min(Math.Max(score, 1e-7), 1 - 1e-7);
                    if (labels[i] == 1)
                        loss -= weight * Math.Log(p);
                    else
                        loss -= weight * Math.Log(1 - p);
                }

                for (int j = 0; j < n; j++)
                {
                    // l2 keeps the weights small, so the model doesn't just memorize the training pictures.
                    double step = gradient[j] / count + l2 * Weights[j];
                    Weights[j] -= (float)(learningRate * step);
                }
                Bias -= (float)(learningRate * biasGradient / count);

                if (epoch == 1 || epoch % 100 == 0)
                    Console.WriteLine("  epoch " + epoch + "  loss " + (loss / count).ToString("0.0000"));
            }

            Threshold = 0.5f;   // the starting value; Program.cs then chooses the best one from the threshold table
        }

        // The score (0..1) that the picture is a document.
        public float Score(float[] features)
        {
            return (float)Sigmoid(Z(Standardize(features)));
        }

        private float[] Standardize(float[] f)
        {
            float[] result = new float[f.Length];
            for (int j = 0; j < f.Length; j++)
                result[j] = (f[j] - FeatureMean[j]) / FeatureStd[j];
            return result;
        }

        private double Z(float[] scaled)
        {
            double z = Bias;
            for (int j = 0; j < scaled.Length; j++)
                z += Weights[j] * scaled[j];
            return z;
        }

        private static double Sigmoid(double z)
        {
            return 1.0 / (1.0 + Math.Exp(-z));
        }
    }
}
