# Makes publish\Blazzz.exe: one file that runs without installing anything. Needs the .NET 8 SDK or newer.
dotnet publish src/Blaze.App -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none `
    -o publish
if ($LASTEXITCODE -eq 0) { Move-Item -Force publish/Blaze.exe publish/Blazzz.exe }
