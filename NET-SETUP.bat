@echo off
chcp 65001 >nul
cd /d "%~dp0"

set "PY="
where py >nul 2>nul && set "PY=py -3"
if not defined PY (
  where python >nul 2>nul && set "PY=python"
)
if not defined PY (
  echo [ERROR] Python not found. Install Python 3, or see the guide.
  pause
  exit /b 2
)

set "TOOL="
if exist "%~dp0net_setup.py" set "TOOL=%~dp0net_setup.py"
if not defined TOOL if exist "%~dp0modpack\tools\net_setup.py" set "TOOL=%~dp0modpack\tools\net_setup.py"
if not defined TOOL (
  echo [ERROR] net_setup.py not found next to this file.
  pause
  exit /b 2
)

%PY% "%TOOL%" %*
set "IFZ_SETUP_EXIT=%errorlevel%"
pause
exit /b %IFZ_SETUP_EXIT%
