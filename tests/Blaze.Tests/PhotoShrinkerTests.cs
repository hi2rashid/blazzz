using System.Buffers.Binary;
using System.Text;
using ImageMagick;

namespace Blaze.Tests
{
    /// <summary>Nothing around the picture may be lost, whatever program made the picture smaller.</summary>
    public sealed class PhotoShrinkerTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-shrink-").FullName;
        private string OutDir { get; }

        public PhotoShrinkerTests()
        {
            OutDir = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
        }

        public void Dispose()
        {
            Directory.Delete(_dir, true);
        }

        private static byte[] Segment(byte marker, byte[] payload)
        {
            byte[] s = new byte[payload.Length + 4];
            s[0] = 0xFF;
            s[1] = marker;
            BinaryPrimitives.WriteUInt16BigEndian(s.AsSpan(2), (ushort)(payload.Length + 2));
            payload.CopyTo(s, 4);
            return s;
        }

        /// <summary>A photo with a date, XMP, an unknown vendor block, a comment and, with <paramref name="hdr"/>, a second picture and its index.</summary>
        private string MakePhoto(string name, uint width, uint height, bool hdr, bool gray = false)
        {
            string path = Path.Combine(_dir, name);
            using (MagickImage image = new(MagickColors.SkyBlue, width, height))
            {
                image.AddNoise(NoiseType.Gaussian, 0.5);
                if (gray)
                {
                    image.ColorSpace = ColorSpace.Gray;
                }

                ExifProfile exif = new();
                exif.SetValue(ExifTag.DateTimeOriginal, "2024:05:06 07:08:09");
                exif.SetValue(ExifTag.Make, "TestCam");
                exif.SetValue(ExifTag.ImageDescription, "At the beach");
                exif.SetValue(ExifTag.MakerNote, new byte[] { 1, 2, 3, 250, 251 });
                image.SetProfile(exif);
                image.SetProfile(ColorProfiles.AdobeRGB1998);
                image.Quality = 97;
                image.Write(path, MagickFormat.Jpeg);
            }

            byte[] jpeg = File.ReadAllBytes(path);
            byte[] vendor = Segment(0xE5, Encoding.ASCII.GetBytes("VENDOR private data"));
            byte[] comment = Segment(0xFE, Encoding.ASCII.GetBytes("a comment"));
            byte[] index = Array.Empty<byte>();
            byte[] second = Array.Empty<byte>();
            if (hdr)
            {
                using MagickImage map = new(MagickColors.Gray, 200, 150);
                second = map.ToByteArray(MagickFormat.Jpeg);
                byte[] p = new byte[4 + 8 + 2 + 12 + 4 + 32];
                Encoding.ASCII.GetBytes("MPF\0II").CopyTo(p, 0);
                Span<byte> t = p.AsSpan(4);
                BinaryPrimitives.WriteUInt16LittleEndian(t[2..], 42);
                BinaryPrimitives.WriteUInt32LittleEndian(t[4..], 8);
                BinaryPrimitives.WriteUInt16LittleEndian(t[8..], 1);
                BinaryPrimitives.WriteUInt16LittleEndian(t[10..], 0xB002);
                BinaryPrimitives.WriteUInt16LittleEndian(t[12..], 7);
                BinaryPrimitives.WriteUInt32LittleEndian(t[14..], 32);
                BinaryPrimitives.WriteUInt32LittleEndian(t[18..], 26);
                int total = jpeg.Length + vendor.Length + comment.Length + p.Length + 4;
                BinaryPrimitives.WriteUInt32LittleEndian(t[30..], (uint)total);
                BinaryPrimitives.WriteUInt32LittleEndian(t[46..], (uint)second.Length);
                // From the "II" of this block, which is written right after the SOI.
                BinaryPrimitives.WriteUInt32LittleEndian(t[50..], (uint)(total - (2 + 8)));
                index = Segment(0xE2, p);
            }

            File.WriteAllBytes(path, new[] { jpeg[..2], index, vendor, comment, jpeg[2..], second }.SelectMany(b => b).ToArray());
            return path;
        }

