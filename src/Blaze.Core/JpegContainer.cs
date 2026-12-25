using System.Buffers.Binary;
using System.Text;

namespace Blaze
{
    /// <summary>
    /// Puts new, smaller picture data into the original's file, so that nothing around the picture is lost.
    /// Resizers rewrite metadata "as well as they can" and drop what they do not know (maker notes, XMP, a second
    /// picture with the HDR map, a motion photo's video). Here every metadata segment and everything stored after
    /// the picture is copied from the original byte for byte; only the picture itself comes from the resizer.
    /// </summary>
    internal static class JpegContainer
    {
        private const byte SOI = 0xD8, EOI = 0xD9, SOS = 0xDA, APP0 = 0xE0, APP1 = 0xE1, APP2 = 0xE2, APP14 = 0xEE, APP15 = 0xEF, COM = 0xFE;

        private static readonly byte[] EXIF = Encoding.ASCII.GetBytes("Exif\0\0");
        private static readonly byte[] MPF = Encoding.ASCII.GetBytes("MPF\0");

        /// <summary><paramref name="Start"/> is the 0xFF of the marker, <paramref name="End"/> the byte after the segment.</summary>
        private readonly record struct Segment(byte Marker, int Start, int End)
        {
            public ReadOnlySpan<byte> Bytes(byte[] file) => file.AsSpan(Start, End - Start);
            public ReadOnlySpan<byte> Payload(byte[] file) => file.AsSpan(Start + 4, End - Start - 4);
            /// <summary>
            /// Metadata belongs to the photo. APP0 (JFIF) and APP14 (Adobe) say how the picture data is encoded,
            /// so they belong to the picture they came with.
            /// </summary>
            public bool IsMetadata => (Marker > APP0 && Marker <= APP15 && Marker != APP14) || Marker == COM;
        }

        /// <summary>The segments up to the picture data, and where the first picture ends (after its EOI).</summary>
        private sealed record Layout(IReadOnlyList<Segment> Segments, int ScanStart, int PictureEnd, int Components);

        /// <summary>
        /// Writes <paramref name="outputPath"/>: metadata and trailing data of <paramref name="originalPath"/> with
        /// the picture of <paramref name="picturePath"/>. <paramref name="exif"/> replaces the EXIF block.
        /// False when the two do not fit together (another number of colour channels would make the colour profile wrong).
        /// </summary>
        public static bool Rebuild(string originalPath, string picturePath, string outputPath, byte[]? exif = null)
        {
            byte[] original = File.ReadAllBytes(originalPath);
            byte[] picture = File.ReadAllBytes(picturePath);
            Layout from = Parse(original);
            Layout to = Parse(picture);
            if (from.Components != to.Components)
            {
                return false;
            }

            using MemoryStream output = new(original.Length);
            output.Write(picture, 0, 2); // SOI
            foreach (Segment s in to.Segments.Where(s => s.Marker is APP0 or APP14))
            {
                output.Write(s.Bytes(picture));
            }

            int? mpfAt = null;
            Segment mpf = default;
            bool exifWritten = false;
            foreach (Segment s in from.Segments.Where(s => s.IsMetadata))
            {
                if (exif != null && Is(s, original, APP1, EXIF))
                {
                    if (exifWritten == false)
                    {
                        WriteSegment(output, APP1, exif);
                        exifWritten = true;
                    }

                    continue;
                }

                if (Is(s, original, APP2, MPF))
                {
                    mpfAt = (int)output.Position;
                    mpf = s;
                }

                output.Write(s.Bytes(original));
            }

            if (exif != null && exifWritten == false)
            {
                return false;
            }

            foreach (Segment s in to.Segments.Where(s => s.IsMetadata == false && s.Marker is not (APP0 or APP14)))
            {
                output.Write(s.Bytes(picture));
            }

            output.Write(picture, to.ScanStart, to.PictureEnd - to.ScanStart);
            int pictureEnd = (int)output.Position;
            output.Write(original, from.PictureEnd, original.Length - from.PictureEnd);

            byte[] result = output.ToArray();
            if (mpfAt is int at && MoveMpf(result, at, mpf.End - mpf.Start, pictureEnd, (pictureEnd - from.PictureEnd) - (at - mpf.Start)) == false)
            {
                return false;
            }

            File.WriteAllBytes(outputPath, result);
            return true;
        }

