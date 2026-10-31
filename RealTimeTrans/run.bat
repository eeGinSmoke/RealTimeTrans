@echo off
start "" "%~dp0..\.dotnet\dotnet.exe" run --project "%~dp0src\RealTimeTrans.csproj" --configuration Release
