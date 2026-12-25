using ImageMagick;

namespace Blaze
{
    /// <summary>One of the quality choices: the largest picture it keeps and the JPEG quality it saves with.</summary>
    internal sealed record QualityPreset(string Name, string Description, double Megapixels, int JpegQuality)
    {
        public static readonly QualityPreset Balanced = new("Balanced", "Up to 16 megapixels, quality 85", 16, 85);
        public static readonly QualityPreset Optimal = new("Optimal", "Up to 12 megapixels, quality 80", 12, 80);
        public static readonly QualityPreset Maximum = new("Maximum", "Up to 8 megapixels, quality 70", 8, 70);
        public static readonly IReadOnlyList<QualityPreset> All = new[] { Balanced, Optimal, Maximum };
    }

    internal enum ShrinkStatus
    {
        /// <summary>The copy is smaller and has everything the original has.</summary>
        Shrunk,
        /// <summary>The original stays: a copy would save too little, or can't be made without losing something.</summary>
        LeftAlone,
        Failed,
    }

    internal sealed record ShrinkResult(ShrinkStatus Status, long Before, long After, string Note)
    {
        public double Saving => Before == 0 ? 0 : 1 - (double)After / Before;
    }

    /// <summary>
    /// Makes a smaller copy of a JPEG photo. PowerToys (when installed) or the built-in encoder makes the smaller
    /// picture; every detail around it is taken from the original unchanged (see <see cref="JpegContainer"/>).
    /// </summary>
    internal static class PhotoShrinker
    {
        /// <summary>A copy must be at least this much smaller to be worth replacing the original.</summary>
        public const double MIN_SAVING = 0.10;

        public static ShrinkResult Shrink(string inputPath, string outputPath, QualityPreset preset)
        {
            long before = new FileInfo(inputPath).Length;
            string picturePath = outputPath + ".picture";
            string partPath = outputPath + ".part";
            try
            {
                using MagickImage original = new(inputPath);
                if (original.Format is not (MagickFormat.Jpeg or MagickFormat.Jpg))
                {
                    return new ShrinkResult(ShrinkStatus.LeftAlone, before, before, "Only JPEG photos for now");
                }

                (uint width, uint height) = TargetSize(original.Width, original.Height, preset.Megapixels);
                bool resize = width != original.Width;

                // PowerToys ignores the JPEG quality when the size stays the same, so it only gets photos to resize.
                bool powerToys = resize && PowerToys.Find() != null;
                if (powerToys)
                {
                    if (PowerToys.Resize(inputPath, picturePath, width, height, preset.JpegQuality) is string problem)
                    {
                        return new ShrinkResult(ShrinkStatus.Failed, before, before, problem);
                    }
                }
                else
                {
                    using IMagickImage<byte> smaller = original.Clone();
                    if (resize)
                    {
                        // Pixels are resized as stored; the original's rotation tag still applies.
                        smaller.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
                    }

                    smaller.Quality = (uint)preset.JpegQuality;
                    smaller.Write(picturePath, MagickFormat.Jpeg);
                }

                if (JpegContainer.Rebuild(inputPath, picturePath, partPath) == false)
                {
                    return new ShrinkResult(ShrinkStatus.LeftAlone, before, before, "Its details would not fit the smaller picture");
                }

                if (JpegContainer.WhatIsLost(inputPath, partPath) is string lost)
                {
                    return new ShrinkResult(ShrinkStatus.Failed, before, before, $"The copy lost {lost}");
                }

                using MagickImage copy = new(partPath);
                if (copy.Width != width || copy.Height != height || copy.Orientation != original.Orientation)
                {
                    return new ShrinkResult(ShrinkStatus.Failed, before, before, $"The copy is {copy.Width}x{copy.Height} instead of {width}x{height}");
                }

                long after = new FileInfo(partPath).Length;
                if (after > before * (1 - MIN_SAVING))
                {
                    return new ShrinkResult(ShrinkStatus.LeftAlone, before, before, "Already small: a copy would save less than 10%");
                }

                File.Move(partPath, outputPath, true);
                return new ShrinkResult(ShrinkStatus.Shrunk, before, after, powerToys ? "PowerToys" : "Blaze compressor");
            }
            catch (Exception e) when (e is MagickException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return new ShrinkResult(ShrinkStatus.Failed, before, before, e.Message.Split('\n')[0]);
            }
            finally
            {
                File.Delete(picturePath);
                File.Delete(partPath);
            }
        }

        /// <summary>Scales down to at most <paramref name="megapixels"/>, keeping the proportions. Never scales up.</summary>
        internal static (uint width, uint height) TargetSize(uint width, uint height, double megapixels)
        {
            double scale = Math.Sqrt(megapixels * 1_000_000 / ((double)width * height));
            return scale >= 1
                ? (width, height)
                : ((uint)Math.Max(1, Math.Floor(width * scale)), (uint)Math.Max(1, Math.Floor(height * scale)));
        }
    }
}
