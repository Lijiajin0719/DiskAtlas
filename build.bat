@echo off
setlocal

echo ==^> Restore
dotnet restore "%~dp0DiskAtlas\DiskAtlas.csproj" --nologo || exit /b 1

echo ==^> Build (Release)
dotnet build "%~dp0DiskAtlas\DiskAtlas.csproj" -c Release --nologo -v minimal || exit /b 1

echo ==^> Publish single-file exe (win-x64, self-contained)
if not exist "%~dp0dist" mkdir "%~dp0dist" || exit /b 1

dotnet publish "%~dp0DiskAtlas\DiskAtlas.csproj" ^
  -c Release ^
  -r win-x64 ^
  --self-contained true ^
  /p:PublishSingleFile=true ^
  /p:IncludeNativeLibrariesForSelfExtract=true ^
  /p:EnableCompressionInSingleFile=true ^
  -o "%~dp0dist" ^
  --nologo -v minimal || exit /b 1

if not exist "%~dp0dist\DiskAtlas.exe" (
  echo [FAILED] DiskAtlas.exe missing
  exit /b 1
)

echo ==^> Built %~dp0dist\DiskAtlas.exe
exit /b 0
