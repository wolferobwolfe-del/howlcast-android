@echo off
rem ==========================================================================
rem  HowlCast Player for Android - build a signed APK (and an AAB for Google Play)
rem  (C)opyright 2026 by Robert Wolfe & Lone Wolfe Software.
rem
rem  Needs: .NET 10 SDK with the Android workload  (dotnet workload install android)
rem  The first run downloads the Android SDK and a Java JDK (about 1 GB).
rem ==========================================================================
setlocal EnableDelayedExpansion
cd /d "%~dp0"
set "PROJ=src\HowlCast.Player.Android\HowlCast.Player.Android.csproj"

where dotnet >nul 2>nul || (echo ERROR: the .NET SDK was not found. & exit /b 1)
dotnet workload list | findstr /i "android" >nul || (
  echo ERROR: the Android workload is missing. In an administrator command prompt run:
  echo        dotnet workload install android
  exit /b 1
)

rem --- Android SDK and JDK locations (reuses Android Studio's if present) ---
if defined ANDROID_HOME (set "SDK=%ANDROID_HOME%") else set "SDK=%LOCALAPPDATA%\Android\Sdk"
rem .NET for Android needs JDK 21; InstallAndroidDependencies puts Microsoft OpenJDK 21 here on the first run
set "JDK=%LOCALAPPDATA%\Android\jdk21"
set "COMMON=-p:AndroidSdkDirectory="%SDK%" -p:JavaSdkDirectory="%JDK%""

echo.
echo === Android SDK and Java (downloaded on the first run) ===
dotnet build "%PROJ%" -t:InstallAndroidDependencies -f net10.0-android %COMMON% -p:AcceptAndroidSDKLicenses=True || goto :fail

rem --- release signing key: created once, KEEP howlcast-release.keystore AND keystore-password.txt SAFE ---
if not exist howlcast-release.keystore (
  echo.
  echo === Creating the release signing key ===
  set "PW=HowlCast!RANDOM!!RANDOM!!RANDOM!"
  > keystore-password.txt echo !PW!
  "%JDK%\bin\keytool.exe" -genkeypair -keystore howlcast-release.keystore -alias howlcast -keyalg RSA -keysize 2048 -validity 10000 ^
      -storepass !PW! -keypass !PW! -dname "CN=Robert Wolfe, O=Lone Wolfe Software" || goto :fail
)
set /p PW=<keystore-password.txt

echo.
echo === Building HowlCast Player (Release, arm, arm64, x64) ===
if exist publish rmdir /s /q publish
dotnet publish "%PROJ%" -f net10.0-android -c Release %COMMON% -p:AndroidPackageFormats=apk%%3Baab ^
    -p:AndroidSigningKeyStore="%CD%\howlcast-release.keystore" -p:AndroidSigningKeyAlias=howlcast ^
    -p:AndroidSigningStorePass=!PW! -p:AndroidSigningKeyPass=!PW! -o publish || goto :fail

if not exist Output mkdir Output
for %%F in (publish\*-Signed.apk) do copy /y "%%F" "Output\HowlCastPlayer-1.0.0.apk" >nul
for %%F in (publish\*-Signed.aab) do copy /y "%%F" "Output\HowlCastPlayer-1.0.0.aab" >nul
if not exist "Output\HowlCastPlayer-1.0.0.apk" goto :fail
echo.
echo Done:
echo   Output\HowlCastPlayer-1.0.0.apk   install on phones and tablets (sideload)
echo   Output\HowlCastPlayer-1.0.0.aab   upload to Google Play
exit /b 0

:fail
echo.
echo BUILD FAILED.
exit /b 1
