using System.Buffers.Binary;
using System.Text;
using ImageMagick;

namespace Blaze.Tests
{
    /// <summary>Nothing around the picture may be lost, whatever program made the picture smaller.</summary>
    [Collection("PowerToys")]
    public sealed class PhotoShrinkerTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-shrink-").FullName;
        private string OutDir { get; }

        public PhotoShrinkerTests()
        {
            OutDir = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
            PowerToys.OverridePath = "";
        }

        public void Dispose()
        {
            PowerToys.OverridePath = null;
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

        /// <summary>A stand-in for the PowerToys program: strips all metadata and records its arguments.</summary>
        private void UseFakePowerToys(string body)
        {
            string exe = Path.Combine(_dir, "fake-powertoys");
            File.WriteAllText(exe, "#!/bin/bash\n" + body);
#pragma warning disable CA1416 // not used on Windows
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
            PowerToys.OverridePath = exe;
        }

        [Fact]
        public void Metadata_dropped_by_powertoys_is_put_back()
        {
            if (OperatingSystem.IsWindows())
            {
                return; // the stand-in is a shell script
            }

            string resized = Path.Combine(_dir, "resized.jpg");
            using (MagickImage image = new(MagickColors.SkyBlue, 4472, 3577))
            {
                image.Write(resized, MagickFormat.Jpeg);
            }

            UseFakePowerToys($"printf '%s\\n' \"$@\" > '{_dir}/args'\nwhile [ $# -gt 1 ]; do [ \"$1\" = --destination ] && out=\"$2\"; shift; done\ncp '{resized}' \"$out/photo.jpg\"\n");
            string original = MakePhoto("big.jpg", 5000, 4000, hdr: true), copy = Path.Combine(OutDir, "big.jpg");
            byte[] before = File.ReadAllBytes(original);

            ShrinkResult result = PhotoShrinker.Shrink(original, copy, QualityPreset.Balanced);

            Assert.Equal((ShrinkStatus.Shrunk, "PowerToys"), (result.Status, result.Note));

            Assert.Null(JpegContainer.WhatIsLost(original, copy));
            Assert.Equal(before, File.ReadAllBytes(original));
            string[] args = File.ReadAllLines(Path.Combine(_dir, "args"));
            Assert.Equal("4472", args[Array.IndexOf(args, "--width") + 1]);
            Assert.Equal("85", args[Array.IndexOf(args, "--quality") + 1]);
            Assert.NotEqual(original, args[^1]); // a private copy
        }

        [Fact]
        public void A_failing_powertoys_counts_as_a_failure_and_leaves_nothing()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            UseFakePowerToys("echo broken >&2\nexit 1\n");
            string original = MakePhoto("big.jpg", 5000, 4000, hdr: false);

            Assert.Equal(ShrinkStatus.Failed, PhotoShrinker.Shrink(original, Path.Combine(OutDir, "big.jpg"), QualityPreset.Balanced).Status);

            Assert.True(File.Exists(original));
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
