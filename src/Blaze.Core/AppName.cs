namespace Blaze
{
    /// <summary>
    /// The name people see. Change it here, in Blaze.App.csproj and in build.ps1. The title must be the same as on
    /// Google's consent screen, and without a Google product name (support.google.com/cloud/answer/13804963).
    /// </summary>
    public static class AppName
    {
        public const string NAME = "Blazzz";
        public const string TITLE = NAME + " Cloud Photos Compressor";
        public const string ALBUM = NAME + "_Shrunk";
        /// <summary>Ends the name of every copy, so it can't be mistaken for the original.</summary>
        public const string COPY_ENDING = "_blazzz.jpg";
        public const string KEEP_THE_COPY = "its name ends in " + COPY_ENDING + " and it is in an album with " + NAME + " in its name. The original has the name shown below.";
    }
}
