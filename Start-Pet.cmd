@echo off
if not exist "%~dp0output\CodexPet\CodexPet.exe" (
  echo Run scripts\build.ps1 first.
  pause
  exit /b 1
)
start "" "%~dp0output\CodexPet\CodexPet.exe"