        /// <summary>The second picture, found through the index in the file.</summary>
        private static byte[] SecondPicture(string path)
        {
            byte[] file = File.ReadAllBytes(path);
            int tiff = file.AsSpan().IndexOf("MPF\0"u8) + 4;
            Assert.True(tiff > 4);
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(tiff + 46));
            int at = tiff + (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(tiff + 50));
            Assert.Equal(at, (int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(tiff + 30))); // the first picture ends there
            return file[at..(at + size)];
        }

        [Theory]
        [InlineData(1600, 1200)] // only saved again
        [InlineData(5000, 4000)] // also resized
        public void Every_metadata_block_and_the_hdr_picture_are_kept(uint width, uint height)
        {
            string original = MakePhoto("hdr.jpg", width, height, hdr: true), copy = Path.Combine(OutDir, "hdr.jpg");

            ShrinkResult result = PhotoShrinker.Shrink(original, copy, QualityPreset.Balanced);

            Assert.True(result.Status == ShrinkStatus.Shrunk, result.Note);
            Assert.Equal(new FileInfo(copy).Length, result.After);
            Assert.Null(JpegContainer.WhatIsLost(original, copy));
            Assert.Equal(SecondPicture(original), SecondPicture(copy));
            using MagickImage second = new(SecondPicture(copy));
            Assert.Equal(200u, second.Width);
            using MagickImage before = new(original);
            using MagickImage after = new(copy);
            Assert.Equal(before.GetExifProfile()!.ToByteArray(), after.GetExifProfile()!.ToByteArray());
            Assert.Equal(before.GetColorProfile()!.ToByteArray(), after.GetColorProfile()!.ToByteArray());
            Assert.Single(Directory.GetFiles(OutDir));
        }

        [Fact]
        public void A_photo_that_would_barely_shrink_is_left_alone()
        {
            string original = MakePhoto("a.jpg", 1600, 1200, hdr: false), once = Path.Combine(OutDir, "once.jpg"), twice = Path.Combine(OutDir, "twice.jpg");
            PhotoShrinker.Shrink(original, once, QualityPreset.Maximum);

            Assert.Equal(ShrinkStatus.LeftAlone, PhotoShrinker.Shrink(once, twice, QualityPreset.Balanced).Status);
            Assert.False(File.Exists(twice));
        }

        [Fact]
        public void A_damaged_photo_fails_without_stopping_anything()
        {
            string bad = Path.Combine(_dir, "bad.jpg");
            File.WriteAllText(bad, "not a photo");
            Assert.Equal(ShrinkStatus.Failed, PhotoShrinker.Shrink(bad, Path.Combine(OutDir, "bad.jpg"), QualityPreset.Optimal).Status);
            Assert.Empty(Directory.GetFiles(OutDir));
        }

        [Fact]
        public void A_copy_that_lost_something_is_noticed()
        {
            string original = MakePhoto("a.jpg", 1600, 1200, hdr: true);
            string plain = Path.Combine(_dir, "plain.jpg");
            using (MagickImage image = new(original))
            {
                image.Write(plain, MagickFormat.Jpeg);
            }

            Assert.NotNull(JpegContainer.WhatIsLost(original, plain));

            string cut = Path.Combine(_dir, "cut.jpg");
            File.WriteAllBytes(cut, File.ReadAllBytes(original)[..^10]);
            Assert.NotNull(JpegContainer.WhatIsLost(original, cut));
            Assert.Null(JpegContainer.WhatIsLost(original, original));
        }

        /// <summary>How coarsely colour is stored in the copy, next to the original.</summary>
        [Theory]
        [InlineData("2x2")]
        [InlineData("2x1")]
        [InlineData("1x1")]
        public void Colour_is_stored_as_finely_as_in_the_original_and_looks_the_same(string sampling)
        {
            string original = Path.Combine(_dir, "a.jpg"), copy = Path.Combine(OutDir, "a.jpg");
            using (MagickImage image = new("plasma:tomato-steelblue", new MagickReadSettings { Width = 1201, Height = 801 }))
            {
                image.AddNoise(NoiseType.Gaussian, 0.2);
                image.Quality = 98;
                image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", sampling + ",1x1,1x1");
                image.Write(original, MagickFormat.Jpeg);
            }

            ShrinkResult result = PhotoShrinker.Shrink(original, copy, QualityPreset.Balanced);

            Assert.True(result.Status == ShrinkStatus.Shrunk, result.Note);
            using MagickImage before = new(original), after = new(copy);
            Assert.Equal(before.GetAttribute("jpeg:sampling-factor"), after.GetAttribute("jpeg:sampling-factor"));
            Assert.True(before.Compare(after, ErrorMetric.RootMeanSquared) < 0.03);
        }

        [Fact]
        public void A_gray_photo_stays_gray()
        {
            string original = MakePhoto("gray.jpg", 1600, 1200, hdr: false, gray: true), copy = Path.Combine(OutDir, "gray.jpg");

            ShrinkResult result = PhotoShrinker.Shrink(original, copy, QualityPreset.Optimal);

            Assert.True(result.Status == ShrinkStatus.Shrunk, result.Note);
            using MagickImage before = new(original), after = new(copy);
            Assert.Equal(ColorSpace.Gray, after.ColorSpace);
            Assert.True(before.Compare(after, ErrorMetric.RootMeanSquared) < 0.1);
        }

        [Fact]
        public void A_photo_in_print_colours_is_left_alone()
        {
            string original = Path.Combine(_dir, "print.jpg");
            using (MagickImage image = new(MagickColors.SkyBlue, 800, 600))
            {
                image.ColorSpace = ColorSpace.CMYK;
                image.Quality = 100;
                image.Write(original, MagickFormat.Jpeg);
            }

            Assert.Equal(ShrinkStatus.LeftAlone, PhotoShrinker.Shrink(original, Path.Combine(OutDir, "print.jpg"), QualityPreset.Optimal).Status);
            Assert.Empty(Directory.GetFiles(OutDir));
        }

        [Fact]
        public void A_gray_photo_turned_into_colour_is_left_alone()
        {
            string gray = MakePhoto("gray.jpg", 800, 600, hdr: false, gray: true);
            string colour = MakePhoto("colour.jpg", 800, 600, hdr: false);

            Assert.False(JpegContainer.Rebuild(gray, colour, Path.Combine(_dir, "x.jpg")));
        }
    }
}