        /// <summary>
        /// Null when <paramref name="copyPath"/> has every metadata segment of the original and everything stored
        /// after its picture, byte for byte; else what is missing. The multi-picture index is compared by the
        /// pictures it points to, because their positions move. <paramref name="exifChanged"/>: the EXIF was edited on purpose.
        /// </summary>
        public static string? WhatIsLost(string originalPath, string copyPath, bool exifChanged = false)
        {
            byte[] original = File.ReadAllBytes(originalPath);
            byte[] copy = File.ReadAllBytes(copyPath);
            Layout a = Parse(original);
            Layout b = Parse(copy);
            List<Segment> kept = b.Segments.Where(s => s.IsMetadata).ToList();
            int next = 0;
            foreach (Segment s in a.Segments.Where(s => s.IsMetadata))
            {
                if (next >= kept.Count)
                {
                    return $"metadata block {s.Marker:X2}";
                }

                Segment k = kept[next++];
                if (exifChanged && Is(s, original, APP1, EXIF) && Is(k, copy, APP1, EXIF))
                {
                    continue;
                }

                if (Is(s, original, APP2, MPF) && Is(k, copy, APP2, MPF))
                {
                    if (SamePictures(original, s, copy, k) == false)
                    {
                        return "the extra pictures in the file (HDR map)";
                    }

                    continue;
                }

                if (s.Bytes(original).SequenceEqual(k.Bytes(copy)) == false)
                {
                    return $"metadata block {s.Marker:X2}";
                }
            }

            return original.AsSpan(a.PictureEnd).SequenceEqual(copy.AsSpan(b.PictureEnd)) ? null : "data stored after the picture";
        }

        /// <summary>"Exif\0\0" plus TIFF data as it goes into an APP1 segment; null when it is too big for one.</summary>
        public static byte[]? ExifPayload(byte[] profile)
        {
            byte[] payload = profile.AsSpan().StartsWith(EXIF) ? profile : EXIF.Concat(profile).ToArray();
            return payload.Length <= ushort.MaxValue - 2 ? payload : null;
        }

        private static bool Is(Segment s, byte[] file, byte marker, byte[] prefix) => s.Marker == marker && s.Payload(file).StartsWith(prefix);

        private static void WriteSegment(Stream output, byte marker, byte[] payload)
        {
            int length = payload.Length + 2;
            output.Write(new[] { (byte)0xFF, marker, (byte)(length >> 8), (byte)length });
            output.Write(payload);
        }

        private static Layout Parse(byte[] file)
        {
            if (file.Length < 4 || file[0] != 0xFF || file[1] != SOI)
            {
                throw new InvalidDataException("not a JPEG");
            }

            List<Segment> segments = new();
            int components = 0;
            int scanStart = -1;
            int at = 2;
            while (true)
            {
                if (at + 1 >= file.Length || file[at] != 0xFF)
                {
                    throw new InvalidDataException("the JPEG is damaged or cut off");
                }

                byte marker = file[at + 1];
                if (marker == 0xFF)
                {
                    at++; // fill byte
                    continue;
                }

                if (marker == EOI)
                {
                    if (scanStart < 0)
                    {
                        throw new InvalidDataException("the JPEG has no picture");
                    }

                    return new Layout(segments, scanStart, at + 2, components);
                }

                if (at + 4 > file.Length)
                {
                    throw new InvalidDataException("the JPEG is cut off");
                }

                int length = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(at + 2));
                int end = at + 2 + length;
                if (length < 2 || end > file.Length)
                {
                    throw new InvalidDataException("the JPEG is cut off");
                }

                // SOF0-15, without DHT (C4), JPG (C8) and DAC (CC): the number of colour channels.
                if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC) && length >= 8)
                {
                    components = file[at + 9];
                }

                if (scanStart < 0 && marker != SOS)
                {
                    segments.Add(new Segment(marker, at, end));
                }

