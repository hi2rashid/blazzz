# Blazzz Cloud Photos Compressor

A Windows app that makes the photos in your Google Photos library smaller, so they use less of your Google storage.

| | |
| --- | --- |
| ![Welcome](screenshots/01-connect.png) | ![Dashboard](screenshots/03-dashboard.png) |
| ![Shrinking](screenshots/05-shrinking.png) | ![Reclaim](screenshots/07-reclaim.png) |

## Download

Get `Blazzz.exe` for Windows from the [releases page](https://github.com/hi2rashid/blazzz/releases). There is nothing to install.

This is an early test version. Until Google has verified the app, only people added as test users can connect their Google Photos. Everyone can already shrink photos from their own PC.

## How it works

1. **Welcome.** Choose a folder on this computer for the work, press Connect Google Photos, and say what you want to shrink. Google's own page then opens: see [Whole albums](#whole-albums). You can also use photos, or a .zip file of photos, from your PC.
2. **Dashboard.** See the largest photos first, with everything selected. Untick what you want to keep, and choose the quality and the batch size (10, 25 or 50). Click a photo to compare before and after.
3. **Shrinking.** Batch by batch, every photo is downloaded, compressed, uploaded to a new album and confirmed. Press Start once: see [Runs by itself](#runs-by-itself).
4. **Reclaim.** Delete each original yourself in Google Photos, then empty the bin.

Without connecting, the smaller copies stay in the `Copies` folder inside your work folder and nothing is uploaded.

## Runs by itself

- You can close the window. The run goes on next to the clock and tells you when it is done or needs you.
- Without internet, or when Google allows no more for now, it waits and continues by itself.
- When your Google storage is full, it tells you. Delete finished originals and empty the bin, and it continues.
- After a restart or a crash, Blazzz opens when you log in to Windows and continues with the step that was interrupted. Files that are complete are used again, and nothing is uploaded twice.
- After a long break, Google may have closed access to the photos you chose. Blazzz then finishes what is already on the computer and asks you to choose the rest again. Finished photos are skipped.
- Only a few photos are on the computer at any time, and at least 2 GB stays free. When there is less, Blazzz waits until you make space.
- Windows does not fall asleep by itself while photos are being shrunk. Nothing runs while the PC sleeps or is off, for example with the lid closed.
- Stop ends the run for good. Quit, in the menu next to the clock, continues it next time.

## Whole albums

Two buttons above Google's page offer two ways:

- **Download all.** You open an album on the Google Photos website and click Google's own *Download all*. Blazzz notices the finished .zip in your downloads folder and goes on by itself. The new album is called, for example, *Summer in Italy (Blazzz)*. The whole album has to fit on the computer, up to 20,000 files. The .zip stays yours: delete it once you have checked the copies. A photo that arrives without its date is left alone, because it may be a smaller picture than the original. Of an edited photo, Google gives the edited version.
- **Select all for me.** Blazzz clicks the photos of the open album on Google's choosing page, up to 2,000, and you press Done. Photos are then fetched a few at a time, without their location. It uses UI Automation, the part of Windows for screen readers, on that one window only. Google may not allow it, so Blazzz explains the risk before the first use. If Google objects, it can be removed on its own: see the top of `src/Blaze.App/SelectAll.cs`.

If "Select all for me" meets a page that it doesn't know, it stops and writes `select-all-report.txt` in the work folder. That file describes the page without any words or numbers from it.

## Google's pages

Google refuses its login in a browser that is built into an app. Blazzz therefore opens Google's pages in a small window of the default browser, laid over its own window with the steps beside it (Chrome, Edge, Brave and Vivaldi). Other browsers open a normal tab.

## History

Every photo stays in the history for good: its sizes, what was lost, why it was skipped or failed, and every step with its time. Open it with **History** at the top, and save it as a list for Excel.

It is a SQLite database, `history.db` in `%LOCALAPPDATA%\Blazzz`, with a daily copy in the `Backup` folder of your work folder. It has a small preview of each photo, not the photo itself. To keep the full originals, pick a folder under Settings, **Keep my originals**.

## Privacy

Photos go only between your computer and your own Google Photos. There is no server, no tracking and no advertising. The program talks to Google's sign-in, Photos and Drive addresses and to nothing else. Downloaded photos are removed from the work folder once they are shrunk, and copies once Google Photos has confirmed them. The history, small previews and the encrypted connection to Google stay in `%LOCALAPPDATA%\Blazzz`.

## What to know

- Blazzz uses Google's official Photos Picker and Library APIs. It only sees the photos you choose and what it uploaded itself, so it can't delete originals or show your whole library.
- **Google removes the location** from photos chosen on its choosing page, so their copies have none. In album downloads Blazzz checks each photo for it. Blazzz says so before you delete an original. Photos from your PC keep it.
- Google also leaves out the clip of Live Photos and motion photos, so those are left alone.
- The date, camera details, location (when it is there) and colour profile inside a JPEG are copied unchanged, together with the HDR picture and the clip of a Pixel motion photo. A photo is left alone when a copy would lose any of that, or would save less than 10%.
- Not carried over: albums, captions, favourites, face labels, and places or edits you added inside Google Photos.
- Only JPEG photos for now. HEIC, PNG, iPhone Live Photos and videos are shown but left alone.

## Compression

Blazzz uses [Jpegli](https://github.com/google/jpegli), Google's open-source JPEG encoder. The copies are normal .jpg files that open everywhere.

| Quality | Largest picture | Saved on 134 camera and phone photos |
| --- | --- | --- |
| Optimal | 12 megapixels | 71% |
| Maximum | 8 megapixels | 79% |
| Balanced | 16 megapixels | 64% |

Most of those photos come from cameras and were larger than 12 megapixels. A typical phone photo saves less.

It was chosen by a test on 30 photos from phones and cameras, against the usual encoder (libjpeg-turbo, through ImageMagick) at quality 80. At the same measured quality, Jpegli files were 14% (Butteraugli) to 20% (SSIMULACRA 2) smaller, and MozJPEG files 6% to 14%. A few photos gained nothing by one of the measures.

`native/jpegli` has the small library around Jpegli, already built for Windows and Linux, and `build.sh`, which builds it again.

## The Google login key

People who use the app never see this. Whoever builds it makes one key, once:

1. In [Google Cloud](https://console.cloud.google.com/projectcreate), create a project and turn on the **Photos Picker API**, the **Photos Library API** and the **Google Drive API** (only for the storage bar).
2. In [Google Auth Platform](https://console.cloud.google.com/auth/overview), name the app **Blazzz Cloud Photos Compressor**, choose **External**, and add your test users under Audience.
3. Under Clients, create a client of type **Desktop app** and download its JSON file.
4. Save it as `google-login-key.json` next to `Blaze.sln` and build. It becomes part of the program.

Never add that file to this repository; `.gitignore` leaves it out. Until Google has verified the app, only test users can connect, and they have to connect again every 7 days.

Google also limits each app to 10,000 upload requests a day for all its users together, which is about 3,300 photos. Larger apps can ask Google for more.

## Build

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download) or newer.

```powershell
dotnet run --project src/Blaze.App   # start the app
dotnet test Blaze.sln                # run the tests
./build.ps1                          # make publish\Blazzz.exe
```

- `src/Blaze.Core`: photos, compression, batches, Google
- `src/Blaze.App`: the window (Avalonia)
- `native/jpegli`: the photo encoder
- `tests/Blaze.Tests`: tests with generated photos and a stand-in for Google
- `tests/Blaze.Crash`: a small program that the tests kill at every step of a run

## Credits

Made by Abdul Rashid.

The photos in the pictures above are free photos from [Unsplash](https://unsplash.com) and [Pexels](https://www.pexels.com).

Parts of the photo code come from [GooglePhotosAutoCompressor](https://github.com/Reyfen/GooglePhotosAutoCompressor) (MIT). Icons are [Material Design Icons](https://pictogrammers.com) (Apache 2.0). Their licences are in `third-party`. "Select all for me" uses [Interop.UIAutomationClient](https://github.com/Roemer/UIAutomation-Interop) (MIT). The compression uses [Jpegli](https://github.com/google/jpegli) (BSD). The history uses [SQLite](https://www.sqlite.org) (public domain).
