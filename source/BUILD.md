# Build from source

Requires a .NET 9 SDK or compatible newer SDK, NuGet access, and a lawful local Windows Steam installation of Space Engineers 2. The game and SDK are installed separately. Set SE2_GAME2 to the folder containing SpaceEngineers2.exe and Game2.Simulation.dll. From this source folder in PowerShell:

    dotnet build .\SE2PaintWheel.csproj -c Release "-p:Game2Dir=$env:SE2_GAME2"

Use the local game's assemblies through this build reference. Consult the licenses and source notes at the root of the release.

## SE2 Plugin Loader catalog

The project also accepts Game2 as the directory containing the game assemblies. From this source folder in PowerShell:

    dotnet build .\SE2PaintWheel.csproj -c Release "-p:Game2=$env:SE2_GAME2"

An explicit Game2Dir takes precedence over Game2. The Release output contains SE2PaintWheel.dll and the NuGet-restored 0Harmony.dll. Game assemblies are referenced in place and are excluded from the output.
