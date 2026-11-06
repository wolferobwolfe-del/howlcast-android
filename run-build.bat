@echo off
cd /d "%~dp0"
echo Building HowlCast Player for Android - progress is written to build.log ...
call build.bat > build.log 2>&1
echo EXITCODE=%ERRORLEVEL%>> build.log
echo Finished. Exit code %ERRORLEVEL%.
pause
