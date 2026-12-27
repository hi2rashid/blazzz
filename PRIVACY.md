# Privacy policy of Blazzz Cloud Photos Compressor

Last changed: 27 December 2026

Blazzz Cloud Photos Compressor ("Blazzz") is a Windows app made by Abdul Rashid. It makes smaller copies of your photos. This page says what the app does with your data.

## In short

- Your photos go only between your computer and your own Google Photos.
- There is no Blazzz server. Abdul Rashid never receives your photos, your email address or anything else from the app.
- Blazzz has no tracking, no statistics and no advertising.
- Blazzz can't delete anything in your Google Photos.

## What Blazzz reads from your Google account

You connect on Google's own page, and Blazzz never sees your password. Google shows you each permission, and this is what they are for:

| What Blazzz can read or do | Why |
| --- | --- |
| The photos you choose on Google's page: the pictures, file names, dates, types and sizes | To show them to you and make smaller copies |
| Create albums and add photos | To save the smaller copies in your Google Photos |
| The photos and albums that Blazzz itself added | To check that each copy arrived with the right size |
| Your email address, and how much of your Google storage is used | To show which account is connected and how full it is, and to stop before the storage is full |

Google gives the last one only together with a permission for Google Drive. Google describes it as access to the app's own data in your Drive. Blazzz does not open, change or save any files in your Drive.

Your choice of photos stays open at Google until Blazzz has finished with it, or until Google ends it. Blazzz can't see the rest of your photo library. Google removes the location from photos that you choose on its page, so Blazzz doesn't receive it.

## The two ways to take a whole album

- **Download all.** You download the album yourself on the Google Photos website. Blazzz watches your downloads folder for the new .zip file and reads the photos in it. These can contain the place where they were taken.
- **Select all for me.** Only when you press this button, Blazzz clicks the photos for you in the window with Google's choosing page. For that it reads what is shown in that window. If it doesn't recognize the page, it saves a short report about how the page is built, or what went wrong, in your work folder, without any words or numbers from the page. The report is not sent to anyone.

You can also use Blazzz without connecting to Google. It then works only with photos on your computer and uploads nothing.

## What is kept on your computer

| What | Where | How long |
| --- | --- | --- |
| Photos from Google and their copies, while they are being worked on | `Work` in the folder you chose | Until each photo is done. What is left after a crash is removed or used the next time Blazzz runs |
| The history: file names, dates, sizes, a small preview of each photo, each step with its time, links to the copies, and the email address of the connected account | `%LOCALAPPDATA%\Blazzz` | Until you delete it |
| A backup of the history | `Backup` in the folder you chose | Until you delete it |
| The connection to Google, so that you don't have to connect each time | `%LOCALAPPDATA%\Blazzz` | Until you press **Disconnect**, or it expires |
| Your settings | `%LOCALAPPDATA%\Blazzz` | Until you delete them |
| Smaller copies, when you use Blazzz without Google | `Copies` in the folder you chose | Until you delete them |
| Full originals, only if you turn on **Keep my originals** | The folder you choose for them | Until you delete them |

A .zip file that you downloaded, and photos that were already on your computer, stay where they are.

## What Blazzz sends, and to whom

- **To your own Google account:** the smaller copies and the name of their new album. A copy keeps the details inside the photo, such as the date, the camera and, if the photo has it, the location.
- **To nobody else.** Blazzz does not sell, share or pass on your data. It is not used for advertising, for credit decisions or to train AI models. Abdul Rashid has no way to look at it.

Google handles what is in your Google account under the [Google Privacy Policy](https://policies.google.com/privacy).

Blazzz's use of information received from Google APIs will adhere to the [Google API Services User Data Policy](https://developers.google.com/terms/api-services-user-data-policy), including the Limited Use requirements.

## How your data is protected

- Everything between Blazzz and Google is sent over an encrypted connection (HTTPS).
- The saved connection to Google is encrypted by Windows for your Windows account.
- The history, its backup and the photos in your folders are normal files and are not encrypted by Blazzz. Anyone who can use your Windows account can open them.
- Blazzz refuses a work folder inside OneDrive, because that would put your photos online.

## How to disconnect and delete everything

1. In Blazzz, open **Settings** and press **Disconnect**. This removes the saved connection from your computer.
2. On [your Google account's connections page](https://myaccount.google.com/connections), remove Blazzz. This ends its access at Google.
3. Close Blazzz, also from the icon next to the clock. To delete the history and settings, press the Windows key and R, enter `%LOCALAPPDATA%`, and delete the `Blazzz` folder.
4. Delete the folder that you chose for the work. **First move out anything you want to keep,** such as the `Copies` folder.
5. If you turned on **Keep my originals**, that folder is yours to keep or delete.
6. The smaller copies in Google Photos stay there until you delete them yourself.

There is nothing to delete with us, because we never receive your data.

## Questions and changes

Ask a question by [opening an issue on GitHub](https://github.com/hi2rashid/blazzz/issues). Issues are public, so please leave out private photos, your email address and other personal details. What you write there is handled by GitHub under its own privacy rules.

If the app starts to use your data in another way, this page changes first, and the app will tell you and ask before it does so. Every earlier version of this page stays visible in its [history on GitHub](https://github.com/hi2rashid/blazzz/commits/main/PRIVACY.md).
