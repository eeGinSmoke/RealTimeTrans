@echo off
rem Builds the single-file release into the publish folder, next to any existing Config.
"%~dp0..\.dotnet\dotnet.exe" publish "%~dp0src\RealTimeTrans.csproj" -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "%~dp0publish"
pause
