# Blazzz Cloud Photos Compressor

A Windows app that makes the photos in your Google Photos library smaller, so they use less of your Google storage.

| | |
| --- | --- |
| ![Welcome](docs/01-welcome.png) | ![Dashboard](docs/02-dashboard.png) |
| ![Shrinking](docs/03-shrinking.png) | ![Reclaim](docs/04-reclaim.png) |

## How it works

1. **Welcome.** Press Connect Google Photos and choose up to 50 photos on Google's own page. You can also use photos, or a .zip file of photos, from your PC.
2. **Dashboard.** See the largest photos first, tick the ones to shrink, and choose the quality and the batch size (10, 25 or 50). Click a photo to compare before and after.
3. **Shrinking.** Every photo is compressed, uploaded to a new `Blazzz_Shrunk` album and confirmed.
4. **Reclaim.** Delete each original yourself in Google Photos, then empty the bin.

Without connecting, the smaller copies stay in `Blazzz copies` in your user folder and nothing is uploaded.

## What to know

- Blazzz uses Google's official Photos Picker and Library APIs. It only sees the photos you choose and what it uploaded itself, so it can't delete originals or show your whole library.
- **Google removes the location** from photos chosen on its page, so their copies have none. Blazzz says so before you delete an original. Photos from your PC keep it.
- Google also leaves out the clip of Live Photos and motion photos, so those are left alone.
- The date, camera details, location (when it is there) and colour profile inside a JPEG are copied unchanged, together with the HDR picture and the clip of a Pixel motion photo. A photo is left alone when a copy would lose any of that, or would save less than 10%.
- Not carried over: albums, captions, favourites, face labels, and places or edits you added inside Google Photos.
- Only JPEG photos for now. HEIC, PNG, iPhone Live Photos and videos are shown but left alone.
- [PowerToys](https://github.com/microsoft/PowerToys) Image Resizer is used when it is installed and a photo has to be made smaller in pixels. Otherwise Blazzz compresses the photo itself.

## The Google login key

People who use the app never see this. Whoever builds it makes one key, once:

1. In [Google Cloud](https://console.cloud.google.com/projectcreate), create a project and turn on the **Photos Picker API**, the **Photos Library API** and the **Google Drive API** (only for the storage bar).
2. In [Google Auth Platform](https://console.cloud.google.com/auth/overview), name the app **Blazzz Cloud Photos Compressor**, choose **External**, and add your test users under Audience.
3. Under Clients, create a client of type **Desktop app** and download its JSON file.
4. Save it as `google-login-key.json` next to `Blaze.sln` and build. It becomes part of the program.

Never add that file to this repository; `.gitignore` leaves it out. Until Google has verified the app, only test users can connect, and they have to connect again every 7 days.

The connection and the history are kept in `%LOCALAPPDATA%\Blazzz`.

## Build

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download) or newer.

```powershell
dotnet run --project src/Blaze.App   # start the app
dotnet test Blaze.sln                # run the tests
./build.ps1                          # make publish\Blazzz.exe
```

- `src/Blaze.Core`: photos, compression, batches, Google
- `src/Blaze.App`: the window (Avalonia)
- `tests/Blaze.Tests`: tests with generated photos and a stand-in for Google

## Credits

Parts of the photo code come from [GooglePhotosAutoCompressor](https://github.com/Reyfen/GooglePhotosAutoCompressor) (MIT). Icons are [Material Design Icons](https://pictogrammers.com) (Apache 2.0). Their licences are in `third-party`.
