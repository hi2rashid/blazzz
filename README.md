# Blaze

Desktop app that makes the photos in a Google Photos library smaller. C#, .NET 8, Avalonia.

- `src/Blaze.Core`: shrinking a photo without losing its details, PowerToys, Google sign-in and upload
- `src/Blaze.App`: the window. For now a preview that compares three qualities on a batch of photos and uploads nothing
- `tests/Blaze.Tests`: `dotnet test Blaze.sln`

Windows file:

    dotnet publish src/Blaze.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish

Parts of the photo code come from Reyfen/GooglePhotosAutoCompressor (MIT, see `third-party`).
