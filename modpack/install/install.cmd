@echo off
rem IFZ.ModPack one-click launcher. Examples:
rem   install.cmd --dry-run
rem   install.cmd --profile complete
rem   install.cmd --verify
rem   install.cmd --uninstall
python "%~dp0install.py" %*
pause
