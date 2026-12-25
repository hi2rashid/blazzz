using ImageMagick;

namespace Blaze
{
    /// <summary>One of the quality choices: the largest picture it keeps and the JPEG quality it saves with.</summary>
    internal sealed record QualityPreset(string Name, string Description, double Megapixels, int JpegQuality)
    {
        public static readonly QualityPreset Balanced = new("Balanced", "Up to 16 megapixels, quality 85", 16, 85);
        public static readonly QualityPreset Optimal = new("Optimal", "Up to 12 megapixels, quality 80", 12, 80);
        public static readonly QualityPreset Maximum = new("Maximum", "Up to 8 megapixels, quality 70", 8, 70);
        public static readonly IReadOnlyList<QualityPreset> All = new[] { Optimal, Maximum, Balanced };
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

        /// <summary>From the size and the pixels alone, with what usual photos take at each quality.</summary>
        public static long RoughEstimate(long size, double pixels, QualityPreset preset)
        {
            double bytesPerPixel = preset.JpegQuality switch { >= 85 => 0.31, >= 80 => 0.25, _ => 0.18 };
            double after = Math.Min(pixels, preset.Megapixels * 1e6) * bytesPerPixel;
            return pixels <= 0 || after > size * (1 - MIN_SAVING) ? size : (long)after;
        }

        public static ShrinkResult Shrink(string inputPath, string outputPath, QualityPreset preset, IProgress<double>? progress = null)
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

                progress?.Report(20);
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

                progress?.Report(70);
                if (JpegContainer.Rebuild(inputPath, picturePath, partPath) == false)
                {
                    return new ShrinkResult(ShrinkStatus.LeftAlone, before, before, "Its details would not fit the smaller picture");
                }

                if (JpegContainer.WhatIsLost(inputPath, partPath) is string lost)
                {
                    return new ShrinkResult(ShrinkStatus.Failed, before, before, $"The copy lost {lost}");
                }

                progress?.Report(85);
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
                return new ShrinkResult(ShrinkStatus.Shrunk, before, after, powerToys ? "PowerToys" : AppName.NAME + " compressor");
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

        /// <summary>
        /// About how large the copy will be: compresses a few pieces of the photo and scales up. Equal to
        /// <paramref name="size"/> when a copy would probably not be worth it.
        /// </summary>
        public static long Estimate(IMagickImage<byte> photo, long size, QualityPreset preset)
        {
            const uint PIECE = 512, GRID = 3;
            (uint width, _) = TargetSize(photo.Width, photo.Height, preset.Megapixels);
            double scale = (double)width / photo.Width;
            uint w = Math.Min(PIECE, photo.Width), h = Math.Min(PIECE, photo.Height);
            long bytes = 0;
            for (uint i = 0; i < GRID; i++)
            {
                // Along the diagonal: sky, middle and ground.
                using IMagickImage<byte> piece = photo.CloneArea(new MagickGeometry((int)((photo.Width - w) * i / (GRID - 1)), (int)((photo.Height - h) * i / (GRID - 1)), w, h));
                piece.ResetPage();
                piece.Strip();
                if (scale < 1)
                {
                    piece.Resize(new MagickGeometry((uint)Math.Max(1, w * scale), (uint)Math.Max(1, h * scale)) { IgnoreAspectRatio = true });
                }

                piece.Quality = (uint)preset.JpegQuality;
                bytes += piece.ToByteArray(MagickFormat.Jpeg).Length;
            }

            long estimate = (long)(bytes / (double)GRID * photo.Width * photo.Height / ((double)w * h));
            return estimate > size * (1 - MIN_SAVING) ? size : estimate;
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
