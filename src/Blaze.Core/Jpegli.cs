using System.Runtime.InteropServices;
using System.Text;
using ImageMagick;

namespace Blaze
{
    /// <summary>
    /// The encoder that makes the smaller picture: Jpegli, by Google. It writes normal JPEG files that open everywhere.
    /// See native/jpegli for the library and how it is built.
    /// </summary>
    internal static class Jpegli
    {
        private const string LIBRARY = "blazzz_jpegli";
        private const int MESSAGE_SIZE = 200;

        [DllImport(LIBRARY, CallingConvention = CallingConvention.Cdecl)]
        private static extern int blazzz_jpegli_encode(byte[] pixels, uint width, uint height, int channels, float distance, int h, int v, out IntPtr jpeg, out UIntPtr size, byte[] message);

        [DllImport(LIBRARY, CallingConvention = CallingConvention.Cdecl)]
        private static extern void blazzz_jpegli_free(IntPtr jpeg);

        /// <summary>
        /// The picture as a JPEG without any metadata. The colours are stored as they are, so they still belong to the
        /// original's colour profile, and as finely as the original stores them. <paramref name="distance"/>: 1 looks the
        /// same as the original, higher is smaller.
        /// </summary>
        public static byte[] Encode(IMagickImage<byte> picture, double distance, string? sampling)
        {
            bool gray = picture.ColorSpace is ColorSpace.Gray or ColorSpace.LinearGray;
            (int h, int v) = Sampling(sampling);
            byte[] pixels;
            using (IPixelCollection<byte> source = picture.GetPixelsUnsafe())
            {
                pixels = source.ToByteArray(gray ? "R" : "RGB") ?? throw new InvalidDataException("the picture could not be read");
            }

            byte[] message = new byte[MESSAGE_SIZE];
            if (blazzz_jpegli_encode(pixels, picture.Width, picture.Height, gray ? 1 : 3, (float)distance, h, v, out IntPtr jpeg, out UIntPtr size, message) == 0)
            {
                throw new InvalidDataException("the picture could not be compressed: " + Encoding.ASCII.GetString(message).TrimEnd('\0'));
            }

            try
            {
                byte[] result = new byte[checked((int)size)];
                Marshal.Copy(jpeg, result, 0, result.Length);
                return result;
            }
            finally
            {
                blazzz_jpegli_free(jpeg);
            }
        }

        /// <summary>From "2x2,1x1,1x1": how much coarser colour is stored than brightness. Unusual ones are stored in full.</summary>
        internal static (int h, int v) Sampling(string? sampling) => sampling?.Split(',')[0] switch
        {
            "2x2" => (2, 2),
            "2x1" => (2, 1),
            "1x2" => (1, 2),
            _ => (1, 1),
        };
    }
}
