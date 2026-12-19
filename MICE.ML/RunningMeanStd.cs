namespace MICE.ML
{
    /// <summary>
    /// A running mean and variance per element, updated a batch at a time (Chan et al.'s parallel algorithm).
    /// </summary>
    public sealed class RunningMeanStd
    {
        public RunningMeanStd(int length)
        {
            this.Mean = new double[length];
            this.Variance = new double[length];
            Array.Fill(this.Variance, 1.0);
        }

        public double[] Mean { get; set; }

        public double[] Variance { get; set; }

        public double Count { get; set; } = 1e-4;

        /// <summary>
        /// Adds <paramref name="batchCount"/> samples of <see cref="Mean"/>'s length, laid out one after another.
        /// </summary>
        public void Update(ReadOnlySpan<float> samples, int batchCount)
        {
            int length = this.Mean.Length;
            var batchMean = new double[length];
            var batchVariance = new double[length];

            for (int b = 0; b < batchCount; b++)
            {
                var sample = samples.Slice(b * length, length);
                for (int i = 0; i < length; i++)
                {
                    batchMean[i] += sample[i];
                }
            }

            for (int i = 0; i < length; i++)
            {
                batchMean[i] /= batchCount;
            }

            for (int b = 0; b < batchCount; b++)
            {
                var sample = samples.Slice(b * length, length);
                for (int i = 0; i < length; i++)
                {
                    var d = sample[i] - batchMean[i];
                    batchVariance[i] += d * d;
                }
            }

            double total = this.Count + batchCount;
            for (int i = 0; i < length; i++)
            {
                batchVariance[i] /= batchCount;
                var delta = batchMean[i] - this.Mean[i];
                this.Mean[i] += delta * batchCount / total;
                var m2 = this.Variance[i] * this.Count + batchVariance[i] * batchCount + delta * delta * this.Count * batchCount / total;
                this.Variance[i] = m2 / total;
            }

            this.Count = total;
        }
    }
}
