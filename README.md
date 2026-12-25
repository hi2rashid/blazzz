# Blaze

A Windows app that makes the photos in your Google Photos smaller, so they use less of your Google storage.

| | |
| --- | --- |
| ![Welcome](docs/01-welcome.png) | ![Dashboard](docs/02-dashboard.png) |
| ![Shrinking](docs/03-shrinking.png) | ![Reclaim](docs/04-reclaim.png) |

## How it works

1. **Welcome.** Sign in with Google, then drop in photos or the .zip file that the Google Photos website gives you (select photos there and press Shift + D).
2. **Dashboard.** See the largest photos first, tick the ones to shrink, and choose the quality and the batch size (10, 25 or 50). Click a photo to compare before and after.
3. **Shrinking.** Every photo is compressed, uploaded to a new `Blaze_Shrunk` album and confirmed.
4. **Reclaim.** Delete each original yourself in Google Photos, then empty the bin.

Without signing in, the smaller copies stay in `Blaze copies` in your user folder and nothing is uploaded.

## What to know

- Blaze uses Google's official Photos Library API. It can only see and manage what it uploaded itself, so it can't delete originals or show your whole library.
- The date, camera details, location and colour profile inside a JPEG are copied unchanged, together with the HDR picture and the clip of a Pixel motion photo. A photo is left alone when a copy would lose any of that, or would save less than 10%.
- Not carried over: albums, captions, favourites, face labels, and places or edits you added inside Google Photos.
- Only JPEG photos for now. HEIC, PNG, iPhone Live Photos and videos are shown but left alone.
- [PowerToys](https://github.com/microsoft/PowerToys) Image Resizer is used when it is installed and a photo has to be made smaller in pixels. Otherwise Blaze compresses the photo itself.

## Your Google login key

Google needs every app to have its own key. You make it once:

1. In [Google Cloud](https://console.cloud.google.com/apis/library), create a project and turn on the **Photos Library API**. Turn on the **Google Drive API** too if you want to see how full your storage is.
2. Under [Credentials](https://console.cloud.google.com/apis/credentials), create an **OAuth client ID** of type **Desktop app**, and add yourself as a test user.
3. Download the JSON file and choose it in Blaze under Settings.

Never add that file to this repository. Blaze keeps its own copy, your sign-in and your history in `%LOCALAPPDATA%\Blaze`.

## Build

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download) or newer.

```powershell
dotnet run --project src/Blaze.App   # start the app
dotnet test Blaze.sln                # run the tests
./build.ps1                          # make publish\Blaze.exe
```

- `src/Blaze.Core`: photos, compression, batches, Google
- `src/Blaze.App`: the window (Avalonia)
- `tests/Blaze.Tests`: tests with generated photos and a stand-in for Google

## Credits

Parts of the photo code come from [GooglePhotosAutoCompressor](https://github.com/Reyfen/GooglePhotosAutoCompressor) (MIT). Icons are [Material Design Icons](https://pictogrammers.com) (Apache 2.0), and the font of the Google button is Roboto (Open Font License). Their licences are in `third-party`.
