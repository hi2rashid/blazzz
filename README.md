<p align="center">
  <img src="screenshots/product-hunt/logo-240.png" width="96" alt="Blazzz logo">
</p>

<h1 align="center">Blazzz Cloud Photos Compressor</h1>

<p align="center"><b>Google storage full? Make your photos smaller instead of paying for more space.</b></p>

<p align="center">
  <a href="https://github.com/hi2rashid/blazzz/releases">Download for Windows</a> ·
  <a href="https://github.com/hi2rashid/blazzz/wiki">Help and guides</a> ·
  <a href="PRIVACY.md">Privacy</a> ·
  <a href="https://github.com/hi2rashid/blazzz/issues">Report a problem</a>
</p>

![The Blazzz dashboard, with the largest photos first](screenshots/03-dashboard.png)

Phone photos are often much bigger than they need to be. Blazzz makes a smaller copy of each one, puts it in a new album in your Google Photos, and shows you which originals you can then delete. A typical phone photo becomes about **60% smaller**.

> **This is an early test version.** It has passed its automatic tests, but it has not been confirmed with a real Google account yet. Start with a few photos, and check the copies before you delete anything.

## How it works

### 1. Connect

Choose a folder on your computer, then connect Google Photos on Google's own page. Blazzz never sees your password.

![Connecting Google Photos](screenshots/01-connect.png)

### 2. Choose

Take a whole album, or pick single photos. Click any photo to compare it before and after.

![A photo before and after](screenshots/04-before-and-after.png)

### 3. Press Start once

Blazzz downloads, shrinks and uploads your photos in small batches. You can close the window. After a restart or lost internet, it continues where it stopped.

![Photos being shrunk](screenshots/05-shrinking.png)

### 4. Free the space

**You delete the originals yourself, in Google Photos.** Blazzz helps you find them, but it can't delete anything there. The space is free once you have also emptied the bin.

![The list of originals to delete](screenshots/07-reclaim.png)

## Get it

1. Download `Blazzz.exe` from the [releases page](https://github.com/hi2rashid/blazzz/releases). You need Windows 10 or 11 (64-bit), and there is nothing to install.
2. Open it. Windows may warn you, because the file is not signed yet. Click **More info**, then **Run anyway**.
3. Follow the steps on the screen. The [wiki](https://github.com/hi2rashid/blazzz/wiki/Get-started) shows each one.

**Only test users can connect Google Photos for now**, until Google has verified the app. Everyone can already shrink photos from their own PC.

## Your photos stay yours

Your photos go only between your computer and your own Google Photos. There is no Blazzz server, no tracking and no advertising. A history of every photo stays on your computer, so you can always see what was done.

The [privacy policy](PRIVACY.md) says exactly what Blazzz reads, keeps and sends, and how to delete it.

## Good to know before you delete originals

- **The location can get lost.** Google removes it from photos that you pick on its page. Blazzz tells you before you delete an original.
- **Albums, captions, favourites and face names** in Google Photos don't move to the copies.
- **JPEG photos only for now.** HEIC, PNG, Live Photos and videos are left alone.
- **"Select all for me"** clicks photos for you on Google's page. Google may not allow that, so Blazzz explains the risk first. "Download all" is the safer way.
- **Want to keep the full originals?** Blazzz can save them in a folder you choose, for example on an external drive.

More answers are in [Questions and problems](https://github.com/hi2rashid/blazzz/wiki/Questions-and-problems).

## For developers

Blazzz is written in C# with Avalonia, and compresses with [Jpegli](https://github.com/google/jpegli), Google's open-source JPEG encoder. With the [.NET 8 SDK](https://dotnet.microsoft.com/download):

```powershell
dotnet run --project src/Blaze.App
```

[DEVELOPMENT.md](DEVELOPMENT.md) has the rest: building the program, the Google login key, the compression tests and how everything works inside.

## Credits

Made by Abdul Rashid.

The photos in the screenshots are free photos from [Unsplash](https://unsplash.com) and [Pexels](https://www.pexels.com).

Parts of the photo code come from [GooglePhotosAutoCompressor](https://github.com/Reyfen/GooglePhotosAutoCompressor) (MIT). Icons are [Material Design Icons](https://pictogrammers.com) (Apache 2.0). Their licences are in `third-party`. "Select all for me" uses [Interop.UIAutomationClient](https://github.com/Roemer/UIAutomation-Interop) (MIT). The compression uses [Jpegli](https://github.com/google/jpegli) (BSD). The history uses [SQLite](https://www.sqlite.org) (public domain).
