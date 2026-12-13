@echo off
setlocal
pushd "%~dp0..\..\..\.." || exit /b 1
if not exist "MarqueeDelete\Mod.cs" (
 echo Open this launcher in the bulk-delete-city2 checkout.
 goto done
)
echo 1. Check setup   2. Offline tests   3. Build and test   4. Back up and install   5. Log summary   6. Exit
choice /c 123456 /n
if errorlevel 6 goto done
if errorlevel 5 goto logs
if errorlevel 4 goto install
if errorlevel 3 goto build
if errorlevel 2 goto offline
set "mode=check"
goto game
:install
choice /m "Close Cities II first. Replace local MarqueeDelete after tests and backup"
if errorlevel 2 goto done
set "mode=install"
goto game
:build
set "mode=build"
:game
set "CS2_GAME="
set /p "CS2_GAME=Game folder (without quotes): "
if not defined CS2_GAME goto done
python "%~dp0local_test.py" %mode% --game "%CS2_GAME:"=%"
goto result
:offline
python "%~dp0local_test.py" offline
goto result
:logs
python "%~dp0local_test.py" logs
:result
echo Exit code: %ERRORLEVEL%
:done
popd
pause
