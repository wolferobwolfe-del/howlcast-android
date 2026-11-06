HowlCast Player 1.0 for Android
Internet radio player for HowlCast Server, SHOUTcast and Icecast stations
(C)opyright 2026 by Robert Wolfe & Lone Wolfe Software.

Program Written by Robert Wolfe <rwolfe@twc.com>
Support BBS - <http://brinkbbs.org>

Android 7.0 (API 24) and newer - phones, tablets and Chromebooks;
32-bit ARM, 64-bit ARM and x86-64.


FEATURES
--------
  * Plays MP3 and AAC / AAC+ streams from HowlCast Server, SHOUTcast v1/v2,
    Icecast 2 and most other internet radio servers
  * Opens .pls, .m3u, .m3u8, .xspf and .asx playlist links, follows redirects,
    supports http and https
  * Shows the song title (ICY in-stream metadata), station name, genre,
    format/bitrate and the number of listeners on the server
  * "Find stations on a server": enter a server address and pick from the
    streams it carries (HowlCast Server, SHOUTcast v2, Icecast)
  * Station list with favorites, edit, delete and copy address
  * Song history with date, time and station (long-press to copy a title)
  * Keeps playing with the screen off (foreground service with notification
    and a Stop button); lock-screen / headset / Bluetooth controls
  * Goes silent during phone calls, ducks for navigation prompts, stops when the
    headphones are unplugged or another app starts playing
  * Reconnects automatically after network drops (Wi-Fi <-> mobile)
  * Sleep timer (15 minutes to 2 hours), adjustable start-up buffer,
    volume control, output level meter, keep-screen-on option
  * Tap a .pls/.m3u link in a web browser to open it in HowlCast Player


USING IT
--------
  1. Tap + ADD and enter a stream address, for example
       http://192.168.1.10:8000/stream          (HowlCast Server)
       http://radio.example.com:8000/;          (SHOUTcast)
       http://radio.example.com:8000/listen.pls (playlist link)
     or choose "Find stations on a server" and enter just the server address.
  2. Tap a station to play it. Tap STOP (or Stop in the notification) to stop.
  3. Long-press a station for favorites, edit, copy and delete.
  4. SONG HISTORY lists what you have heard.


BUILDING
--------
Requirements: .NET 10 SDK with the Android workload:
    dotnet workload install android        (administrator command prompt)

Double-click run-build.bat (writes build.log), or run build.bat. The first
build downloads the Android SDK and a Java JDK (about 1 GB). Results:

    Output\HowlCastPlayer-1.0.0.apk   install on any device (sideload)
    Output\HowlCastPlayer-1.0.0.aab   upload to the Google Play Console

The first build also creates the release signing key:
    howlcast-release.keystore   and   keystore-password.txt
BACK BOTH UP. Updates to the app must be signed with the same key, or
Android refuses to install them over the old version.

Installing the APK on a phone: copy it to the phone and open it (allow
"Install unknown apps" for your file manager), or with USB debugging:
    %LOCALAPPDATA%\Android\Sdk\platform-tools\adb install -r Output\HowlCastPlayer-1.0.0.apk


SOURCE
------
  src/HowlCast.Player.Core     portable engine: stream connection (raw socket,
                               so SHOUTcast "ICY 200 OK" works), ICY metadata,
                               MP3/ADTS frame parsing, playlists, stations,
                               server discovery, reconnect logic
  src/HowlCast.Player.Android  Android app: MediaCodec decoder + AudioTrack
                               output, foreground PlayerService with media
                               session and audio focus, MainActivity UI
