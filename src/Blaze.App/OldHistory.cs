using Newtonsoft.Json.Linq;

namespace Blaze.App;

/// <summary>Takes over the list of finished photos from versions before 0.6. A run that was unfinished then starts again by choosing photos.</summary>
internal static class OldHistory
{
    public static void TakeOver(string dataFolder, History history)
    {
        string list = Path.Combine(dataFolder, "history.json"), thumbnails = Path.Combine(dataFolder, "thumbnails");
        if (File.Exists(list) == false)
        {
            return;
        }

        try
        {
            history.Import(JArray.Parse(File.ReadAllText(list)).Select(p =>
            {
                string hash = (string)p["Hash"]!, picture = Path.Combine(thumbnails, hash + ".jpg");
                string? source = (string?)p["Source"];
                return (new PhotoRecord
                {
                    Key = source ?? hash, Source = source, Name = (string)p["Name"]!, Hash = hash, Before = (long)p["Before"]!, After = (long)p["After"]!, Taken = (DateTime?)p["Taken"],
                    ChangedUtc = (DateTime)p["FinishedUtc"]!, CopyLink = (string?)p["CopyLink"], LocationRemoved = (bool?)p["LocationRemoved"] ?? false, OriginalDeleted = (bool?)p["OriginalDeleted"] ?? false,
                }, File.Exists(picture) ? File.ReadAllBytes(picture) : null);
            }).ToList());
        }
        catch (Newtonsoft.Json.JsonException)
        {
            // Unreadable then as well.
        }

        File.Move(list, list + ".old", true);
        File.Delete(Path.Combine(dataFolder, "run.json"));
        if (Directory.Exists(thumbnails))
        {
            Directory.Delete(thumbnails, true);
        }
    }
}
