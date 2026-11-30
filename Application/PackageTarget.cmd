@echo off
SET "TARGET=%~1"
SET "CFG=%~2"
SET "APP_DIR=%~3"

IF "%CFG%"=="" SET "CFG=Release"
IF "%APP_DIR%"=="" SET "APP_DIR=%CD%"

REM Strip trailing backslash if present
IF "%APP_DIR:~-1%"=="\" SET "APP_DIR=%APP_DIR:~0,-1%"

REM If TARGET was not passed, infer it from bin\<CFG>\
IF "%TARGET%"=="" (
    FOR %%T IN (net11.0-windows net10.0-windows net472) DO (
        IF EXIST "%APP_DIR%\bin\%CFG%\%%T\CsvQuickViewer.exe" (
            SET "TARGET=%%T"
            GOTO :FoundTarget
        )
    )
)

:FoundTarget
IF "%TARGET%"=="" (
    ECHO Fehler: Kein Ziel-Framework ^(TARGET^) angegeben oder unter "%APP_DIR%\bin\%CFG%" gefunden!
    EXIT /B 1
)

SET "SETUP_DIR=%APP_DIR%\..\Setup"
IF NOT EXIST "%SETUP_DIR%" MKDIR "%SETUP_DIR%"

IF DEFINED INNO_SETUP_PATH (
    SET "ISCC=%INNO_SETUP_PATH%\ISCC.exe"
) ELSE IF EXIST "C:\Program Files\Inno Setup 7\ISCC.exe" (
    SET "ISCC=C:\Program Files\Inno Setup 7\ISCC.exe"
) ELSE IF EXIST "C:\Program Files (x86)\Inno Setup 7\ISCC.exe" (
    SET "ISCC=C:\Program Files (x86)\Inno Setup 7\ISCC.exe"
) ELSE (
    ECHO Fehler: Inno Setup ISCC.exe nicht gefunden!
    EXIT /B 1
)

IF /I "%TARGET%"=="net472" (
    "%ISCC%" "%APP_DIR%\InnoSetup.net472.iss" || EXIT /B 1
    powershell -NoProfile -Command "Compress-Archive -Path '%APP_DIR%\bin\%CFG%\net472\*' -DestinationPath '%SETUP_DIR%\CSVQuickViewerPortable.Net472.zip' -Force" || EXIT /B 1
) ELSE IF /I "%TARGET%"=="net10.0-windows" (
    "%ISCC%" "%APP_DIR%\InnoSetup.Net10.iss" || EXIT /B 1
    powershell -NoProfile -Command "Compress-Archive -Path '%APP_DIR%\bin\%CFG%\net10.0-windows\*' -DestinationPath '%SETUP_DIR%\CSVQuickViewerPortable.Net10.zip' -Force" || EXIT /B 1
) ELSE IF /I "%TARGET%"=="net11.0-windows" (
    "%ISCC%" "%APP_DIR%\InnoSetup.Net11.iss" || EXIT /B 1
    powershell -NoProfile -Command "Compress-Archive -Path '%APP_DIR%\bin\%CFG%\net11.0-windows\*' -DestinationPath '%SETUP_DIR%\CSVQuickViewerPortable.Net11.zip' -Force" || EXIT /B 1
) ELSE (
    ECHO Skipping packaging for target: %TARGET%
    EXIT /B 0
)