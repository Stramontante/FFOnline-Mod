@echo off
setlocal
set HERE=%~dp0
dotnet build "%HERE%FellowshipMod.csproj" -c Debug -nologo -v q -o "%HERE%..\OpenFF\mods\FFOnline"
if errorlevel 1 (
  echo Build failed.
  pause
  exit /b 1
)
echo Built FFOnline to %HERE%..\OpenFF\mods\FFOnline
if /i not "%1"=="-q" pause