                at = end;
                if (marker == SOS)
                {
                    scanStart = scanStart < 0 ? end - length - 2 : scanStart;
                    // Picture data: runs to the next marker that is not a stuffed zero or a restart marker.
                    while (at + 1 < file.Length && (file[at] != 0xFF || file[at + 1] is 0 or (>= 0xD0 and <= 0xD7) or 0xFF))
                    {
                        at++;
                    }
                }
            }
        }

        /// <summary>The entries of the multi-picture index (CIPA DC-007): 16 bytes each, size at 4, position at 8.</summary>
        private static bool FindMpEntries(ReadOnlySpan<byte> segment, out int entries, out int count, out bool littleEndian)
        {
            const int TIFF = 8; // marker, length, "MPF\0"
            entries = count = 0;
            littleEndian = false;
            if (segment.Length < TIFF + 10)
            {
                return false;
            }

            littleEndian = segment[TIFF] == 'I';
            long directory = TIFF + (long)U32(segment, TIFF + 4, littleEndian);
            if (directory + 2 > segment.Length)
            {
                return false;
            }

            int tags = U16(segment, (int)directory, littleEndian);
            for (int i = 0; i < tags; i++)
            {
                int tag = (int)directory + 2 + i * 12;
                if (tag + 12 > segment.Length)
                {
                    return false;
                }

                if (U16(segment, tag, littleEndian) == 0xB002)
                {
                    long bytes = U32(segment, tag + 4, littleEndian);
                    long start = TIFF + (long)U32(segment, tag + 8, littleEndian);
                    if (bytes < 16 || bytes % 16 != 0 || start + bytes > segment.Length)
                    {
                        return false;
                    }

                    entries = (int)start;
                    count = (int)(bytes / 16);
                    return true;
                }
            }

            return false;
        }

        /// <summary>The first picture has a new size; the others moved by <paramref name="shift"/> as seen from the index.</summary>
        private static bool MoveMpf(byte[] file, int start, int length, int firstPictureSize, int shift)
        {
            Span<byte> segment = file.AsSpan(start, length);
            if (FindMpEntries(segment, out int entries, out int count, out bool little) == false)
            {
                return false;
            }

            SetU32(segment, entries + 4, (uint)firstPictureSize, little);
            for (int i = 1; i < count; i++)
            {
                uint position = U32(segment, entries + i * 16 + 8, little);
                if (position != 0)
                {
                    SetU32(segment, entries + i * 16 + 8, (uint)(position + shift), little);
                }
            }

            return true;
        }

        private static bool SamePictures(byte[] original, Segment a, byte[] copy, Segment b)
        {
            if (FindMpEntries(a.Bytes(original), out int ea, out int na, out bool la) == false
                || FindMpEntries(b.Bytes(copy), out int eb, out int nb, out bool lb) == false || na != nb)
            {
                return false;
            }

            for (int i = 1; i < na; i++)
            {
                uint sizeA = U32(a.Bytes(original), ea + i * 16 + 4, la);
                uint sizeB = U32(b.Bytes(copy), eb + i * 16 + 4, lb);
                long posA = a.Start + 8L + U32(a.Bytes(original), ea + i * 16 + 8, la);
                long posB = b.Start + 8L + U32(b.Bytes(copy), eb + i * 16 + 8, lb);
                if (posA + sizeA > original.Length)
                {
                    continue; // the original's own index is wrong: nothing to compare
                }

                if (sizeA != sizeB || posB + sizeB > copy.Length
                    || original.AsSpan((int)posA, (int)sizeA).SequenceEqual(copy.AsSpan((int)posB, (int)sizeB)) == false)
                {
                    return false;
                }
            }

            return true;
        }

        private static ushort U16(ReadOnlySpan<byte> b, int at, bool little) =>
            little ? BinaryPrimitives.ReadUInt16LittleEndian(b[at..]) : BinaryPrimitives.ReadUInt16BigEndian(b[at..]);

        private static uint U32(ReadOnlySpan<byte> b, int at, bool little) =>
            little ? BinaryPrimitives.ReadUInt32LittleEndian(b[at..]) : BinaryPrimitives.ReadUInt32BigEndian(b[at..]);

        private static void SetU32(Span<byte> b, int at, uint value, bool little)
        {
            if (little)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(b[at..], value);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(b[at..], value);
            }
        }
    }
}
