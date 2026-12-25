using System.ComponentModel;
using System.Diagnostics;

namespace Blaze
{
    /// <summary>
    /// Resizes photos with the Image Resizer of Microsoft PowerToys, through its command line program.
    /// It only applies the JPEG quality when it really resizes, so photos already under the size limit go through
    /// the built-in encoder (see <see cref="PhotoShrinker"/>).
    /// </summary>
    internal static class PowerToys
    {
        /// <summary>The name in Microsoft's documentation, and the one its source code builds.</summary>
        private static readonly string[] EXE_NAMES = { "PowerToys.ImageResizer.CLI.exe", "PowerToys.ImageResizerCLI.exe" };

        private static readonly TimeSpan TIME_LIMIT = TimeSpan.FromMinutes(2);

        /// <summary>Set by tests ("" = not installed); else the installed program is looked up.</summary>
        internal static string? OverridePath { get; set; }

        public static string? Find()
        {
            if (OverridePath != null)
            {
                return OverridePath == "" ? null : OverridePath;
            }

            IEnumerable<string> dirs = new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles }
                .Select(Environment.GetFolderPath)
                .Where(root => root != "")
                .Select(root => Path.Combine(root, "PowerToys"))
                .SelectMany(root => new[] { Path.Combine(root, "bin"), Path.Combine(root, "WinUI3Apps"), root })
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
            return dirs.SelectMany(dir => EXE_NAMES.Select(name => Path.Combine(dir, name))).FirstOrDefault(File.Exists);
        }

        internal static IReadOnlyList<string> Arguments(string input, string outputDir, uint width, uint height, int quality) => new[]
        {
            "--width", $"{width}", "--height", $"{height}", "--unit", "Pixel", "--fit", "Stretch",
            "--quality", $"{quality}", "--filename", "%1", "--replace", "false", "--destination", outputDir, input,
        };

        /// <summary>
        /// Writes the resized photo to <paramref name="outputPath"/>; null when that worked, else what went wrong. Works on a private copy: PowerToys' own settings
        /// can say "replace the original", and the download must never change.
        /// </summary>
        public static string? Resize(string inputPath, string outputPath, uint width, uint height, int quality)
        {
            string exe = Find() ?? throw new InvalidOperationException("PowerToys Image Resizer was not found");
            string work = Directory.CreateTempSubdirectory("blaze-powertoys-").FullName;
            try
            {
                string input = Path.Combine(work, "photo.jpg");
                string outputDir = Path.Combine(work, "out");
                Directory.CreateDirectory(outputDir);
                File.Copy(inputPath, input);

                ProcessStartInfo start = new(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string argument in Arguments(input, outputDir, width, height, quality))
                {
                    start.ArgumentList.Add(argument);
                }

                using Process process = Process.Start(start) ?? throw new InvalidOperationException($"{exe} did not start");
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> errors = process.StandardError.ReadToEndAsync();
                if (process.WaitForExit(TIME_LIMIT) == false)
                {
                    process.Kill(entireProcessTree: true);
                    return "PowerToys took too long";
                }

                string[] files = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories);
                if (process.ExitCode != 0 || files.Length != 1)
                {
                    return $"PowerToys could not resize it: {errors.Result.Trim()} {output.Result.Trim()}";
                }

                File.Move(files[0], outputPath, true);
                return null;
            }
            catch (Win32Exception e)
            {
                return $"PowerToys did not start: {e.Message}";
            }
            finally
            {
                Directory.Delete(work, true);
            }
        }
    }
}
