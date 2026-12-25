using System.Diagnostics;
using System.Security.Cryptography;
using Blaze;
using Blaze.Google;

// Runs photos from <folder>/library into <folder>/google, a stand-in for Google Photos, and kills itself at the given
// moment. Started again without one, it has to finish the run. See CrashTests.
string root = args[0], moment = args.Length > 1 ? args[1] : "";
PowerToys.OverridePath = "";
using History history = new(Path.Combine(root, "history.db"));
history.Writing = (state, written) => DieAt(state + (written ? "+" : "-"));

List<PhotoFile> files = Directory.GetFiles(Path.Combine(root, "library")).Order().Select(path =>
{
    PhotoFile photo = new(Path.GetFileName(path), "", new FileInfo(path).Length, MediaKind.Photo) { Source = "google:" + Path.GetFileName(path) };
    return photo with
    {
        Fetch = async (to, token) =>
        {
            File.AppendAllText(Path.Combine(root, "downloads.log"), photo.Name + "\n");
            byte[] bytes = await File.ReadAllBytesAsync(path, token);
            await File.WriteAllBytesAsync(to + ".part", bytes[..(bytes.Length / 2)], token);
            DieAt("half");
            await File.WriteAllBytesAsync(to + ".part", bytes, token);
            File.Move(to + ".part", to, true);
            return PhotoSource.ReadDownloaded(photo, to, false);
        },
    };
}).ToList();

SavedRun? run = history.OpenRun();
if (run == null)
{
    run = history.StartRun(new SavedRun { Uploads = true, Quality = QualityPreset.Optimal.Name, WorkFolder = Path.Combine(root, "work") }, files, Array.Empty<PhotoFile>());
}
else
{
    HashSet<string> pending = history.Pending(run.Id).Select(p => p.Key).ToHashSet();
    files = files.Where(f => pending.Contains(f.Key)).ToList();
}

await new BatchRunner(files, 2, QualityPreset.Optimal, run.WorkFolder!, run.WorkFolder!, history, new Uploader(root), new RunOptions { FreeSpace = _ => null, KeepFolder = Path.Combine(root, "kept") }).RunAsync(CancellationToken.None);
history.EndRun(run.Id, "Finished");

void DieAt(string now)
{
    if (now == moment)
    {
        Process.GetCurrentProcess().Kill(); // no clean-up of any kind, like a power cut
        Thread.Sleep(Timeout.Infinite);
    }
}

/// <summary>Like Google, it takes the same bytes as the same photo.</summary>
internal sealed class Uploader(string root) : IUploader
{
    public long? FreeBytes => null;
    public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<UploadedPhoto> UploadAsync(string path, string fileName, uint width, uint height, IProgress<double> progress, CancellationToken cancellationToken)
    {
        byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        File.AppendAllText(Path.Combine(root, "uploads.log"), fileName + "\n");
        await File.WriteAllBytesAsync(Path.Combine(root, "google", Convert.ToHexString(SHA256.HashData(bytes))), bytes, cancellationToken);
        return new UploadedPhoto("id", null);
    }
}
